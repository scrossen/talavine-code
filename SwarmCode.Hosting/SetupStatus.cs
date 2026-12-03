using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCode.Hosting;

/// <summary>
/// Setup inputs and already observed fallback inventory. Reading setup never runs a model or checks a sign-in.
/// </summary>
public sealed record SetupStatus(IReadOnlyList<string> Clis, IReadOnlyList<string> KeyProviders, IReadOnlyList<string> Sources, int ConfiguredRoutes)
{
    /// <summary>Cloud providers that take a pasted API key, in the order Settings lists them.</summary>
    public static IReadOnlyList<string> ApiKeyProviders { get; } = ["OpenAI", "Claude", "Gemini", "OpenRouter", "DeepSeek", "Grok", "HuggingFace", "Venice"];

    public bool HasStartingConfiguration => Clis.Count > 0 || KeyProviders.Count > 0 || Sources.Count > 0 || ConfiguredRoutes > 0;

    public string? StartingModel { get; init; }
    public string? StartingProvider { get; init; }
    public CodingModelLocation StartingLocation { get; init; }
    public bool HasSavedFallbackChoice { get; init; }
    public CodingRefusalFallback Fallback { get; init; } = LocalFallbackNotConfigured;

    private static CodingRefusalFallback LocalFallbackNotConfigured { get; } =
        new(CodingRefusalFallbackState.NotConfigured, "There is no abliterated Ollama fallback recorded in local setup.");

    public static async Task<SetupStatus> ReadAsync(SwarmCodeDataPaths paths, UserSettingsFile settings, Func<string, Task<bool>> hasApiKey,
        Func<string, bool>? cliInstalled = null, CancellationToken ct = default,
        AppPreferences? preferences = null, OllamaCodingLaneSource? live = null)
    {
        cliInstalled ??= CodingLaneDiscovery.IsCliInstalled;
        var clis = await Task.Run(() => CodingLaneDiscovery.NativeCliProviders.Where(cliInstalled).Select(CliName).ToArray(), ct).ConfigureAwait(false);
        var keys = new List<string>();
        foreach (var provider in ApiKeyProviders)
        {
            ct.ThrowIfCancellationRequested();
            if (await hasApiKey(provider).ConfigureAwait(false)) keys.Add(provider);
        }
        return await Task.Run(() =>
        {
            var document = new ModelSourcesStore(paths).ReadOrEmpty(out var problem);
            var configured = settings.ReadLanes();
            var handOff = preferences?.HandOffOnRefusal ?? configured.HandOffOnRefusal;
            var startingLane = preferences?.DefaultLane ?? configured.DefaultLane;
            var startingModel = preferences?.DefaultModel;
            var saved = (document.LocalModels ?? []).Any(model => model is { UseOnDecline: true, Behavior: LocalModelBehavior.Abliterated });
            var (lanes, fallback) = (problem is null ? live : null)?.ReadRouteOptions(startingLane, startingModel, handOff, document)
                ?? (CodingLaneSet.From(configured), CodingRefusalFallback.Unchecked);
            var route = lanes.Find(startingLane);
            var source = document.Sources.FirstOrDefault(source => source.Enabled
                && string.Equals(source.Name, startingLane, StringComparison.OrdinalIgnoreCase));
            var model = startingModel ?? route?.Model ?? source?.Model;
            var location = route is not null && string.Equals(route.Model, model, StringComparison.Ordinal)
                ? route.ModelLocation
                : source is not null ? CodingModelLocations.ReviewedEndpoint(source.Provider, source.Endpoint) : CodingModelLocation.Unknown;
            return new SetupStatus(clis, keys, document.Sources.Where(source => source.Enabled).Select(source => source.Name).ToArray(), configured.Lanes.Count)
            {
                StartingModel = string.IsNullOrWhiteSpace(model) ? null : model,
                StartingProvider = source?.Name ?? route?.SelectionLabel ?? startingLane,
                StartingLocation = location,
                Fallback = ProjectFallback(lanes, document, handOff, fallback, saved, problem is not null),
                HasSavedFallbackChoice = saved,
            };
        }, ct).ConfigureAwait(false);
    }

    private static CodingRefusalFallback ProjectFallback(CodingLaneSet lanes, ModelSourcesDocument document, bool handOff,
        CodingRefusalFallback observed, bool saved, bool settingsUnavailable)
    {
        if (CodingRefusalFallback.WhenOff(lanes, handOff) is { } off) return off;
        if (settingsUnavailable) return new(CodingRefusalFallbackState.Unavailable, "Local model settings could not be read.");
        if (!document.PreferLocalModelsOnDecline)
            return new(CodingRefusalFallbackState.NotPreferred, "The local-model preference is off. Model handoff follows the configured lane order.");
        if (observed.State == CodingRefusalFallbackState.NotConfigured) return LocalFallbackNotConfigured;
        if (observed.State != CodingRefusalFallbackState.Unchecked) return observed;
        if (saved) return new(CodingRefusalFallbackState.Unchecked, "A fallback choice is saved. Check the installed model to confirm its availability.");
        return document.Sources.Any(source => source is { Kind: "Ollama", Enabled: true })
            ? observed : LocalFallbackNotConfigured;
    }

    private static string CliName(string provider) => provider switch
    {
        SubscriptionCliCatalog.ClaudeCodeProvider => "Claude Code",
        SubscriptionCliCatalog.CodexCliProvider => "Codex",
        SubscriptionCliCatalog.GeminiCliProvider => "Gemini CLI",
        SubscriptionCliCatalog.GrokCliProvider => "Grok Build CLI",
        _ => provider,
    };
}
