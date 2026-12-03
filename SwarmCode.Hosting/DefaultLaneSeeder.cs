using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.Configuration;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCode.Hosting;

/// <summary>
/// Seeds <see cref="CodingLaneOptions.Lanes"/> from what is actually available when the
/// configuration defines none: Claude Code, Codex, Gemini CLI and Grok Build CLI as native agent lanes when their CLIs are
/// installed (each builds the way its own CLI does, in the repository, with its own tools), one
/// lane per BYOK provider that has a key, and finally the installed CLIs through SwarmCore's own
/// tool loop as the last fallbacks. Model ids come from the provider packs /
/// <see cref="LlmProvidersOptions"/> defaults, never hard-coded here.
/// </summary>
public sealed class DefaultLaneSeeder : IPostConfigureOptions<CodingLaneOptions>
{
    // lane name, provider id, selector for the provider's default model
    private static readonly (string Lane, string Provider)[] ByokProviders =
    [
        ("openai", "OpenAI"),
        ("anthropic", "Claude"),
        ("gemini", "Gemini"),
        ("openrouter", "OpenRouter"),
        ("deepseek", "DeepSeek"),
        ("grok", "Grok"),
        ("venice", "Venice"),
    ];

    private readonly ILlmApiKeyProvider _keys;
    private readonly LlmProvidersOptions _providers;
    private readonly Func<string, bool> _cliInstalled;

    public DefaultLaneSeeder(ILlmApiKeyProvider keys, LlmProvidersOptions providers)
        : this(keys, providers, IsCliInstalled)
    {
    }

    /// <summary>Test seam: <paramref name="cliInstalled"/> answers whether a subscription CLI's executable exists.</summary>
    internal DefaultLaneSeeder(ILlmApiKeyProvider keys, LlmProvidersOptions providers, Func<string, bool> cliInstalled)
    {
        _keys = keys;
        _providers = providers;
        _cliInstalled = cliInstalled;
    }

    /// <summary>A runnable executable, not just a path: the Windows Store Codex package is visible but not launchable.</summary>
    private static bool IsCliInstalled(string provider) => CodingLaneDiscovery.IsCliInstalled(provider);

    public void PostConfigure(string? name, CodingLaneOptions options)
    {
        if (options.Lanes.Count > 0) return;

        // Native agent lanes first, then BYOK API lanes, then the CLIs through the tool loop
        // (CodingLaneDiscovery is the host-neutral part Talavine's lane source shares).
        var lanes = new List<CodingLane>(CodingLaneDiscovery.NativeLanes(_cliInstalled));

        var nativeGroups = new HashSet<string>(
            lanes.Select(l => l.SelectionGroup).Where(g => !string.IsNullOrWhiteSpace(g))!,
            StringComparer.OrdinalIgnoreCase);

        var priority = 10;
        foreach (var (lane, provider) in ByokProviders)
        {
            bool hasKey;
            try { hasKey = _keys.HasApiKeyAsync(provider).GetAwaiter().GetResult(); }
            catch { hasKey = false; }
            if (!hasKey) continue;

            var model = DefaultModel(provider);
            if (string.IsNullOrWhiteSpace(model)) continue;
            var selectionGroup = nativeGroups.Contains(provider) ? $"{provider} API" : provider;
            lanes.Add(new CodingLane(lane, provider, model)
            {
                ModelLocation = CodingModelLocations.ReviewedEndpoint(provider, Endpoint(provider)),
                Description = $"{provider} API (BYOK)",
                SelectionGroup = selectionGroup,
                Priority = priority++,
                ReducedRefusal = LocalModelBehaviors.Classify(model).ReducedRefusal,
            });
        }

        // Venice's decline-fallback model (its catalog's most_uncensored trait) is the first stop after another model
        // declines, never the first lane for a new request. One lane, only when Venice has a key and a model is configured.
        if (lanes.Any(l => l.Provider == "Venice") && _providers.Venice.DeclineFallbackModel is { } fallback && !string.IsNullOrWhiteSpace(fallback)
            && !lanes.Any(l => l.Provider == "Venice" && string.Equals(l.Model, fallback.Trim(), StringComparison.Ordinal)))
        {
            lanes.Add(new CodingLane(DeclineFallbackLaneName, "Venice", fallback.Trim())
            {
                ModelLocation = CodingModelLocations.ReviewedEndpoint("Venice", _providers.Venice.Endpoint),
                Description = "Venice API (BYOK), tried first when another model declines a request",
                SelectionGroup = "Venice",
                Priority = priority++,
                PreferOnDecline = true,
                ReducedRefusal = true,
            });
        }

        lanes.AddRange(CodingLaneDiscovery.ToolLoopFallbackLanes(_cliInstalled));
        options.Lanes = lanes;
        options.AutoSeeded = true;
    }

    /// <summary>Name of the seeded Venice lane that takes over after another model declines.</summary>
    public const string DeclineFallbackLaneName = "venice-uncensored";

    private string? Endpoint(string provider) => provider switch
    {
        "OpenAI" => _providers.OpenAI.Endpoint, "Claude" => _providers.Claude.Endpoint, "Gemini" => _providers.Gemini.Endpoint,
        "OpenRouter" => _providers.OpenRouter.Endpoint, "DeepSeek" => _providers.DeepSeek.Endpoint, "Grok" => _providers.Grok.Endpoint,
        "Venice" => _providers.Venice.Endpoint, _ => null,
    };

    private string? DefaultModel(string provider) => provider switch
    {
        "OpenAI" => _providers.OpenAI.DefaultModel,
        "Claude" => _providers.Claude.DefaultModel,
        "Gemini" => _providers.Gemini.DefaultModel,
        "OpenRouter" => _providers.OpenRouter.DefaultModel,
        "DeepSeek" => _providers.DeepSeek.DefaultModel,
        "Grok" => _providers.Grok.DefaultModel,
        "Venice" => _providers.Venice.DefaultModel,
        _ => null,
    };
}
