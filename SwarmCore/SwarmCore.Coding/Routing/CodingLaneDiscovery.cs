using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.Native;
using SwarmCore.LlmRouting.ProviderPacks;
using SwarmCore.LlmRouting.Services;

namespace SwarmCore.Coding.Routing;

/// <summary>Metadata for one installable subscription coding CLI, derived from its provider pack.</summary>
public sealed record SubscriptionCliLaneDescriptor(
    string ProviderName,
    string DisplayName,
    string NativeLaneName,
    string ToolLoopLaneName,
    string Command,
    string NpmPackage,
    string LoginCommandHint);

/// <summary>
/// Host-neutral discovery of the subscription coding CLIs installed on this machine and the lanes
/// they offer: each CLI as a native agent lane (its own tools and loop in the repository) and, as
/// late fallbacks, the same CLI driven through the SwarmCore tool loop. Model ids come from the
/// provider packs, never hard-coded per host. SwarmCode's lane seeder and Talavine's Model Scout
/// lane source both build on it.
/// </summary>
public static class CodingLaneDiscovery
{
    /// <summary>The CLIs that can run as native agents, in default preference order.</summary>
    public static IReadOnlyList<string> NativeCliProviders { get; } =
    [
        SubscriptionCliCatalog.ClaudeCodeProvider,
        SubscriptionCliCatalog.CodexCliProvider,
        SubscriptionCliCatalog.GeminiCliProvider,
        SubscriptionCliCatalog.GrokCliProvider,
    ];

    /// <summary>Metadata for every built-in installable subscription coding CLI.</summary>
    public static IReadOnlyList<SubscriptionCliLaneDescriptor> SubscriptionCliLanes { get; } =
        NativeCliProviders.Select(BuildDescriptor).ToArray();

    /// <summary>
    /// Resolves a lane name (<c>grok-build</c>, <c>grok-tools</c>), provider name (<c>GrokCli</c>,
    /// <c>GrokBuildNative</c>), command (<c>grok</c>, <c>agy</c>), or common alias to its subscription CLI descriptor.
    /// </summary>
    public static bool TryResolveSubscriptionCli(string? nameOrAlias, out SubscriptionCliLaneDescriptor descriptor)
    {
        descriptor = default!;
        if (string.IsNullOrWhiteSpace(nameOrAlias)) return false;
        var normalized = nameOrAlias.Trim().ToLowerInvariant();
        string? provider = normalized switch
        {
            "claude" or "claude-tools" or "claudecode" or "claude-code" or "claude code" or "claudecodenative" => SubscriptionCliCatalog.ClaudeCodeProvider,
            "codex" or "codex-tools" or "codexcli" or "codex-cli" or "codex cli" or "codexnative" => SubscriptionCliCatalog.CodexCliProvider,
            "gemini" or "gemini-cli" or "gemini-tools" or "geminicli" or "gemini cli" or "geminiclinative" or "agy" or "antigravity" => SubscriptionCliCatalog.GeminiCliProvider,
            "grok" or "grok-build" or "grok-tools" or "grokcli" or "grok-cli" or "grok build" or "grok build cli" or "grokbuild" or "grokbuildnative" => SubscriptionCliCatalog.GrokCliProvider,
            _ => null,
        };
        if (provider is null) return false;
        descriptor = SubscriptionCliLanes.First(d => d.ProviderName == provider);
        return true;
    }

    /// <summary>
    /// Merges any newly installed subscription CLI lanes into an auto-seeded lane list so a running
    /// host picks up a newly installed CLI without restarting. Never mutates user-configured custom lanes.
    /// </summary>
    public static IReadOnlyList<CodingLane> MergeInstalledCliLanes(
        IReadOnlyList<CodingLane> existing,
        bool autoSeeded,
        Func<string, bool>? cliInstalled = null)
    {
        if (!autoSeeded) return existing;
        var merged = new List<CodingLane>(existing);
        var names = new HashSet<string>(existing.Select(l => l.Name), StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var lane in NativeLanes(cliInstalled).Concat(ToolLoopFallbackLanes(cliInstalled)))
        {
            if (names.Add(lane.Name))
            {
                merged.Add(lane);
                changed = true;
            }
        }
        return changed ? merged.OrderBy(l => l.Priority).ToArray() : existing;
    }

