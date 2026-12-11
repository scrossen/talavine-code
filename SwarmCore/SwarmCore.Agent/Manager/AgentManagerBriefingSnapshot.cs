using System.Text;
using SwarmCore.Agent.Continual;

namespace SwarmCore.Agent.Manager;

public sealed record ManagerAgentSummary(
    string Slug,
    string DisplayName,
    string RoleLabel,
    string HealthSeverity,
    string HealthHeadline,
    string HealthExplanation,
    string? SuggestedFix,
    string? CurrentAction,
    bool IsRunning,
    int PendingTasks);

public sealed record ManagerBackgroundTaskSummary(
    Guid Id,
    string ObjectiveSummary,
    string PlainStatus,
    bool IsActive,
    bool NeedsUserAttention,
    string? CurrentStep,
    string? OutcomeSummary,
    int AttemptCount,
    DateTimeOffset UpdatedAtUtc);

public sealed record ManagerScheduleSummary(
    Guid Id,
    string Name,
    string CronExpression,
    bool IsEnabled,
    DateTimeOffset? NextRunUtc,
    string? LastSummary);

public sealed record ManagerWatchSummary(
    Guid Id,
    string Summary,
    bool IsActive);

public sealed record ManagerPendingDecisionSummary(
    string TaskId,
    string Title,
    string SourceAgent,
    DateTimeOffset CreatedAtUtc);

