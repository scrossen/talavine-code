namespace SwarmCore.Coding.Supervision;

public enum SupervisionMode { Off, Shadow, Active }
public enum SupervisorExit { Running, UserQuit, Maintenance }
public enum WatchdogAction { Observe, Restart, Hold }
public sealed record SupervisedGoal(Guid Id, string ConversationId, string WorkIntentDigest);
public sealed record GoalSupervisionObservation(Guid GoalId, long Version, string State, string Plan, DateTimeOffset ObservedAt);
public sealed record SupervisionHandoff(long ExpectedGeneration, string ExternalOwner, string EvidenceDigest,
    bool Released, IReadOnlyList<SupervisedGoal> Goals);
public sealed record SupervisorHost(string Instance, int ProcessId, long StartTimeUtcTicks, string Executable,
    DateTimeOffset PulseAt, DateTimeOffset UiAt, long Sequence)
{
    public bool WaitingForHuman { get; init; }
}
public sealed record SupervisionState
{
    public long Revision { get; init; }
    public string? ProfileRoot { get; init; }
    public long Generation { get; init; }
    public SupervisionMode Mode { get; init; }
    public SupervisorExit Exit { get; init; } = SupervisorExit.UserQuit;
    public IReadOnlyList<SupervisedGoal> Goals { get; init; } = [];
    public IReadOnlyList<GoalSupervisionObservation> GoalObservations { get; init; } = [];
    public DateTimeOffset? CheckpointAt { get; init; }
    public string? CheckpointBlocker { get; init; }
    public string? AttentionNotifiedKey { get; init; }
    public string? HandoffDigest { get; init; }
    public string? ExternalOwner { get; init; }
    public bool ExternalOwnerReleased { get; init; }
    public SupervisorHost? Host { get; init; }
    public string? Executable { get; init; }
    public string? ExecutableHash { get; init; }
    public string? BundleSealHash { get; init; }
    public string? SigningIdentifier { get; init; }
    public string? SigningTeam { get; init; }
    public string? WatchdogExecutable { get; init; }
    public string? WatchdogHash { get; init; }
    public int Restarts { get; init; }
    public bool RecoveryHeld { get; init; }
    public DateTimeOffset? LastRestartAt { get; init; }
    public DateTimeOffset? HealthySince { get; init; }
    public DateTimeOffset? NextRestartAt { get; init; }
    public string? RestartToken { get; init; }
    public string? StartupToken { get; init; }
    public long WatchdogGeneration { get; init; }
    public SupervisorHost? WatchdogHost { get; init; }
    public DateTimeOffset? WatchdogAt { get; init; }
    public bool WatchdogRegistered { get; init; }
    public string Status { get; init; } = "Supervision is off.";
    public IReadOnlyList<string> Events { get; init; } = [];
}
public sealed record WatchdogDecision(WatchdogAction Action, string Reason);

/// <summary>Deterministic health procedure. Work progress is deliberately not a liveness signal.
/// Waiting for a model, a tool, a person or retry time does not authorize a restart.</summary>
public static class SupervisionPolicy
{
    public static string Intent(SwarmCore.Agent.Continual.ContinualObjectiveSnapshot goal)
    {
        // Retain authored/unknown scope fields; exclude known runtime dependency bookkeeping and prior instruction history.
        var payload = goal.ExecutorPayloadJson is null ? null : System.Text.Json.Nodes.JsonNode.Parse(goal.ExecutorPayloadJson)?.AsObject();
        foreach (var key in new[] { nameof(Goals.CodingGoalPayload.EmailWaits), nameof(Goals.CodingGoalPayload.EmailWaitParked), nameof(Goals.CodingGoalPayload.EmailWakePending), nameof(Goals.CodingGoalPayload.HostSuspension), nameof(Goals.CodingGoalPayload.InstructionHistory) }) payload?.Remove(key);
        return SelfImprovement.GoalRepairLink.Intent(goal with { ExecutorPayloadJson = payload?.ToJsonString() }, true);
    }
    public static bool CanContinue(SupervisedGoal binding, SwarmCore.Agent.Continual.ContinualObjectiveSnapshot goal, DateTimeOffset now)
        => binding.Id == goal.Id && binding.ConversationId == goal.ConversationId
           && binding.WorkIntentDigest == Intent(goal)
           && goal.PartitionKey == Goals.CodingGoalOrchestrator.Partition && goal.Mission is null
           && (goal.LeaseExpiresAtUtc is null || goal.LeaseExpiresAtUtc <= now)
           // The owning state machine includes the saved long attention retry schedule.
           // It also excludes user pauses, unknown outcomes, input waits and terminal work.
           && new SwarmCore.Agent.Continual.ContinualObjectiveStateMachine(new SnapshotClock(now), new()).IsDue(goal);

