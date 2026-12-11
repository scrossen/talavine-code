using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.Agent.Routing;

/// <summary>
/// One ranked model route that <see cref="MultiLaneAgentTurnRunner"/> can run an agent turn on.
/// </summary>
public sealed record AgentLane(string Name, string Provider, string Model)
{
    public string? ReasoningEffort { get; init; }
    public string? Description { get; init; }

    /// <summary>Lower numbers are tried first.</summary>
    public int Priority { get; init; }

    /// <summary>
    /// Tried first when another lane declines a request (a refusal), ahead of ordinary lanes.
    /// Never selected first for a fresh request.
    /// </summary>
    public bool PreferOnDecline { get; init; }

    /// <summary>True when the route is labeled reduced-refusal / uncensored.</summary>
    public bool ReducedRefusal { get; init; }

    /// <summary>True when this lane represents a strict user/profile pin that cannot hand off.</summary>
    public bool IsExplicitPin { get; init; }

    /// <summary>Optional route provenance carried through to the inner turn attempt.</summary>
    public LlmOverrideProvenance? RouteProvenance { get; init; }

    /// <summary>Optional preflight skip reason (for example provider disabled in settings) when non-pinned.</summary>
    public string? DisabledReason { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public LocalInferenceRoute? LocalInferenceRoute { get; init; }

    /// <summary>Key for <see cref="AgentLaneHealthTracker"/> cooldowns.</summary>
    public string? HealthKey { get; init; }

    public string Route => string.IsNullOrWhiteSpace(ReasoningEffort)
        ? $"{Provider}/{Model}"
        : $"{Provider}/{Model}:{ReasoningEffort}";

    public string HealthKeyOrName => string.IsNullOrWhiteSpace(HealthKey) ? Name : HealthKey;
}

public sealed record AgentLaneSet
{
    public static AgentLaneSet Empty { get; } = new();

    public IReadOnlyList<AgentLane> Lanes { get; init; } = [];
    public string? DefaultLane { get; init; }
    public bool HandOffOnRefusal { get; init; } = true;
    public int MaxLanesPerRequest { get; init; } = 6;
    public TimeSpan UnavailableLaneCooldown { get; init; } = TimeSpan.FromMinutes(10);
    public string? HealthScope { get; init; }

    public AgentLane? Find(string? name) => string.IsNullOrWhiteSpace(name)
        ? null
        : Lanes.FirstOrDefault(l => string.Equals(l.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    public AgentLane? Resolve(string? name = null)
    {
        if (Lanes.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(name)) return Find(name);
        return Find(DefaultLane) ?? Lanes[0];
    }
}

public sealed class AgentLaneOptions
{
    public const string SectionName = "AgentLanes";

    public bool HandOffOnRefusal { get; set; } = true;
    public int MaxLanesPerRequest { get; set; } = 6;
    public TimeSpan UnavailableLaneCooldown { get; set; } = TimeSpan.FromMinutes(10);
    public int MaxScoutLanes { get; set; } = 4;
    public bool EnableProviderFallbackDiscovery { get; set; } = true;
    public int StuckAfterBlockedCalls { get; set; } = 2;
    public int LaunchDeclinedMaxRetries { get; set; } = 2;
    public TimeSpan LaunchDeclinedRetryDelay { get; set; } = TimeSpan.FromMilliseconds(1500);
    public TimeSpan InteractiveScoutTimeout { get; set; } = TimeSpan.FromSeconds(12);
}
