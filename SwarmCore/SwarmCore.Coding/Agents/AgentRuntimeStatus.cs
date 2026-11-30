namespace SwarmCore.Coding.Agents;

public enum AgentPresence { Unknown, Present, Absent }
public enum AgentActivity { Unknown, Working, Idle }
public enum AgentResumability { Unknown, Live, Resumable }
public enum AgentReportReadiness { Ready, Deferred, CollectOnly }
public enum AgentHandoffState { Pending, Dispatching, Accepted, Uncertain, NeedsAttention, Collected }

/// <summary>Host-owned observation. Sequence is monotonic within the current team owner.</summary>
public sealed record AgentRuntimeObservation(long Sequence, DateTime ObservedUtc, AgentPresence Presence,
    AgentActivity Activity, AgentResumability Resumability, int NeedsInputCount = 0, string? NeedsInputReason = null,
    string Source = "runner", DateTime? ActivityObservedUtc = null)
{
    public IReadOnlyList<AgentModelRoute> ModelRoutes { get; init; } = [];
}

/// <summary>Actual host-selected route events, bounded per runner. Not a billing or token-usage measurement.</summary>
public sealed record AgentModelRoute(string Lane, string? Provider, string Model, Routing.CodingModelLocation Location,
    DateTime ObservedUtc, string Origin = "Selected for a turn");

public sealed record AgentRuntimeStatus(AgentPresence Presence, AgentActivity Activity, AgentResumability Resumability,
    int NeedsInputCount, string? NeedsInputReason, DateTime? ObservedUtc, string? Source)
{
    public IReadOnlyList<AgentModelRoute> ModelRoutes { get; init; } = [];
    public string Label => NeedsInputCount > 0 ? "Needs your input"
        : Activity == AgentActivity.Working ? "Working"
        : Activity == AgentActivity.Idle ? "Idle" : "Status unknown";

    public static AgentRuntimeStatus From(AgentRuntimeObservation? evidence, DateTime now, TimeSpan maxAge)
    {
        if (evidence is null || evidence.ObservedUtc > now || now - evidence.ObservedUtc > maxAge)
            return new(AgentPresence.Unknown, AgentActivity.Unknown, AgentResumability.Unknown, 0, null,
                evidence?.ObservedUtc, evidence?.Source);
        var activityAt = evidence.ActivityObservedUtc ?? evidence.ObservedUtc;
        var activity = activityAt > now || now - activityAt > maxAge ? AgentActivity.Unknown : evidence.Activity;
        return new(evidence.Presence, activity, evidence.Resumability,
            Math.Max(0, evidence.NeedsInputCount), evidence.NeedsInputReason, evidence.ObservedUtc, evidence.Source)
            { ModelRoutes = evidence.ModelRoutes.Where(r => r.ObservedUtc <= now).TakeLast(12).ToArray() };
    }
}

/// <summary>One result obligation. Dispatching survives a crash as Uncertain, never as permission to replay.</summary>
public sealed record AgentHandoff(string Id, AgentHandoffState State = AgentHandoffState.Pending,
    int Attempts = 0, DateTime? LastAttemptUtc = null, DateTime? NextAttemptUtc = null, string? Reason = null)
{
    public string? Attention => State switch
    {
        AgentHandoffState.Uncertain => "Report delivery is unconfirmed. Inspect the parent session or collect the saved report.",
        AgentHandoffState.NeedsAttention => "Report delivery needs attention. Open the parent session or collect the saved report.",
        AgentHandoffState.Pending when Attempts > 0 => "Report delivery will retry.",
        _ => null,
    };
}
