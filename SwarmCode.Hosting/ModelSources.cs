using System.Text.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.Configuration;
using SwarmCore.LlmRouting.Providers;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCode.Hosting;

public sealed record ModelSourcesDocument(long Revision, IReadOnlyList<ConfiguredModelSource> Sources)
{
    public Guid Generation { get; init; }
    [JsonIgnore] internal string? ReadStamp { get; init; }
    internal (Guid Generation, long Revision, string? Stamp) Identity => (Generation, Revision, ReadStamp);
    public IReadOnlyList<ManagedOllamaArtifact> ManagedArtifacts { get; init; } = [];
    public IReadOnlyList<LocalModelPreference> LocalModels { get; init; } = [];
    public bool PreferLocalModelsOnDecline { get; init; } = true;
}

/// <summary>Owns a separate revisioned document; a stale settings tab cannot overwrite another writer.</summary>
public sealed partial class ModelSourcesStore(SwarmCodeDataPaths paths) : IOllamaArtifactAdmission
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string path = Path.Combine(paths.RootDirectory, "model-sources.json");

    /// <summary>The file this store owns.</summary>
    public string FilePath => path;

    /// <summary>The saved sources. Strict: a damaged file throws, so Settings never saves over it.</summary>
    public ModelSourcesDocument Read()
    {
        var identity = ReadIdentity();
        var bytes = ReadBytes(path);
        if (identity?.ManagedHash is { } hash && !MatchesManagedState(bytes, identity, hash))
        {
            // The witness is committed before the checked replacement is published. A process
            // that dies between them leaves its exact staged document available for recovery.
            bytes = ReadBytes(path + ".pending");
            if (bytes is null || Convert.ToHexString(SHA256.HashData(bytes)) != identity.PendingDocumentHash ||
                !MatchesManagedState(bytes, identity, hash))
                throw new InvalidDataException("Managed model settings have changed or are missing. Restore the matching saved files before inference.");
        }
        if (bytes is null)
        {
            if (identity?.ManagedKeys.Length > 0) throw new InvalidDataException("Managed model settings are missing. Restore the model sources file before inference.");
            return new(0, []) { ReadStamp = identity?.Generation.ToString("N") };
        }
        var document = Parse(bytes);
        if (identity is { ManagedKeys.Length: > 0 } &&
            (identity.Generation != document.Generation || identity.ManagedKeys.Except(document.ManagedArtifacts.Select(Key)).Any()))
            throw new InvalidDataException("Managed model settings have been replaced. Restore the matching model sources file before inference.");
        return document with { ReadStamp = Convert.ToHexString(SHA256.HashData(bytes)) };
    }

    private static ModelSourcesDocument Parse(byte[] bytes) =>
        JsonSerializer.Deserialize<ModelSourcesDocument>(bytes, Json) is { Sources: not null, ManagedArtifacts: not null } document
            ? document : throw new InvalidDataException("The saved file is not a model-sources document.");

    private static byte[]? ReadBytes(string file)
    {
        try { return File.ReadAllBytes(file); }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static string ManagedHash(ModelSourcesDocument document) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(document.ManagedArtifacts.OrderBy(Key, StringComparer.Ordinal), Json)));

    private static bool MatchesManagedState(byte[]? bytes, DocumentIdentity identity, string hash) =>
        bytes is not null && Parse(bytes) is { } doc && doc.Generation == identity.Generation && ManagedHash(doc) == hash;

    /// <summary>
    /// The saved sources for composing a workspace: an optional settings file that cannot be read must not stop every
    /// repository from opening. Returns no sources and a plain description naming the file, which is left untouched
    /// (the strict <see cref="Read"/> behind Settings still refuses to overwrite it).
    /// </summary>
    public ModelSourcesDocument ReadOrEmpty(out string? problem)
    {
        try
        {
            problem = null;
            return Read();
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            problem = $"Talavine Code could not read {path} ({ex.GetType().Name}). Restore the matching model source settings and reload.";
            return new(0, []);
        }
    }

    public async Task SaveAsync(ModelSourcesDocument value, CancellationToken ct = default)
    {
        foreach (var source in value.Sources) source.Validate();
        foreach (var model in value.LocalModels)
        {
            OllamaSetupClient.ValidateEndpoint(model.Endpoint);
            OllamaSetupClient.NormalizeModel(model.Model);
            if (string.IsNullOrWhiteSpace(model.Digest) || !Enum.IsDefined(model.Behavior))
                throw new InvalidOperationException("Refresh installed models before saving their classification.");
        }
        if (value.LocalModels.DistinctBy(m => (LocalModelBehaviors.EndpointKey(m.Endpoint), m.Model, m.Digest)).Count() != value.LocalModels.Count)
            throw new InvalidOperationException("Duplicate local model preferences.");
        if (value.Sources.Select(s => s.Id).Distinct().Count() != value.Sources.Count ||
            value.Sources.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != value.Sources.Count ||
            value.Sources.Select(s => s.Provider).Distinct(StringComparer.OrdinalIgnoreCase).Count() != value.Sources.Count)
            throw new InvalidOperationException("Use unique source names and one connection per built-in provider. Custom connections may be added independently.");
        Directory.CreateDirectory(paths.RootDirectory);
        using var lease = await LeaseAsync(ct);
        var current = Read();
        RequireBaseline(current, value);
        await WriteCurrentAsync(current, value with { ManagedArtifacts = current.ManagedArtifacts }, ct);
    }

    private static void RequireBaseline(ModelSourcesDocument current, ModelSourcesDocument expected)
    {
        if (current.Identity != expected.Identity)
            throw new InvalidOperationException("Model sources changed. Reload before saving; your draft has been preserved.");
    }

    private async Task WriteCurrentAsync(ModelSourcesDocument current, ModelSourcesDocument next, CancellationToken ct)
    {
        next = next with { Revision = checked(current.Revision + 1), Generation = current.Generation == Guid.Empty ? Guid.NewGuid() : current.Generation };
        var identity = ReadIdentity();
        var pending = path + ".pending";
        if (identity?.PendingDocumentHash is { } previous && previous == current.ReadStamp &&
            ReadBytes(pending) is { } committed && Convert.ToHexString(SHA256.HashData(committed)) == previous)
            File.Move(pending, path, true);
        var keys = next.ManagedArtifacts.Select(Key).Order(StringComparer.Ordinal).ToArray();
        var hash = keys.Length == 0 ? null : ManagedHash(next);
        if (hash is not null && (identity?.ManagedHash != hash || identity.Generation != next.Generation))
        {
            await AtomicWriteAsync(pending, next, ct);
            var staged = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(pending, ct)));
            await AtomicWriteAsync(path + ".identity", new DocumentIdentity(next.Generation, keys, hash, staged), ct);
            File.Move(pending, path, true);
        }
        else
        {
            await AtomicWriteAsync(path, next, ct);
            if (identity?.Generation != next.Generation)
                await AtomicWriteAsync(path + ".identity", new DocumentIdentity(next.Generation, keys), CancellationToken.None);
        }
    }

    private sealed record DocumentIdentity(Guid Generation, string[] ManagedKeys, string? ManagedHash = null, string? PendingDocumentHash = null);
    private static string Key(ManagedOllamaArtifact row) => ManagedOllamaArtifact.EndpointKey(row.Endpoint) + "\n" + ManagedOllamaArtifact.ModelKey(row.Model);
    private DocumentIdentity? ReadIdentity()
    {
        try { return JsonSerializer.Deserialize<DocumentIdentity>(File.ReadAllBytes(path + ".identity"), Json) is { ManagedKeys: not null } identity
            ? identity : throw new InvalidDataException("The model sources identity is unreadable."); }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static async Task AtomicWriteAsync<T>(string path, T value, CancellationToken ct)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(value, Json), ct);
            ct.ThrowIfCancellationRequested();
            File.Move(tmp, path, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
    private async Task<FileStream> LeaseAsync(CancellationToken ct)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < until) { await Task.Delay(25, ct); }
            catch (IOException ex)
            {
                throw new TimeoutException("Another Talavine Code process is holding the model sources. Close it or wait, then retry.", ex);
            }
        }
    }
}

