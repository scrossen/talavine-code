using System.Collections.Concurrent;
using SwarmCore.Agent.Continual;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Files;
using SwarmCore.Coding.Routing;
using System.Text.Json;

namespace SwarmCore.Coding.Goals;

public enum CodingGoalControl { Pause, Resume, Cancel }

/// <summary>The host owns durable storage and deletion; the shared continual engine owns execution transitions.</summary>
public interface ICodingGoalStore : IContinualObjectiveStore
{
    Task RetainLocalInferenceOnlyAsync(Guid id, CancellationToken ct = default)
        => throw new InvalidOperationException("This goal store cannot retain a local inference restriction.");
    /// <summary>Host shutdown only. Preserve task intent and receipts; never turn a user Pause into restart authority.</summary>
    Task<bool> TrySuspendForHostExitAsync(Guid id, long expectedVersion, string claimOwner,
        CodingGoalHostExit host, DateTimeOffset now, CancellationToken ct = default) => Task.FromResult(false);
    Task<bool> TryParkForRepairAsync(Guid id, long expectedVersion, SwarmCore.Coding.SelfImprovement.CodingBlocker blocker,
        DateTimeOffset now, CancellationToken ct = default) => Task.FromResult(false);
    /// <summary>Trusted installed-repair continuation only. CAS the exact stopped baseline; never fabricate a user control.</summary>
    Task<bool> TryResumeAfterRepairAsync(SwarmCore.Coding.SelfImprovement.GoalRepairLink baseline,
        string repairItemId, string installedFixEvidence, DateTimeOffset now, CancellationToken ct = default) => Task.FromResult(false);
    Task<bool> ControlAsync(Guid id, long expectedVersion, CodingGoalControl control, DateTimeOffset now, CancellationToken ct = default);
    Task<bool> UpdateAsync(Guid id, long expectedVersion, string objective, DateTimeOffset now, CancellationToken ct = default,
        IReadOnlyList<CodingAttachment>? attachments = null);
    Task<bool> HoldAsync(Guid id, long expectedVersion, string reason, DateTimeOffset now, CancellationToken ct = default);
    Task<bool> ReconcileAsync(Guid id, string leaseToken, string evidence, DateTimeOffset now, CancellationToken ct = default);
    /// <summary>Trusted host verifier only; never expose this proof writer as a model tool.</summary>
    Task<bool> ResolveReceiptAsync(Guid id, string leaseToken, ContinualReceiptResolution resolution,
        DateTimeOffset now, CancellationToken ct = default) => Task.FromResult(false);
    /// <summary>Explicit human review confirmation for unresolved uncertain receipts; never expose as a model tool.</summary>
    Task<bool> ConfirmReviewedReceiptsAsync(Guid id, long expectedVersion,
        IReadOnlyList<CodingGoalReviewedReceiptTarget> targets, string? note, DateTimeOffset now,
        CancellationToken ct = default) => Task.FromResult(false);
    Task DeleteConversationAsync(string conversationId, CancellationToken ct = default);
}

public sealed record CodingGoalReviewedReceiptTarget(int Attempt, string ToolCallId, string ReceiptSha256);

/// <summary>Trusted host boundary between settled attempts. Returning true transfers continuation
/// responsibility to the host; it must retain the exact saved goal and must not manufacture user controls.</summary>
public interface ICodingGoalRuntimeHandoff
{
    bool TryYield(CodingTurnRequest request, ContinualObjectiveSnapshot settledGoal);
}

/// <summary>A normal, nonterminal stream end; never a cancelled or completed goal.</summary>
public sealed record CodingGoalRuntimeYielded(string TurnId, ContinualObjectiveSnapshot Goal) : TurnEvent(TurnId);

public sealed record CodingGoalChanged(string TurnId, ContinualObjectiveSnapshot Goal) : TurnEvent(TurnId);

public sealed record CodingGoalPayload(IReadOnlyList<CodingAttachment> Attachments, string? RepositoryRoot)
{
    public bool LocalInferenceOnly { get; init; }
    public IReadOnlyList<AgentInstructionRevision> InstructionHistory { get; init; } = [];
    public IReadOnlyList<CodingGoalEmailWait> EmailWaits { get; init; } = [];
    public bool EmailWaitParked { get; init; }
    public bool EmailWakePending { get; init; }
    // Explicit objective replacement has its own authority position. Execution heartbeats and
    // inbox receipt cursors must never become the chronology of authenticated instructions.
    public DateTimeOffset? AuthorityUpdatedAtUtc { get; init; }
    public int? AuthorityAfterMessageCount { get; init; }
    public CodingGoalUserControl? LastUserControl { get; init; }
    public CodingGoalHostSuspension? HostSuspension { get; init; }
    /// <summary>A host-verified repair scheduled this exact saved version; survives a process exit before dispatch.</summary>
    public CodingGoalRepairContinuation? RepairContinuation { get; init; }
    public SwarmCore.Coding.SelfImprovement.CodingBlocker? RepairBlocker { get; init; }
    public int? RepairObservationAfterAttempt { get; init; }

