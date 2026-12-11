namespace SwarmCore.Diagnostics.Support;

public enum TicketEscalationAction
{
    ContinueAutonomous,
    EscalateToHuman,
    NoReplyNeeded
}

public enum TicketEscalationSeverity
{
    Normal,
    High,
    Critical
}

public sealed record TicketSentimentAssessment(
    bool IsFrustrated,
    double FrustrationScore,
    bool IsUnresolved,
    bool WantsHuman,
    bool IsResolvedConfirmation,
    string? Reason = null);

public sealed record TicketEscalationContext(
    int PriorAutonomousReplies,
    string LatestCustomerMessage,
    IReadOnlyList<string> CustomerMessagesSinceLastBotReply,
    TicketSentimentAssessment? ModelAssessment = null,
    int MaxAutonomousReplies = 2);

public sealed record TicketEscalationDecision(
    TicketEscalationAction Action,
    TicketEscalationSeverity Severity,
    string Reason,
    IReadOnlyList<string> MatchedSignals);

/// <summary>
/// Deterministic escalation and resolution policy for autonomous email/ticket support.
/// Decides whether to keep replying, stay silent after clear resolution, or escalate to a human.
/// </summary>
public static class TicketEscalationPolicy
{
    private static readonly string[] HumanRequestPhrases =
    [
        "talk to a human",
        "speak to a human",
        "speak with a human",
        "talk to someone",
        "speak to someone",
        "real person",
        "live agent",
        "human agent",
        "human support",
        "actual person",
        "escalate",
        "supervisor",
        "manager",
        "stop replying",
        "stop emailing",
        "cancel my account",
        "refund"
    ];

    private static readonly string[] ResolutionPhrases =
    [
        "that worked",
        "that fixed it",
        "fixed it",
        "it works now",
        "working now",
        "problem solved",
        "issue is resolved",
        "issue resolved",
        "all set",
        "got it working",
        "solved my problem",
        "thank you",
        "thanks"
    ];

    private static readonly string[] StrongAngerPhrases =
    [
        "waste of time",
        "ridiculous",
        "unacceptable",
        "furious",
        "useless",
        "terrible",
        "horrible",
        "worst support",
        "sick of",
        "fed up",
        "asked twice",
        "completely broken"
    ];

    private static readonly string[] FrustrationOrUnresolvedPhrases =
    [
        "still not working",
        "didn't work",
        "didnt work",
        "doesn't work",
        "doesnt work",
        "not working",
        "still broken",
        "broken again",
        "frustrated",
        "already tried",
        "not helpful",
        "doesn't help",
        "doesnt help",
        "didn't help",
        "didnt help",
        "same error",
        "still getting",
        "still failing",
        "nothing changed",
        "no luck",
        "tried that already"
    ];

    public static TicketEscalationDecision Evaluate(TicketEscalationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var message = (context.LatestCustomerMessage ?? string.Empty).Trim();
        var combinedSinceBot = context.CustomerMessagesSinceLastBotReply.Count > 0
            ? string.Join("\n", context.CustomerMessagesSinceLastBotReply)
            : message;

        var humanMatches = FindMatches(combinedSinceBot, HumanRequestPhrases);
        var angerMatches = FindMatches(combinedSinceBot, StrongAngerPhrases);
        var frustrationMatches = FindMatches(combinedSinceBot, FrustrationOrUnresolvedPhrases);
        var model = context.ModelAssessment;

        if (humanMatches.Count > 0 || model?.WantsHuman == true)
        {
            var signals = humanMatches.Concat(angerMatches).Concat(frustrationMatches).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var severity = angerMatches.Count > 0 || model?.FrustrationScore >= 0.80
                ? TicketEscalationSeverity.Critical
                : TicketEscalationSeverity.High;
            return new TicketEscalationDecision(
                TicketEscalationAction.EscalateToHuman,
                severity,
                "Customer requested human assistance or escalated action.",
                signals);
        }

        // Check for clear resolution/courtesy confirmation only after at least one autonomous reply,
        // and never suppress when unresolved or frustrated signals are present.
        if (context.PriorAutonomousReplies > 0
            && angerMatches.Count == 0
            && frustrationMatches.Count == 0
            && model?.IsFrustrated != true
            && model?.IsUnresolved != true)
        {
            var resolutionMatches = FindMatches(message, ResolutionPhrases);
            var isShortCourtesy = message.Length > 0 && message.Length < 160 && !message.Contains('?') && resolutionMatches.Count > 0;
            if (isShortCourtesy || model?.IsResolvedConfirmation == true)
            {
                return new TicketEscalationDecision(
                    TicketEscalationAction.NoReplyNeeded,
                    TicketEscalationSeverity.Normal,
                    "Customer confirmed the issue is resolved or sent a closing thank-you.",
                    resolutionMatches);
            }
        }

        if (angerMatches.Count > 0)
        {
            var signals = angerMatches.Concat(frustrationMatches).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return new TicketEscalationDecision(
                TicketEscalationAction.EscalateToHuman,
                TicketEscalationSeverity.Critical,
                "Customer expressed strong frustration or dissatisfaction.",
                signals);
        }

        if (frustrationMatches.Count > 0 && (context.PriorAutonomousReplies >= 1 || model?.IsFrustrated == true))
        {
            var severity = (context.PriorAutonomousReplies >= context.MaxAutonomousReplies || model?.FrustrationScore >= 0.85)
                ? TicketEscalationSeverity.Critical
                : TicketEscalationSeverity.High;
            return new TicketEscalationDecision(
                TicketEscalationAction.EscalateToHuman,
                severity,
                "Customer reported the issue remains unresolved or expressed frustration after autonomous assistance.",
                frustrationMatches);
        }

        if (model is not null && (model.FrustrationScore >= 0.70
            || (context.PriorAutonomousReplies >= 1 && model.IsFrustrated && model.FrustrationScore >= 0.55)
            || (context.PriorAutonomousReplies >= 1 && model.IsUnresolved && model.FrustrationScore >= 0.55)))
        {
            var severity = model.FrustrationScore >= 0.85 ? TicketEscalationSeverity.Critical : TicketEscalationSeverity.High;
            return new TicketEscalationDecision(
                TicketEscalationAction.EscalateToHuman,
                severity,
                string.IsNullOrWhiteSpace(model.Reason)
                    ? "Customer sentiment indicates frustration or an unresolved issue requiring human attention."
                    : model.Reason!,
                ["model:frustration"]);
        }

        if (context.PriorAutonomousReplies >= context.MaxAutonomousReplies)
        {
            return new TicketEscalationDecision(
                TicketEscalationAction.EscalateToHuman,
                TicketEscalationSeverity.High,
                $"Autonomous support reached maximum reply limit ({context.MaxAutonomousReplies}) without resolving the customer's issue.",
                ["policy:max-autonomous-replies"]);
        }

        return new TicketEscalationDecision(
            TicketEscalationAction.ContinueAutonomous,
            TicketEscalationSeverity.Normal,
            "Eligible for autonomous support response.",
            []);
    }

    private static IReadOnlyList<string> FindMatches(string text, string[] phrases)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var matches = new List<string>();
        foreach (var phrase in phrases)
        {
            if (text.Contains(phrase, StringComparison.OrdinalIgnoreCase))
                matches.Add(phrase);
        }
        return matches;
    }
}
