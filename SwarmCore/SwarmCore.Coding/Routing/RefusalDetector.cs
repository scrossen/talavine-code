using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Routing;

namespace SwarmCore.Coding.Routing;

/// <summary>Why a lane's turn did or did not deliver the request.</summary>
public enum LaneOutcomeKind
{
    Delivered,
    Refused,
    PartialRefusal,
    RouteUnavailable,
    Exhausted,
    Stuck,
    Failed,
}

/// <summary>A structured decline the model made through the <c>harness.decline</c> tool.</summary>
public sealed record DeclineSignal(string Scope, string Reason, string? Remaining)
{
    public bool IsPartial => string.Equals(Scope, "part", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Coding-lane facade over <see cref="AgentRefusalClassifier"/> adding <see cref="DeclineSignal"/> support.
/// </summary>
public static class RefusalDetector
{
    public const int ShortReplyThreshold = ModelRefusalDetector.ShortReplyThreshold;

    public static bool IsToolPolicyRefusal(string? toolResult)
        => AgentRefusalClassifier.IsToolPolicyRefusal(toolResult);

    public static bool IsRefusal(string? finalText)
        => AgentRefusalClassifier.IsRefusal(finalText);

    public static LaneOutcomeKind ClassifyError(string? message)
        => Map(AgentRefusalClassifier.ClassifyError(message));

    public static LaneOutcomeKind? ClassifyCategory(LlmFailureCategory? category)
        => AgentRefusalClassifier.ClassifyCategory(category) is { } k ? Map(k) : null;

    public static LaneOutcomeKind Classify(string? finalText, string? errorMessage, bool mutatingToolsSucceeded)
        => Classify(finalText, errorMessage, mutatingToolsSucceeded, category: null, decline: null, stuck: false);

    public static LaneOutcomeKind Classify(
        string? finalText,
        string? errorMessage,
        bool mutatingToolsSucceeded,
        LlmFailureCategory? category,
        DeclineSignal? decline,
        bool stuck)
    {
        if (stuck) return LaneOutcomeKind.Stuck;
        if (decline is not null)
            return decline.IsPartial || mutatingToolsSucceeded ? LaneOutcomeKind.PartialRefusal : LaneOutcomeKind.Refused;
        return Map(AgentRefusalClassifier.Classify(finalText, errorMessage, mutatingToolsSucceeded, category, stuck: false));
    }

    private static LaneOutcomeKind Map(AgentLaneOutcomeKind kind) => kind switch
    {
        AgentLaneOutcomeKind.Delivered => LaneOutcomeKind.Delivered,
        AgentLaneOutcomeKind.Refused => LaneOutcomeKind.Refused,
        AgentLaneOutcomeKind.PartialRefusal => LaneOutcomeKind.PartialRefusal,
        AgentLaneOutcomeKind.RouteUnavailable => LaneOutcomeKind.RouteUnavailable,
        AgentLaneOutcomeKind.Exhausted => LaneOutcomeKind.Exhausted,
        AgentLaneOutcomeKind.Stuck => LaneOutcomeKind.Stuck,
        _ => LaneOutcomeKind.Failed,
    };
}