    public static CodingGoalPayload Read(ContinualObjectiveSnapshot goal)
        => goal.ExecutorPayloadJson is null ? new([], null)
            : JsonSerializer.Deserialize<CodingGoalPayload>(goal.ExecutorPayloadJson)
                ?? throw new InvalidDataException("The saved goal references could not be read.");
}

/// <summary>A host-accepted explicit control; retries and leases never create this authority.</summary>
public sealed record CodingGoalUserControl(Guid GoalId, CodingGoalControl Control, DateTimeOffset AtUtc,
    long GoalVersion, ContinualObjectiveStatus PreviousStatus, ContinualObjectiveStatus ResultingStatus);

public sealed record CodingGoalRepairContinuation(string ItemId, long ScheduledVersion, string IntentDigest);

/// <summary>Host-owned observation between attempts, without a model call or second executor.</summary>
public interface ICodingGoalBlockerObserver
{
    Task ObserveAsync(ContinualObjectiveSnapshot goal, CancellationToken ct = default);
}

/// <summary>Host revalidates workspace identity and current permissions before every automatic attempt.</summary>
public interface ICodingGoalRequestPolicy
{
    Task<CodingTurnRequest> PrepareAsync(CodingTurnRequest request, CancellationToken ct = default);
}

/// <summary>Host-provided subordinate context for an already-authorized goal request. Implementations cannot grant authority.</summary>
public interface ICodingGoalRequestEnricher
{
    Task<CodingTurnRequest> EnrichAsync(CodingTurnRequest request, CancellationToken ct);
}

/// <summary>Host-owned fallback preferences. Route pins, capabilities, budgets and permission policy retain precedence.</summary>
public interface ICodingGoalFallbackPolicy
{
    Task<CodingGoalFallbackPreferences?> ResolveFallbackAsync(CodingTurnRequest request, CancellationToken ct);
}
public sealed record CodingGoalFallbackPreferences(bool AllowHandOff, bool PreferLocalFallbacks);

/// <summary>Independently verifies exact outcomes using host-owned protocols; model claims are not proof.</summary>
public interface ICodingGoalReceiptVerifier
{
    Task<IReadOnlyList<ContinualReceiptResolution>> VerifyAsync(ContinualObjectiveSnapshot objective,
        IReadOnlyList<ContinualToolReceipt> observations, CancellationToken ct = default);
}

/// <summary>Shared within one host; store leases also exclude independent host processes.</summary>
public sealed class CodingGoalRuntimeState
{
    internal ConcurrentDictionary<Guid, CancellationTokenSource> Active { get; } = new();

    /// <summary>True while this host process is executing an attempt of the goal (the durable lease is the cross-process truth).</summary>
    public bool IsExecuting(Guid goalId) => Active.ContainsKey(goalId);
}

public static class CodingGoalStatus
{
    public static string Format(ContinualObjectiveSnapshot? goal) => goal is null
        ? "No goal is set. Use /goal followed by what you want achieved."
        : $"Goal: {goal.ObjectiveSummary}\nStatus: {Label(goal.Status)} · {goal.AttemptCount} attempt{(goal.AttemptCount == 1 ? "" : "s")}" +
          (string.IsNullOrWhiteSpace(goal.LastFailure) ? "" : "\n" + goal.LastFailure);

    public static string Label(ContinualObjectiveStatus status) => status switch
    {
        ContinualObjectiveStatus.InProgress => "Working",
        ContinualObjectiveStatus.RetryScheduled => "Continuing",
        ContinualObjectiveStatus.VerificationPending => "Verifying",
        ContinualObjectiveStatus.Completed => "Achieved",
        ContinualObjectiveStatus.WaitingForInput => "Needs your input",
        ContinualObjectiveStatus.AttentionRequired => "Retry scheduled",
        ContinualObjectiveStatus.Paused => "Paused",
        ContinualObjectiveStatus.Cancelled or ContinualObjectiveStatus.Idle => "Cancelled",
        ContinualObjectiveStatus.Uncertain => "Inspect prior actions before resuming",
        _ => status.ToString(),
    };
}
