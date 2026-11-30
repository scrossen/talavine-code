using SwarmCore.Agent.Continual;

namespace SwarmCore.Coding.Supervision;

/// <summary>Execution health is separate from app liveness and the last saved business result.</summary>
public static class GoalSupervisionHealth
{
    public static string? Blocker(SupervisionState state, ContinualObjectiveSnapshot goal, DateTimeOffset now)
    {
        if (state.Mode != SupervisionMode.Active || state.Exit != SupervisorExit.Running
            || !state.Goals.Any(binding => binding.Id == goal.Id && binding.ConversationId == goal.ConversationId
                && binding.WorkIntentDigest == SupervisionPolicy.Intent(goal))
            || goal.Status is ContinualObjectiveStatus.Paused or ContinualObjectiveStatus.Completed
                or ContinualObjectiveStatus.Cancelled or ContinualObjectiveStatus.Idle) return null;
        if (goal.Status == ContinualObjectiveStatus.InProgress && goal.LeaseExpiresAtUtc > now) return null;
        if (state.CheckpointBlocker is { Length: > 0 } blocker) return blocker;
        if (state.GoalObservations.FirstOrDefault(o => o.GoalId == goal.Id)?.State == "ContinuationHeld")
            return "The existing runner could not continue this goal. Saved actions and results are kept.";
        if (goal.NextAttemptAtUtc <= now - SupervisionPolicy.HangBudget
            && CheckpointSince(state) < now - SupervisionPolicy.HangBudget)
            return "Automatic continuation has stopped checking this goal. Its saved work is kept; the app needs to restore supervision.";
        return null;
    }

    private static DateTimeOffset? CheckpointSince(SupervisionState state)
    {
        var check = state.CheckpointAt ?? state.GoalObservations.Select(o => (DateTimeOffset?)o.ObservedAt).Max();
        var startup = state.Host is { StartTimeUtcTicks: > 0 } host ? new DateTimeOffset(host.StartTimeUtcTicks, TimeSpan.Zero) : (DateTimeOffset?)null;
        return startup is not null && (check is null || startup > check) ? startup : check;
    }

    public static string? Attention(SupervisionState state, DateTimeOffset? now = null)
    {
        if (state.Mode != SupervisionMode.Active || state.Exit != SupervisorExit.Running) return null;
        if (state.CheckpointBlocker is { Length: > 0 } blocker) return blocker;
        if (state.Goals.Count > 0 && CheckpointSince(state) < (now ?? DateTimeOffset.UtcNow) - SupervisionPolicy.HangBudget)
            return "Automatic goal checks have stopped. Saved work is kept; open supervision to inspect the stopped checkpoint.";
        var held = state.GoalObservations.FirstOrDefault(o => o.State is "Uncertain" or "AttentionRequired" or "WaitingForInput"
            or "Failed" or "DeliveryBlocked" or "Unavailable" or "Superseded" or "ContinuationHeld");
        return held is null ? null : $"Goal {held.GoalId:D} needs attention. {held.Plan}";
    }
}
