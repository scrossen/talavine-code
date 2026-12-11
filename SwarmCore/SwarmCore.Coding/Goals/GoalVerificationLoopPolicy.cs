using SwarmCore.Agent.Continual;

namespace SwarmCore.Coding.Goals;

/// <summary>Result of checking whether a goal is spinning in consecutive non-mutating check/verification attempts.</summary>
public sealed record GoalVerificationLoopAssessment(
    bool IsLooping,
    bool ShouldParkForAttention,
    int ConsecutiveNonMutatingAttempts,
    int NonMutatingToolCallsInStreak,
    string? ContinuationGuidance,
    string? AttentionReason);

/// <summary>
/// Detects "verification hell": consecutive attempts since the latest user resume that execute
/// read-only/inspection tools without producing local changes, external actions, or proof progress.
/// </summary>
public static class GoalVerificationLoopPolicy
{
    public const int DefaultNudgeThreshold = 4;
    public const int DefaultParkThreshold = 6;

    public static GoalVerificationLoopAssessment Assess(
        ContinualObjectiveSnapshot objective,
        int nudgeThreshold = DefaultNudgeThreshold,
        int parkThreshold = DefaultParkThreshold)
    {
        ArgumentNullException.ThrowIfNull(objective);
        nudgeThreshold = Math.Max(1, nudgeThreshold);
        parkThreshold = Math.Max(nudgeThreshold, parkThreshold);

        if (objective.Receipts.Count == 0)
            return new(false, false, 0, 0, null, null);

        var proofObservationKeys = new HashSet<(int Attempt, string ToolCallId)>();
        foreach (var receipt in objective.Receipts)
        {
            if (receipt.HostResolution?.Observations is { Count: > 0 } observations)
            {
                foreach (var obs in observations)
                    proofObservationKeys.Add((obs.Attempt, obs.ToolCallId));
            }
        }

        var payload = CodingGoalPayload.Read(objective);
        var resumeAttemptFloor = payload.LastUserControl is { Control: CodingGoalControl.Resume }
            ? (payload.RepairObservationAfterAttempt ?? 0)
            : 0;
        DateTimeOffset? resumeUtc = payload.LastUserControl is { Control: CodingGoalControl.Resume } ctrl
            ? ctrl.AtUtc
            : null;

        var streakAttempts = 0;
        var streakToolCalls = 0;
        string? newerTreeDigest = null;

        foreach (var group in objective.Receipts
                     .GroupBy(r => r.Attempt)
                     .OrderByDescending(g => g.Key))
        {
            if (group.Key <= resumeAttemptFloor)
                break;

            var completed = group.Where(r => r.State == ContinualToolReceiptState.Completed).ToList();
            if (completed.Count == 0)
                continue;

            if (resumeUtc is { } boundary && completed.All(r => (r.CompletedAtUtc ?? r.StartedAtUtc) <= boundary))
                break;

            var attemptTreeDigest = completed
                .Select(r => r.CodingTreeDigest)
                .LastOrDefault(d => !string.IsNullOrWhiteSpace(d));
            if (newerTreeDigest is not null
                && !string.IsNullOrWhiteSpace(attemptTreeDigest)
                && !string.Equals(attemptTreeDigest, newerTreeDigest, StringComparison.Ordinal))
            {
                break;
            }
            if (!string.IsNullOrWhiteSpace(attemptTreeDigest))
                newerTreeDigest = attemptTreeDigest;

            var madeMutatingOrProofProgress = completed.Any(r =>
                r.SideEffect is ContinualSideEffectClass.WritesLocal
                    or ContinualSideEffectClass.ExternalSend
                    or ContinualSideEffectClass.Destructive
                    or ContinualSideEffectClass.Unknown
                || r.WorkspaceChangeObserved
                || proofObservationKeys.Contains((r.Attempt, r.ToolCallId)));

            if (madeMutatingOrProofProgress)
                break;

            streakAttempts++;
            streakToolCalls += completed.Count;
        }

        var isLooping = streakAttempts >= nudgeThreshold;
        var shouldPark = streakAttempts >= parkThreshold;

        var guidance = isLooping
            ? $"\n\n[Verification loop guard: The last {streakAttempts} consecutive attempts ran {streakToolCalls} read/check calls without modifying files or settling an external outcome. " +
              "Stop re-checking unchanged state. Either apply the concrete edit/action needed to satisfy the goal, deliver the verified final answer, or clearly report the exact missing requirement/blocker.]"
            : null;

        var attentionReason = shouldPark
            ? $"Goal paused after {streakAttempts} consecutive non-mutating verification attempts ({streakToolCalls} tool calls) without progress. Review the latest findings or clarify the next step before resuming."
            : null;

        return new(isLooping, shouldPark, streakAttempts, streakToolCalls, guidance, attentionReason);
    }
}
