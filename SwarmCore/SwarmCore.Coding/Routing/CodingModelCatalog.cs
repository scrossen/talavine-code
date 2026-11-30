using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.Coding.Routing;

/// <summary>Model choices come from the same registered providers used for execution.</summary>
public sealed class CodingModelCatalog(ILlmProviderRegistry registry, IEnumerable<INativeLaneRunner> nativeRunners,
    CodingCatalogLifetime? lifetime = null)
{
    public async Task<IReadOnlyList<string>> GetModelsAsync(CodingLane lane, CancellationToken ct = default)
        => (await GetCatalogAsync(lane, ct).ConfigureAwait(false)).Models;

    public async Task<LlmModelCatalog> GetCatalogAsync(CodingLane lane, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var read = lifetime?.Enter(ct);
        var readToken = read?.Token ?? ct;
        var providerName = lane.IsNative
            ? nativeRunners.FirstOrDefault(r => r.Supports(lane))?.ModelCatalogProvider
            : lane.Provider;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(readToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var provider = registry.GetProvider(providerName ?? lane.Provider)
            ?? throw new InvalidOperationException("The model provider is not configured.");
        LlmModelCatalog catalog;
        if (provider is ILlmModelCatalogProvider discovery)
        {
            try
            {
                catalog = await discovery.GetModelCatalogAsync(timeout.Token).ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
            }
            catch (Exception) when (timeout.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();
                readToken.ThrowIfCancellationRequested();
                catalog = new([], "Configured model") { UnavailableReason = "Model discovery timed out." };
            }
        }
        else
        {
            catalog = new([], "Configured model") { UnavailableReason = "Model discovery is unavailable for this provider." };
        }
        ct.ThrowIfCancellationRequested();
        readToken.ThrowIfCancellationRequested();
        return catalog with { Models = new[] { lane.Model }.Concat(catalog.Models).Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
    }
}
