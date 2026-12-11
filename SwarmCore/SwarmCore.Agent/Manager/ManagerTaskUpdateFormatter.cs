using SwarmCore.Agent.Continual;

namespace SwarmCore.Agent.Manager;

/// <summary>
/// Formats concise, plain-English Agent Manager chat check-ins when a
/// background task completes, needs user input, or needs attention.
/// </summary>
public static class ManagerTaskUpdateFormatter
{
    public const int MaxObjectiveChars = 160;
    public const int MaxDetailChars = 600;

    public static string BuildBriefingSignature(ContinualObjectiveSnapshot mission)
    {
        ArgumentNullException.ThrowIfNull(mission);
        return $"{mission.Id:N}:{mission.Status}:{mission.Version}";
    }

    public static string FormatMissionCheckIn(
        ContinualObjectiveSnapshot mission,
        Func<string?, string?>? sanitize = null)
    {
        ArgumentNullException.ThrowIfNull(mission);
        var clean = sanitize ?? (static s => s);
        var objective = Truncate(clean(mission.ObjectiveSummary)?.Trim(), MaxObjectiveChars);
        if (string.IsNullOrWhiteSpace(objective))
        {
            objective = "Background task";
        }

        switch (mission.Status)
        {
            case ContinualObjectiveStatus.Completed:
            {
                var result = Truncate(clean(mission.LastOutput)?.Trim(), MaxDetailChars);
                return string.IsNullOrWhiteSpace(result)
                    ? $"**Background task finished:** {objective}\n\nCompleted cleanly. No action needed."
                    : $"**Background task finished:** {objective}\n\n{result}\n\nNo action needed.";
            }
            case ContinualObjectiveStatus.WaitingForInput:
            case ContinualObjectiveStatus.DeliveryBlocked:
            {
                var detail = mission.TargetClarification?.Question
                    ?? mission.ExternalDependency?.RequiredChange
                    ?? mission.LastFailure;
                var sanitizedDetail = Truncate(clean(detail)?.Trim(), MaxDetailChars);
                var ask = string.IsNullOrWhiteSpace(sanitizedDetail)
                    ? "It paused because it needs your input to continue."
                    : sanitizedDetail;
                return $"**Background task needs your input:** {objective}\n\n{ask}\n\nReply here with your decision or open the task above to unblock it.";
            }
            default:
            {
                var reason = Truncate(clean(mission.LastFailure ?? mission.LastOutput)?.Trim(), MaxDetailChars);
                var detailLine = string.IsNullOrWhiteSpace(reason)
                    ? "It could not finish on its own."
                    : reason;
                return $"**Background task needs attention:** {objective}\n\n{detailLine}\n\nReply here to redirect it, retry, or cancel it.";
            }
        }
    }

    private static string? Truncate(string? value, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        var normalized = value.Replace("\r\n", "\n").Trim();
        return normalized.Length <= maxChars
            ? normalized
            : normalized[..(maxChars - 1)].TrimEnd() + "…";
    }
}
