using System.Text;

namespace SwarmCore.Agent.Manager;

public enum TalaProactiveAlertKind
{
    AgentAttention,
    PendingDecision,
    UpcomingCalendarEvent,
    MessageWatchTriggered,
    ScheduledTaskCompleted,
    ScheduledTaskFailed,
}

public sealed record TalaProactiveAlert(
    TalaProactiveAlertKind Kind,
    string Key,
    string Title,
    string Detail,
    string? SuggestedAction = null);

/// <summary>
/// Pure formatting and deduplication rules for Tala's proactive check-ins
/// posted into the ongoing chat when agents, pending approvals, or upcoming
/// calendar events need the user's attention.
/// </summary>
public static class TalaProactiveWatchPolicy
{
    public const int MaxAlertsPerBatch = 5;
    public const int MaxStoredAlertSignatures = 200;
    public static readonly TimeSpan DefaultCalendarLookahead = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan DefaultMinimumSweepInterval = TimeSpan.FromSeconds(60);

    public static string BuildSignature(TalaProactiveAlert alert)
        => $"{alert.Kind}:{alert.Key}";

    public static IReadOnlyList<TalaProactiveAlert> SelectAgentAlerts(AgentManagerBriefingSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var alerts = new List<TalaProactiveAlert>();
        foreach (var agent in snapshot.Agents)
        {
            if (!string.Equals(agent.HealthSeverity, "Problem", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(agent.HealthSeverity, "Attention", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(agent.HealthSeverity, "Error", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var headline = string.IsNullOrWhiteSpace(agent.HealthHeadline)
                ? "Needs attention"
                : agent.HealthHeadline.Trim();
            var detail = string.IsNullOrWhiteSpace(agent.HealthExplanation)
                ? headline
                : $"{headline} — {agent.HealthExplanation.Trim()}";
            alerts.Add(new TalaProactiveAlert(
                TalaProactiveAlertKind.AgentAttention,
                $"{agent.Slug}:{agent.HealthSeverity}:{headline}",
                $"{agent.DisplayName} needs attention",
                detail,
                agent.SuggestedFix));
        }

        return alerts;
    }

    public static IReadOnlyList<TalaProactiveAlert> SelectPendingDecisionAlerts(
        AgentManagerBriefingSnapshot snapshot,
        DateTimeOffset? createdAfterUtc = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var alerts = new List<TalaProactiveAlert>();
        foreach (var decision in snapshot.PendingDecisions)
        {
            if (createdAfterUtc is { } cutoff && decision.CreatedAtUtc < cutoff)
            {
                continue;
            }

            alerts.Add(new TalaProactiveAlert(
                TalaProactiveAlertKind.PendingDecision,
                decision.TaskId,
                $"Decision waiting: {decision.Title}",
                $"From {decision.SourceAgent}.",
                "Reply here to approve, revise, or dismiss."));
        }

        return alerts;
    }

    public static string FormatBatchCheckIn(IReadOnlyList<TalaProactiveAlert> alerts)
    {
        if (alerts.Count == 0)
        {
            return string.Empty;
        }

        if (alerts.Count == 1)
        {
            var single = alerts[0];
            var sb = new StringBuilder();
            sb.Append("**Heads-up:** ").Append(single.Title);
            if (!string.IsNullOrWhiteSpace(single.Detail))
            {
                sb.Append('\n').Append(single.Detail.Trim());
            }
            if (!string.IsNullOrWhiteSpace(single.SuggestedAction))
            {
                sb.Append("\nNext: ").Append(single.SuggestedAction.Trim());
            }
            return sb.ToString();
        }

        var batch = new StringBuilder();
        batch.Append("**Quick check-in — a few things to know:**");
        foreach (var alert in alerts.Take(MaxAlertsPerBatch))
        {
            batch.Append("\n- **").Append(alert.Title).Append("**");
            if (!string.IsNullOrWhiteSpace(alert.Detail))
            {
                batch.Append(": ").Append(alert.Detail.Trim());
            }
            if (!string.IsNullOrWhiteSpace(alert.SuggestedAction))
            {
                batch.Append(" Next: ").Append(alert.SuggestedAction.Trim());
            }
        }
        return batch.ToString();
    }

    public static string FormatMessageWatchCheckIn(
        string? watchDescription,
        string? senderDisplay,
        string? subject,
        string? preview,
        bool isOneShot,
        string? notificationText = null)
    {
        var sender = string.IsNullOrWhiteSpace(senderDisplay) ? "New message" : CollapseWhitespace(senderDisplay);
        var cleanSubject = string.IsNullOrWhiteSpace(subject) ? "(no subject)" : CollapseWhitespace(subject);

        var sb = new StringBuilder();
        sb.Append("**Message arrived:** ").Append(sender).Append(" — ").Append(cleanSubject);

        if (!string.IsNullOrWhiteSpace(notificationText))
        {
            sb.Append('\n').Append(CollapseWhitespace(notificationText));
        }

        if (!string.IsNullOrWhiteSpace(preview))
        {
            var compactPreview = Truncate(CollapseWhitespace(preview), 180);
            sb.Append('\n').Append(compactPreview);
        }

        var label = string.IsNullOrWhiteSpace(watchDescription)
            ? string.Empty
            : $" ({CollapseWhitespace(watchDescription)})";
        sb.Append('\n').Append(isOneShot
            ? $"Watch matched{label} and is now complete. Reply here if you want me to draft a reply or keep watching."
            : $"Watch matched{label} — I'll keep watching for future messages. Reply here if you want me to act on it or stop watching.");

        return sb.ToString();
    }

    public static string FormatScheduledTaskCheckIn(
        string? taskName,
        bool success,
        string? output,
        string? error)
    {
        var name = string.IsNullOrWhiteSpace(taskName) ? "Scheduled check" : CollapseWhitespace(taskName);
        var sb = new StringBuilder();

        if (success)
        {
            sb.Append("**Scheduled check finished:** ").Append(name);
            var trimmed = output?.Trim();
            var summary = string.IsNullOrWhiteSpace(trimmed)
                || string.Equals(trimmed, "Task completed with no output", StringComparison.OrdinalIgnoreCase)
                ? "Completed with nothing new to report."
                : Truncate(trimmed, 360);
            sb.Append('\n').Append(summary);
        }
        else
        {
            sb.Append("**Scheduled check failed:** ").Append(name);
            var trimmed = error?.Trim();
            var reason = string.IsNullOrWhiteSpace(trimmed)
                ? "It didn't finish cleanly."
                : Truncate(CollapseWhitespace(trimmed), 240);
            sb.Append('\n').Append(reason);
            sb.Append("\nNext: Reply here if you want me to inspect or retry it.");
        }

        return sb.ToString();
    }

    private static string CollapseWhitespace(string value)
        => string.Join(' ', value.Trim().Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));

    private static string Truncate(string value, int maxChars)
        => value.Length <= maxChars ? value : value[..(maxChars - 1)] + "…";
}