/// <summary>
/// Unified fleet, background-task, schedule, watch, and decision snapshot
/// shared by the Agent Manager chat context, <c>manager.overview</c>, and the
/// Agents UI.
/// </summary>
public sealed record AgentManagerBriefingSnapshot(
    IReadOnlyList<ManagerAgentSummary> Agents,
    IReadOnlyList<ManagerBackgroundTaskSummary> BackgroundTasks,
    IReadOnlyList<ManagerScheduleSummary> Schedules,
    IReadOnlyList<ManagerWatchSummary> Watches,
    IReadOnlyList<ManagerPendingDecisionSummary> PendingDecisions,
    IReadOnlyList<string> ConnectedMailboxes,
    string? SelectedAgentSlug = null,
    string? SelectedAgentName = null,
    IReadOnlyList<string>? SelectedAgentRecentRunLines = null)
{
    public const int MaxContextSnapshotChars = 6000;

    public static string PlainMissionStatus(ContinualObjectiveStatus status) => status switch
    {
        ContinualObjectiveStatus.InProgress
            or ContinualObjectiveStatus.VerificationPending
            or ContinualObjectiveStatus.RetryScheduled => "Running",
        ContinualObjectiveStatus.WaitingForInput
            or ContinualObjectiveStatus.DeliveryBlocked => "Waiting for you",
        ContinualObjectiveStatus.Paused => "Paused",
        ContinualObjectiveStatus.Completed => "Done",
        ContinualObjectiveStatus.Cancelled => "Cancelled",
        ContinualObjectiveStatus.Failed
            or ContinualObjectiveStatus.AttentionRequired
            or ContinualObjectiveStatus.Uncertain => "Needs attention",
        ContinualObjectiveStatus.Idle => "Idle",
        _ => "Running",
    };

    public static bool IsActiveMission(ContinualObjectiveStatus status) => status is
        ContinualObjectiveStatus.InProgress
        or ContinualObjectiveStatus.VerificationPending
        or ContinualObjectiveStatus.RetryScheduled
        or ContinualObjectiveStatus.WaitingForInput
        or ContinualObjectiveStatus.DeliveryBlocked
        or ContinualObjectiveStatus.AttentionRequired
        or ContinualObjectiveStatus.Uncertain;

    public string FormatContextSnapshot()
    {
        var sb = new StringBuilder();
        sb.AppendLine("The user is talking to their Agent Manager in Talavine.");
        sb.AppendLine();

        var orderedAgents = Agents
            .OrderByDescending(a => SeverityRank(a.HealthSeverity))
            .ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (orderedAgents.Count == 0)
        {
            sb.AppendLine("Agents right now: none yet.");
        }
        else
        {
            sb.AppendLine($"Agents ({orderedAgents.Count}):");
            foreach (var agent in orderedAgents)
            {
                sb.Append($"- {agent.DisplayName} (slug {agent.Slug}, {agent.RoleLabel}) — {agent.HealthHeadline}: {agent.HealthExplanation}");
                if (!string.IsNullOrWhiteSpace(agent.CurrentAction))
                {
                    sb.Append($" Current work: {agent.CurrentAction}.");
                }
                if (!string.IsNullOrWhiteSpace(agent.SuggestedFix))
                {
                    sb.Append($" Suggested fix: {agent.SuggestedFix}");
                }
                sb.AppendLine();
            }
        }

        var orderedTasks = BackgroundTasks
            .OrderByDescending(t => t.NeedsUserAttention)
            .ThenByDescending(t => t.IsActive)
            .ThenByDescending(t => t.UpdatedAtUtc)
            .ToList();

        if (orderedTasks.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Background tasks ({orderedTasks.Count}):");
            foreach (var task in orderedTasks.Take(12))
            {
                sb.Append($"- [{task.PlainStatus}] {task.ObjectiveSummary} (id {task.Id:D})");
                if (!string.IsNullOrWhiteSpace(task.CurrentStep))
                {
                    sb.Append($" — step: {task.CurrentStep}");
                }
                else if (!string.IsNullOrWhiteSpace(task.OutcomeSummary))
                {
                    sb.Append($" — {task.OutcomeSummary}");
                }
                sb.AppendLine();
            }
        }

        if (PendingDecisions.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Waiting on the user ({PendingDecisions.Count}):");
            foreach (var decision in PendingDecisions.Take(8))
            {
                sb.AppendLine($"- {decision.Title} (from {decision.SourceAgent}, id {decision.TaskId})");
            }
        }

        if (Schedules.Count > 0)
        {
            sb.AppendLine();
            var activeSchedules = Schedules.Count(s => s.IsEnabled);
            sb.AppendLine($"Recurring schedules ({Schedules.Count} total, {activeSchedules} active):");
            foreach (var schedule in Schedules.OrderByDescending(s => s.IsEnabled).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Take(8))
            {
                var state = schedule.IsEnabled ? "active" : "paused";
                var next = schedule.NextRunUtc.HasValue ? $", next {schedule.NextRunUtc.Value:u}" : "";
                sb.AppendLine($"- {schedule.Name} ({state}, cron `{schedule.CronExpression}`{next})");
            }
        }

        if (Watches.Count > 0)
        {
            sb.AppendLine();
            var activeWatches = Watches.Count(w => w.IsActive);
            sb.AppendLine($"Message watches ({activeWatches} active of {Watches.Count}):");
            foreach (var watch in Watches.OrderByDescending(w => w.IsActive).Take(6))
            {
                sb.AppendLine($"- [{(watch.IsActive ? "Waiting" : "Finished")}] {watch.Summary}");
            }
        }

        if (ConnectedMailboxes.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Connected mailboxes (pass as mailboxAccount when an agent needs to read the user's email; no password needed): "
                          + string.Join(", ", ConnectedMailboxes) + ".");
        }

        if (!string.IsNullOrWhiteSpace(SelectedAgentName))
        {
            sb.AppendLine();
            sb.AppendLine($"Currently focused agent: {SelectedAgentName} (slug {SelectedAgentSlug}).");
            if (SelectedAgentRecentRunLines is { Count: > 0 })
            {
                foreach (var line in SelectedAgentRecentRunLines.Take(5))
                {
                    sb.AppendLine($"- {line}");
                }
            }
        }

        var text = sb.ToString().TrimEnd();
        return text.Length <= MaxContextSnapshotChars
            ? text
            : text[..(MaxContextSnapshotChars - 1)] + "…";
    }

    private static int SeverityRank(string severity) => severity switch
    {
        "Problem" => 3,
        "Attention" => 2,
        "Info" => 1,
        _ => 0,
    };
}