    private static SubscriptionCliLaneDescriptor BuildDescriptor(string provider)
    {
        var pack = ProviderPackCatalog.GetRequired(provider);
        var cli = pack.SubscriptionCli!;
        var (display, nativeLane, toolLane, loginHint) = provider switch
        {
            SubscriptionCliCatalog.ClaudeCodeProvider => ("Claude Code", "claude", "claude-tools", "claude"),
            SubscriptionCliCatalog.CodexCliProvider => ("Codex", "codex", "codex-tools", "codex login"),
            SubscriptionCliCatalog.GeminiCliProvider => ("Gemini CLI", "gemini-cli", "gemini-tools", "gemini"),
            SubscriptionCliCatalog.GrokCliProvider => ("Grok Build CLI", "grok-build", "grok-tools", "grok login"),
            _ => (provider, cli.Command, cli.Command + "-tools", cli.Command),
        };
        return new SubscriptionCliLaneDescriptor(
            provider,
            display,
            nativeLane,
            toolLane,
            cli.Command,
            cli.NpmPackage,
            loginHint);
    }

    /// <summary>A runnable executable, not just a path: the Windows Store Codex package is visible but not launchable.</summary>
    public static bool IsCliInstalled(string provider)
        => SubscriptionCliDiscovery.ResolveExecutableCandidates(provider)
            .Any(path => File.Exists(path) && !SubscriptionCliDiscovery.IsProtectedDesktopPackageCli(path));

    /// <summary>The CLI's generic default model (for example <c>claude-code:default</c>) from its provider pack.</summary>
    public static string SubscriptionModel(string provider)
    {
        var pack = ProviderPackCatalog.GetRequired(provider);
        var cli = pack.SubscriptionCli!;
        var generic = $"{pack.ModelPrefix}:default";
        return cli.BuiltInModels.Contains(generic, StringComparer.OrdinalIgnoreCase) ? generic : cli.DefaultModel;
    }

    /// <summary>The native-agent provider id for a subscription CLI provider, or null when it has no native runner.</summary>
    public static string? NativeProviderFor(string cliProvider) => cliProvider switch
    {
        SubscriptionCliCatalog.ClaudeCodeProvider => ClaudeCodeNativeLaneRunner.ProviderId,
        SubscriptionCliCatalog.CodexCliProvider => CodexNativeLaneRunner.ProviderId,
        SubscriptionCliCatalog.GeminiCliProvider => GeminiCliNativeLaneRunner.ProviderId,
        SubscriptionCliCatalog.GrokCliProvider => GrokBuildNativeLaneRunner.ProviderId,
        _ => null,
    };

