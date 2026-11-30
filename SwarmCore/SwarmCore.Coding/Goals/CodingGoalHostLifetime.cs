using SwarmCore.Abstractions.Processes;
using SwarmCore.Agent.Continual;

namespace SwarmCore.Coding.Goals;

/// <summary>A host shutdown is distinct from a person's explicit Pause. It grants no task authority.</summary>
public sealed record CodingGoalHostExit(string Id, string ProfileIdentity, ExactProcessIdentity Process,
    DateTimeOffset RequestedAtUtc);

public sealed record CodingGoalHostSuspension(CodingGoalHostExit Host, long SuspendedVersion,
    string WorkIntentDigest, ContinualObjectiveStatus PreviousStatus)
{
    /// <summary>Exact prior payload for authority-preserving restoration. One bounded copy lives only until this marker is cleared.</summary>
    public bool OriginalPayloadCaptured { get; init; }
    public string? OriginalExecutorPayloadJson { get; init; }
}

/// <summary>Shared by one desktop host's workspaces. Only the owning host begins shutdown.</summary>
public interface ICodingGoalHostLifetime
{
    CodingGoalHostExit? Stopping { get; }
}