    /// <summary>Human-authored correction of an already adopted goal. Preserve global controls and every other binding.</summary>
    public static SupervisionState RefreshExistingGoalIntent(SupervisionState state,long expectedGeneration,
        SupervisedGoal expectedBinding,SwarmCore.Agent.Continual.ContinualObjectiveSnapshot corrected,DateTimeOffset now)
    {
        if(state.Generation!=expectedGeneration || state.Goals.Count(binding=>binding.Id==expectedBinding.Id)!=1
            || state.Goals.Single(binding=>binding.Id==expectedBinding.Id)!=expectedBinding)
            throw new InvalidOperationException("Supervision changed while these instructions were being corrected. Reload its current state.");
        if(state.ExternalOwner is not null && !state.ExternalOwnerReleased)
            throw new InvalidOperationException("The external controller must release ownership before the adopted instructions can change.");
        if(corrected.Id!=expectedBinding.Id || corrected.ConversationId!=expectedBinding.ConversationId
            || corrected.PartitionKey!=Goals.CodingGoalOrchestrator.Partition || corrected.ExecutorKey!=Goals.CodingGoalOrchestrator.ExecutorKey
            || corrected.Mission is not null || corrected.Status!=SwarmCore.Agent.Continual.ContinualObjectiveStatus.Paused
            || corrected.LeaseToken is not null)
            throw new InvalidOperationException("Only the exact paused, unleased adopted goal can refresh its instruction binding.");
        var digest=Intent(corrected);
        if(digest==expectedBinding.WorkIntentDigest) return state;
        return Event(state with {Generation=checked(state.Generation+1),Goals=state.Goals.Select(binding=>binding.Id==expectedBinding.Id
            ? binding with {WorkIntentDigest=digest}:binding).ToArray()},"The existing adopted goal now references the person's corrected instructions; current supervision controls are preserved.",now);
    }
    private sealed class SnapshotClock(DateTimeOffset now) : TimeProvider
    { public override DateTimeOffset GetUtcNow() => now; }

    public static SupervisionState RecordPulse(SupervisionState state, SupervisorHost host, bool newHost)
    {
        var now = host.PulseAt;
        var previous = state.Host;
        var fresh = host.UiAt <= now && now - host.UiAt <= TimeSpan.FromSeconds(15)
            && previous is not null && previous.PulseAt <= now && now - previous.PulseAt <= TimeSpan.FromSeconds(15)
            && previous.UiAt <= previous.PulseAt && previous.PulseAt - previous.UiAt <= TimeSpan.FromSeconds(15);
        var since = newHost || !fresh ? now : state.HealthySince ?? now;
        return state with { Host = host, HealthySince = since,
            Restarts = fresh && now - since >= HealthyReset ? 0 : state.Restarts };
    }
    public static readonly TimeSpan HangBudget = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan HealthyReset = TimeSpan.FromMinutes(10);
    public static WatchdogDecision Evaluate(SupervisionState state, DateTimeOffset now, bool exactProcessAlive,
        bool installationOwned, bool artifactMatches)
    {
        if (state.Mode != SupervisionMode.Active) return new(WatchdogAction.Observe, state.Mode == SupervisionMode.Off
            ? "Supervision is off; no automatic continuation or restart." : "Observation only; recovery is not enabled.");
        if (state.ExternalOwner is not null && !state.ExternalOwnerReleased) return new(WatchdogAction.Hold, "Waiting for the previous controller to release ownership.");
        if (state.Exit != SupervisorExit.Running) return new(WatchdogAction.Hold, state.Exit == SupervisorExit.UserQuit
            ? "The app was intentionally closed. Open it to supervise again." : "The installation helper owns this restart.");
        if (installationOwned) return new(WatchdogAction.Hold, "An updater or repair installation owns this restart.");
        if (!artifactMatches) return new(WatchdogAction.Hold, "The installed app changed. Verify it before watchdog recovery.");
        if (state.RecoveryHeld) return new(WatchdogAction.Hold, "Recovery is held after an unconfirmed process transition. Inspect and rearm supervision.");
        if (state.Goals.Count == 0 || state.Host is null) return new(WatchdogAction.Hold, "No adopted goal and host identity are available.");
        if (state.Host.Executable != state.Executable) return new(WatchdogAction.Hold, "The observed host is not the pinned installed app.");
        if (state.Restarts >= 3) return new(WatchdogAction.Hold, "Recovery stopped after three recovery attempts. Inspect the failure before rearming.");
        if (state.NextRestartAt > now) return new(WatchdogAction.Observe, "Waiting for the saved restart backoff.");
        if (state.Host.PulseAt > now || state.Host.UiAt > now) return new(WatchdogAction.Hold, "Host clock evidence is inconsistent.");
        if (exactProcessAlive && now - state.Host.PulseAt < HangBudget && (now - state.Host.UiAt < HangBudget || state.Host.WaitingForHuman))
            return new(WatchdogAction.Observe, "The app and UI dispatcher are responsive.");
        return new(WatchdogAction.Restart, exactProcessAlive ? "The app dispatcher or independent heartbeat stopped responding."
            : "The exact supervised app process exited unexpectedly.");
    }
    public static TimeSpan Backoff(int attempts) => TimeSpan.FromSeconds(Math.Min(300, 15 * Math.Pow(2, Math.Max(0, attempts - 1))));
    public static SupervisionState Event(SupervisionState state, string message, DateTimeOffset now)
        => state with { Status = message, Events = state.Events.Append($"{now:O} {message}").TakeLast(32).ToArray() };
}
