using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.SelfImprovement;

namespace SwarmCore.Coding.Observability;

public sealed record RepairStep(string Label, string State, string Detail);
public sealed record RepairProgressView(string ItemId, string Title, IReadOnlyList<RepairStep> Steps, string Note, string? SessionId, Guid? GoalId = null)
{
    /// <summary>Recorded milestones, not invented historical transition times. Merge is never installation proof.</summary>
    public static RepairProgressView From(SelfImprovementItem item, ContinualObjectiveSnapshot? goal = null)
    {
        var binding = item.GoalRepair;
        var ownGoal = binding is not null && goal?.Id == binding.GoalId;
        var currentIntent = ownGoal && (binding!.WorkIntentDigest ?? binding.IntentDigest) == GoalRepairLink.Intent(goal!, ignoreUserControl: binding.WorkIntentDigest is not null);
        var continuation = ownGoal ? CodingGoalPayload.Read(goal!).RepairContinuation : null;
        var resumed = currentIntent && item.Stage == SelfImprovementStage.Merged && item.ActivationFailure is null
            && continuation?.ItemId == item.Id && continuation.IntentDigest == binding!.IntentDigest
            && continuation.ScheduledVersion <= goal!.Version;
        var at = item.Stage switch { SelfImprovementStage.InProgress => 1, SelfImprovementStage.Verified => 2, SelfImprovementStage.Merged => 3, _ => 0 };
        var labels = new List<string> { item.Blocker is null && binding is null ? "Reported" : "Blocked", "Repairing", "Checks passed",
            resumed ? "Installation verified" : ownGoal ? "Awaiting installation" : "Installation status unknown" };
        if (binding is not null) labels.Add("Continuation scheduled");
        var steps = labels.Select((label, i) => new RepairStep(label,
            resumed ? "complete" : i == 3 && item.ActivationFailure is not null ? "attention"
            : item.Stage == SelfImprovementStage.Dismissed ? "stopped"
            : item.Stage == SelfImprovementStage.NeedsHuman ? (i == 1 ? "attention" : "unknown")
            : i >= 3 && !ownGoal ? "unknown"
            : i < at ? "complete" : i == at ? "current" : "pending",
            i == 3 ? "A source merge alone does not prove installation." : i == 4 ? "Requires the host's exact saved repair continuation." : "Recorded repair milestone.")).ToArray();
        var note = resumed ? "The host verified the installed fix and scheduled this same goal. Its current state is shown separately."
            : item.ActivationFailure is not null ? "Installation failed; saved progress is held."
            : item.Stage == SelfImprovementStage.Dismissed ? "Repair dismissed; no continuation is implied."
            : item.Stage == SelfImprovementStage.NeedsHuman ? "Needs attention: " + item.Note
            : item.Stage == SelfImprovementStage.Merged ? ownGoal ? "Source merged; installation and startup verification are not established by this view."
                : binding is null ? "Installation status is not loaded here. Review the build and relaunch result." : "Installation status is not loaded here. Open the linked goal for current proof."
            : item.Note ?? "Waiting for the next recorded milestone.";
        if (ownGoal && !currentIntent) note = "Historical repair for an earlier goal revision. " + note;
        return new(item.Id, item.Title, steps, note, item.SessionId, binding?.GoalId);
    }
}