public static class ModelSourcesRegistration
{
    public static IServiceCollection AddSwarmCodeModelSources(this IServiceCollection services, SwarmCodeDataPaths paths, IConfiguration? configuration = null)
    {
        var sources = new ModelSourcesStore(paths).ReadOrEmpty(out _).Sources;
        services.AddSingleton<ModelSourcesStore>();
        services.AddSingleton<IOllamaArtifactAdmission>(sp => sp.GetRequiredService<ModelSourcesStore>());
        ManagedOllamaCompatibleHandler.Register(services);
        services.AddSingleton<OllamaSetupClient>();
        services.AddOptions<Models.OllamaVisionStorageOptions>();
        if (configuration is not null) services.Configure<Models.OllamaVisionStorageOptions>(configuration.GetSection("Coding:OllamaVisionStorage"));
        services.AddSingleton<SwarmCore.LlmRouting.LocalRuntime.IOllamaVisionArtifactStore, Models.OllamaVisionArtifactStore>();
        services.AddSingleton<SwarmCore.LlmRouting.LocalRuntime.OllamaVisionRepair>();
        services.TryAddSingleton<SwarmCore.Agent.Procedures.IAgentProcedureStore, Projects.FileAppProcedureStore>();
        services.AddSingleton<OpenModelDiscovery>();
        services.AddSingleton<OllamaCodingLaneSource>();
        var laneSource = services.LastOrDefault(d => d.ServiceType == typeof(ICodingLaneSource));
        if (laneSource is null || laneSource.ImplementationType == typeof(OptionsCodingLaneSource))
        {
            if (laneSource is not null) services.Remove(laneSource);
            services.AddSingleton<ICodingLaneSource>(sp => sp.GetRequiredService<OllamaCodingLaneSource>());
        }
        // Downloads are explicit setup actions, never a surprise side effect of a fallback attempt.
        services.PostConfigure<OllamaProviderOptions>(o => o.AutoPullMissingModels = false);
        foreach (var source in sources.Where(s => s.Enabled))
        {
            source.Validate();
            switch (source.Kind)
            {
                case "OpenRouter":
                    services.PostConfigure<OpenRouterProviderOptions>(o => { o.Endpoint = source.Endpoint; o.DefaultModel = source.Model; });
                    break;
                case "Ollama":
                    services.PostConfigure<OllamaProviderOptions>(o => { o.Endpoint = source.Endpoint; o.DefaultModel = source.Model; o.Nodes.Clear(); o.AutoPullMissingModels = false; });
                    break;
                case "LMStudio":
                    services.PostConfigure<LMStudioProviderOptions>(o => { o.Endpoint = source.Endpoint; o.DefaultModel = source.Model; });
                    break;
                case "Compatible":
                    services.AddSingleton<ILlmProvider>(sp => ConfiguredCompatibleProvider.Create(source,
                        sp.GetRequiredService<ILlmApiKeyProvider>(), sp.GetRequiredService<IHttpClientFactory>(),
                        sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()));
                    break;
            }
        }
        // Runs after seeding and preserves the user's existing lane ordering and policy.
        services.PostConfigure<CodingLaneOptions>(options =>
        {
            foreach (var source in sources.Where(s => s.Enabled))
            {
                var index = options.Lanes.FindIndex(l => l.Name.Equals(source.Name, StringComparison.OrdinalIgnoreCase));
                if (index >= 0 && !options.Lanes[index].Provider.Equals(source.Provider, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Source name '{source.Name}' conflicts with an existing lane. Choose another source name.");
                var lane = new CodingLane(source.Name, source.Provider, source.Model)
                { ModelLocation = CodingModelLocations.ReviewedEndpoint(source.Provider, source.Endpoint), Description = $"{source.Name} ({source.Kind})", Priority = index >= 0 ? options.Lanes[index].Priority : options.Lanes.Count + 20,
                    PreferOnDecline = index >= 0 && options.Lanes[index].PreferOnDecline,
                    ReducedRefusal = (index >= 0 && options.Lanes[index].ReducedRefusal)
                        || LocalModelBehaviors.Classify(source.Model).ReducedRefusal };
                if (index >= 0) options.Lanes[index] = lane; else options.Lanes.Add(lane);
            }
        });
        return services;
    }
}
