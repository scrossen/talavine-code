using SwarmCore.Agent.Continual;

namespace SwarmCore.Coding.Goals;

/// <summary>Admission for existing host-owned work; never grants a user Resume.</summary>
public static class CodingGoalHostContinuationPolicy
{
    public static bool CanContinue(ContinualObjectiveSnapshot current, DateTimeOffset now)
        => current.PartitionKey == CodingGoalOrchestrator.Partition && current.ExecutorKey == CodingGoalOrchestrator.ExecutorKey
            && current.Mission is null && current.PausedByParentId is null
            && current.ExternalDependency is null && current.TargetClarification is null
            && current.ConstraintConflict is null && current.IntegrationConflict is null
            && !(current.LeaseExpiresAtUtc > now)
            && !(current.NextAttemptAtUtc > now)
            && (current.Status is ContinualObjectiveStatus.RetryScheduled or ContinualObjectiveStatus.VerificationPending or ContinualObjectiveStatus.InProgress
                || HasScheduledAttentionRetry(current) && current.NextAttemptAtUtc <= now);

    public static bool HasScheduledAttentionRetry(ContinualObjectiveSnapshot current)
        => current.Status == ContinualObjectiveStatus.AttentionRequired && current.NextAttemptAtUtc is not null
            && current.Mission is null && current.PausedByParentId is null
            && current.ExternalDependency is null && current.TargetClarification is null
            && current.ConstraintConflict is null && current.IntegrationConflict is null;
}
