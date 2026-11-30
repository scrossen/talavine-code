using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;

namespace SwarmCore.LlmRouting.LocalRuntime;

/// <summary>Ollama also exposes its installed tags through the standard compatible chat endpoint.
/// Other methods and paths stay with their configured handler.</summary>
public sealed class ManagedOllamaCompatibleHandler(IOllamaArtifactAdmission admission, IHttpMessageHandlerFactory clients) : DelegatingHandler
{
    internal const string DirectClient = "SwarmCore.ManagedOllama.Direct";
    private const string ChatPath = "/v1/chat/completions";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Method != HttpMethod.Post || request.RequestUri is not { } uri || !uri.AbsolutePath.EndsWith(ChatPath, StringComparison.Ordinal))
            return await base.SendAsync(request, ct).ConfigureAwait(false);
        var endpoint = uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath[..^ChatPath.Length];
        string? model = null;
        using var lease = await admission.AdmitAsync(endpoint, async () =>
        {
            // Built-in compatible adapters have already serialized the final envelope. Inspect only
            // the model and leave its bytes unchanged. Ambiguous or unbounded content cannot be admitted.
            const int maxBytes = 32 * 1024 * 1024;
            if (request.Content is not { } content || content.Headers.ContentLength is > maxBytes)
                throw new InvalidOperationException("A bounded request with an exact model is required at this managed Ollama endpoint.");
            await content.LoadIntoBufferAsync(maxBytes, ct).ConfigureAwait(false);
            using var json = JsonDocument.Parse(await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw MissingModel();
            var models = json.RootElement.EnumerateObject().Where(p => p.NameEquals("model")).Take(2).ToArray();
            if (models.Length != 1 || models[0].Value.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(model = models[0].Value.GetString())) throw MissingModel();
            return (model, OllamaArtifactSnapshot.Digest(endpoint, model));
        }, ct).ConfigureAwait(false);
        if (lease.RequiredDigest is not { } required)
        {
            var unmanaged = await base.SendAsync(request, ct).ConfigureAwait(false);
            lease.Attach(unmanaged);
            return unmanaged;
        }

        // The dedicated client has no redirects or proxy and excludes this handler, including on the replay-free POST.
        var handler = clients.CreateHandler(DirectClient);
        using var direct = new HttpClient(handler, disposeHandler: false);
        direct.Timeout = Timeout.InfiniteTimeSpan;
        direct.MaxResponseContentBufferSize = 8 * 1024 * 1024;
        using var metadataDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        metadataDeadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var tags = await direct.GetAsync(endpoint + "/api/tags", metadataDeadline.Token).ConfigureAwait(false);
        tags.EnsureSuccessStatusCode();
        using var catalog = JsonDocument.Parse(await tags.Content.ReadAsByteArrayAsync(metadataDeadline.Token).ConfigureAwait(false));
        var matches = catalog.RootElement.GetProperty("models").EnumerateArray()
            .Where(m => ManagedOllamaArtifact.ModelKey(m.GetProperty("name").GetString()!) == ManagedOllamaArtifact.ModelKey(model!)).Take(2).ToArray();
        if (matches.Length != 1 || !ManagedOllamaArtifact.SameDigest(required, matches[0].GetProperty("digest").GetString()))
            throw new InvalidOperationException("The installed Ollama artifact changed. Refresh and activate the exact version before inference.");
        using var physical = new HttpMessageInvoker(handler, disposeHandler: false);
        var response = await physical.SendAsync(request, ct).ConfigureAwait(false);
        lease.Attach(response);
        return response;
    }

    private static InvalidOperationException MissingModel() => new("The request did not identify one model at this managed Ollama endpoint.");

    public static void Register(IServiceCollection services)
    {
        services.AddHttpClient(DirectClient)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter, Filter>());
    }

    private sealed class Filter : IHttpMessageHandlerBuilderFilter
    {
        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            if (builder.Name != DirectClient)
                builder.AdditionalHandlers.Add(new ManagedOllamaCompatibleHandler(builder.Services.GetRequiredService<IOllamaArtifactAdmission>(),
                    builder.Services.GetRequiredService<IHttpMessageHandlerFactory>()));
        };
    }
}