    /// <summary>
    /// Native agent lanes for the installed CLIs: <c>claude</c>, <c>codex</c>, <c>gemini-cli</c>,
    /// <c>grok-build</c> with priorities 0, 1, 2, 3. <paramref name="cliInstalled"/> is a test seam
    /// (defaults to <see cref="IsCliInstalled"/>).
    /// </summary>
    public static IReadOnlyList<CodingLane> NativeLanes(Func<string, bool>? cliInstalled = null)
    {
        var lanes = new List<CodingLane>();
        if (Installed(SubscriptionCliCatalog.ClaudeCodeProvider, cliInstalled))
            lanes.Add(new("claude", ClaudeCodeNativeLaneRunner.ProviderId, SubscriptionModel(SubscriptionCliCatalog.ClaudeCodeProvider))
            {
                Description = "Claude Code (native agent in the repository)",
                SelectionGroup = "Claude",
                Priority = 0,
            });
        if (Installed(SubscriptionCliCatalog.CodexCliProvider, cliInstalled))
            lanes.Add(new("codex", CodexNativeLaneRunner.ProviderId, SubscriptionModel(SubscriptionCliCatalog.CodexCliProvider))
            {
                Description = "Codex (native agent in the repository)",
                SelectionGroup = "ChatGPT",
                Priority = 1,
            });
        if (Installed(SubscriptionCliCatalog.GeminiCliProvider, cliInstalled))
            lanes.Add(new("gemini-cli", GeminiCliNativeLaneRunner.ProviderId, SubscriptionModel(SubscriptionCliCatalog.GeminiCliProvider))
            {
                Description = "Gemini CLI (native agent in the repository)",
                SelectionGroup = "Gemini",
                Priority = 2,
            });
        if (Installed(SubscriptionCliCatalog.GrokCliProvider, cliInstalled))
            lanes.Add(new("grok-build", GrokBuildNativeLaneRunner.ProviderId, SubscriptionModel(SubscriptionCliCatalog.GrokCliProvider))
            {
                Description = "Grok Build CLI (native agent in the repository)",
                SelectionGroup = "Grok",
                Priority = 3,
            });
        return lanes;
    }

    /// <summary>
    /// The installed subscription CLIs driven through the SwarmCore tool loop
    /// (<c>claude-tools</c> 90, <c>codex-tools</c> 91, <c>gemini-tools</c> 92, <c>grok-tools</c> 93):
    /// late fallbacks after native and API lanes. Each shares its subscription CLI's
    /// <see cref="CodingLane.SelectionGroup"/> so the provider dropdown stays top-level
    /// (Claude, ChatGPT, Gemini, Grok) while fallback routing still sees every lane.
    /// </summary>
    public static IReadOnlyList<CodingLane> ToolLoopFallbackLanes(Func<string, bool>? cliInstalled = null)
    {
        var lanes = new List<CodingLane>();
        if (Installed(SubscriptionCliCatalog.ClaudeCodeProvider, cliInstalled))
            lanes.Add(new("claude-tools", SubscriptionCliCatalog.ClaudeCodeProvider, SubscriptionModel(SubscriptionCliCatalog.ClaudeCodeProvider))
            {
                Description = "Claude Code through Talavine Code's own tools (fallback)",
                SelectionGroup = "Claude",
                Priority = 90,
            });
        if (Installed(SubscriptionCliCatalog.CodexCliProvider, cliInstalled))
            lanes.Add(new("codex-tools", SubscriptionCliCatalog.CodexCliProvider, SubscriptionModel(SubscriptionCliCatalog.CodexCliProvider))
            {
                Description = "Codex through Talavine Code's own tools (fallback)",
                SelectionGroup = "ChatGPT",
                Priority = 91,
            });
        if (Installed(SubscriptionCliCatalog.GeminiCliProvider, cliInstalled))
            lanes.Add(new("gemini-tools", SubscriptionCliCatalog.GeminiCliProvider, SubscriptionModel(SubscriptionCliCatalog.GeminiCliProvider))
            {
                Description = "Gemini / Antigravity CLI through Talavine's own tools (fallback)",
                SelectionGroup = "Gemini",
                Priority = 92,
            });
        if (Installed(SubscriptionCliCatalog.GrokCliProvider, cliInstalled))
            lanes.Add(new("grok-tools", SubscriptionCliCatalog.GrokCliProvider, SubscriptionModel(SubscriptionCliCatalog.GrokCliProvider))
            {
                Description = "Grok Build CLI through Talavine Code's own tools (fallback)",
                SelectionGroup = "Grok",
                Priority = 93,
            });
        return lanes;
    }

    private static bool Installed(string provider, Func<string, bool>? cliInstalled)
    {
        try { return (cliInstalled ?? IsCliInstalled)(provider); }
        catch { return false; }
    }
}
