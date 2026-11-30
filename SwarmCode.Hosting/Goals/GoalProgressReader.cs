using SwarmCore.Agent.Communication;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.Observability;
using SwarmCore.Coding.SelfImprovement;

namespace SwarmCode.Hosting.Goals;

/// <summary>Read-only composition of existing owning stores. UI callers run data work off the dispatcher.</summary>
public sealed class GoalProgressReader(FileCodingGoalStore goals, IGoalResultLedger results, IGoalReportLedger reports,
    ICodingGoalLedger ledger, ISelfImprovementBacklog? repairs = null,
    Func<string, IReadOnlyList<SwarmCore.Coding.Agents.AgentModelRoute>>? observeRoutes = null) : ICodingGoalProgressReader
{
    public async Task<GoalProgressData?> ReadAsync(Guid goalId, int resultOffset = 0, int activityOffset = 0, CancellationToken ct = default)
    {
        var goal = await goals.GetAsync(goalId, ct).ConfigureAwait(false);
        if (goal is null) return null;
        var outcomes = await results.ListAsync(goalId, Math.Max(0, resultOffset), 50, ct).ConfigureAwait(false);
        var daily = await reports.ListAsync(goalId, 0, 30, ct).ConfigureAwait(false);
        var activity = await ledger.ReadAsync(goalId, Math.Max(0, activityOffset), 100, true, ct).ConfigureAwait(false);
        var backlog = repairs is null ? [] : await repairs.ListAsync(ct).ConfigureAwait(false);
        // No unrelated repair can illuminate this goal's milestones. Old intent remains historical, not current.
        var matching = backlog.Where(i => i.GoalRepair?.GoalId == goalId)
            .OrderByDescending(i => i.LastSeenUtc).Take(10).Select(i => RepairProgressView.From(i, goal)).ToArray();
        return new(goalId, goal.ConversationId, GoalProgressView.Text(goal.ObjectiveText, 4000), CodingGoalStatus.Label(goal.Status), goal.AttemptCount,
            GoalProgressView.Group(goalId, outcomes.Results, daily.Reports), outcomes.Total, outcomes.Offset, outcomes.Results.Count, outcomes.HasMore,
            GoalProgressView.Describe(activity?.Entries ?? []), activity?.Total ?? 0, activity?.Offset ?? 0, activity?.Entries.Count ?? 0, activity?.HasMore ?? false,
            daily.Reports.Where(r => r.GoalId == goalId).ToArray(), matching, GoalProgressView.Text(goal.LastFailure, 8000))
            { AttentionSummary = GoalProgressView.Attention(goal.Status), StartingModel = GoalProgressView.Text(goal.Model, 160), ModelRoutes = observeRoutes?.Invoke(goal.ConversationId).TakeLast(12).ToArray() ?? [] };
    }
}
