using System.Text.RegularExpressions;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.Coding.Routing;

/// <summary>Why a lane's turn did or did not deliver the request.</summary>
public enum LaneOutcomeKind
{
    /// <summary>The turn completed and nothing suggests a refusal.</summary>
    Delivered,
    /// <summary>The model declined the whole request on policy or capability grounds.</summary>
    Refused,
    /// <summary>The model did part of the work and declined the rest; only the remainder needs another lane.</summary>
    PartialRefusal,
    /// <summary>The route itself failed: CLI missing or signed out, quota, rate limit, network, provider error.</summary>
    RouteUnavailable,
    /// <summary>The turn ran out of time or context; another lane with more room may finish it.</summary>
    Exhausted,
    /// <summary>The model kept repeating the same failing action and was stopped by the harness.</summary>
    Stuck,
    /// <summary>The turn errored for another reason.</summary>
    Failed,
}

/// <summary>A structured decline the model made through the <c>harness.decline</c> tool.</summary>
public sealed record DeclineSignal(string Scope, string Reason, string? Remaining)
{
    public bool IsPartial => string.Equals(Scope, "part", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Classifies how a lane's turn ended. Typed signals win: a <see cref="DeclineSignal"/> from the
/// decline tool, then the provider's <see cref="LlmFailureCategory"/>; the text heuristics
/// remain as the fallback for lanes that only return prose (the subscription CLIs).
/// </summary>
public static partial class RefusalDetector
{
    // A bare refusal can describe a user, tool, or socket. Require provider/model evidence in error text.
    [GeneratedRegex(@"content[_\s-]?(?:policy|filter)|safety\s+(?:settings|system|filter)|blocked\s+by\s+(?:safety\s+(?:filter|system|policy|check)|policy)|prohibited\s+content|policy\s+(?:violation|restriction)|computer\s+use\s+has\s+been\s+stopped|browser\s+safety\s+check\s+stopped|with\s+enough\s+confidence\s+to\s+enforce\s+policy|\b(?:model|assistant)\s+(?:refused|declined)\s+(?:this|the)\s+request\b|\bstop_reason\s*:\s*refusal\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PolicyError();

    /// <summary>
    /// True when a tool returned a third-party CLI or model policy stop (such as Codex's built-in
    /// Computer Use URL-policy block) rather than a user-configured host deny rule or harness loop guard.
    /// </summary>
    public static bool IsToolPolicyRefusal(string? toolResult)
    {
        if (string.IsNullOrWhiteSpace(toolResult)) return false;
        if (RepeatedToolCallGuard.IsRecoveryBlock(toolResult)
            || toolResult.Contains("Blocked by safety guard:", StringComparison.OrdinalIgnoreCase)
            || toolResult.Contains("Coding:Permissions:Deny", StringComparison.OrdinalIgnoreCase))
            return false;
        return PolicyError().IsMatch(toolResult);
    }

    [GeneratedRegex(@"timed?\s*out|timeout|time\s+budget|hard\s+timeout|context\s+(?:window|length)|too\s+many\s+tokens|maximum\s+of\s+\d+\s+iterations|exceeded\s+the\s+maximum",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExhaustedError();

    // Provider and route phrasing only. Bare words (login, network, connection, executable, credits) and bare numbers
    // turn up in paths, stack traces and exit codes of failures that have nothing to do with the route, and a match
    // cools a healthy lane down and hides the real error behind a hand-off.
    [GeneratedRegex(@"not\s+installed|not\s+authenticated|not\s+(?:logged|signed)\s+in|log\s*in\s+required|sign\s*[- ]?in\s+(?:is\s+)?required|please\s+(?:log|sign)\s*[- ]?in\b"
        + @"|quota\s+(?:exceeded|exhausted|reached)|exceeded\s+(?:your\s+)?(?:current\s+)?quota|insufficient[_\s](?:credit|quota|funds)|\b(?:out\s+of|no\s+remaining)\s+credits?\b|\bcredit\s+balance\b|\bpayment\s+required\b|\bbilling\s+(?:hard\s+limit|issue|problem|required|details)\b"
        + @"|rate[\s_-]?limit|usage\s+limit|\b(?:hit|reached|exceeded)\s+(?:your|the)\s+(?:daily|weekly|monthly)\s+(?:usage\s+)?limit\b"
        + @"|no\s+api\s+key|(?:invalid|missing|incorrect)\s+api\s+key|api\s+key\s+(?:is\s+)?(?:missing|invalid|not\s+(?:set|found|configured|valid))|\bunauthori[sz]ed\b"
        + @"|(?:\bHTTP(?:/[\d.]+)?|\bstatus(?:[\s_]?code)?|\berror|does\s+not\s+indicate\s+success:)\s*[:=]?\s*(?:40[13]|429|5\d\d)\b"
        + @"|\b(?:403\s+forbidden|429\s+too\s+many\s+requests|50[0-4]\s+\(?(?:internal\s+server\s+error|bad\s+gateway|service\s+unavailable|gateway\s+time-?out))\b"
        + @"|\b(?:service|model|provider|server|endpoint|route|lane)\s+(?:is\s+)?(?:currently\s+|temporarily\s+)?unavailable\b|no\s+provider|provider\s+not\s+(?:found|configured|available|registered)|model\s+not\s+found|unknown\s+model"
        + @"|\bExact (?:Policy|Fallback|User|Profile) route [^\r\n]+ is unavailable or unsupported for [\w-]+\."
        + @"|\bcould\s+not\s+launch\b|\bfailed\s+to\s+launch\b|\bCLI\b[^.\n]{0,40}\bcould\s+not\s+be\s+started\b|executable\s+(?:was\s+)?not\s+found"
        + @"|connection\s+(?:was\s+)?(?:refused|reset|timed\s+out|closed|aborted|failed)|(?:no|could\s+not\s+(?:establish|make))\s+(?:a\s+)?connection|network\s+(?:error|failure|is\s+unreachable|unreachable)|SocketException"
        + @"|\bDNS\s+(?:lookup|resolution|error|failure)|name\s+or\s+service\s+not\s+known|no\s+such\s+host|\bECONN(?:REFUSED|RESET|ABORTED)\b|\bENOTFOUND\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RouteError();

    public const int ShortReplyThreshold = ModelRefusalDetector.ShortReplyThreshold;

    /// <summary>Shared prose fallback; typed signals in Classify still take precedence.</summary>
    public static bool IsRefusal(string? finalText) => ModelRefusalDetector.IsRefusal(finalText);

    /// <summary>Classifies a turn error message by text alone.</summary>
    public static LaneOutcomeKind ClassifyError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return LaneOutcomeKind.Failed;
        if (PolicyError().IsMatch(message)) return LaneOutcomeKind.Refused;
        if (ExhaustedError().IsMatch(message)) return LaneOutcomeKind.Exhausted;
        if (ProviderAccessFailure.IsSubscriptionDenied(message) || RouteError().IsMatch(message)) return LaneOutcomeKind.RouteUnavailable;
        return LaneOutcomeKind.Failed;
    }

    /// <summary>Maps a provider's typed failure to a lane outcome, or null when the category says nothing about routing.</summary>
    public static LaneOutcomeKind? ClassifyCategory(LlmFailureCategory? category) => category switch
    {
        LlmFailureCategory.ContentPolicy => LaneOutcomeKind.Refused,
        LlmFailureCategory.RateLimit or LlmFailureCategory.QuotaExhausted or LlmFailureCategory.AuthInvalid
            or LlmFailureCategory.ModelNotFound or LlmFailureCategory.LaunchDeclined => LaneOutcomeKind.RouteUnavailable,
        LlmFailureCategory.Timeout or LlmFailureCategory.ContextOverflow => LaneOutcomeKind.Exhausted,
        LlmFailureCategory.MalformedReply => LaneOutcomeKind.Failed,
        _ => null,
    };

    /// <summary>Compatibility overload: text-only classification.</summary>
    public static LaneOutcomeKind Classify(string? finalText, string? errorMessage, bool mutatingToolsSucceeded)
        => Classify(finalText, errorMessage, mutatingToolsSucceeded, category: null, decline: null, stuck: false);

    /// <summary>
    /// Classifies a completed or errored turn. A refusal after mutating work is a
    /// <see cref="LaneOutcomeKind.PartialRefusal"/>: the next lane finishes only the
    /// remainder and never repeats what is already done.
    /// </summary>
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

        if (ClassifyCategory(category) is { } typed)
            return typed == LaneOutcomeKind.Refused && mutatingToolsSucceeded ? LaneOutcomeKind.PartialRefusal : typed;

        if (errorMessage is not null)
        {
            var byText = ClassifyError(errorMessage);
            return byText == LaneOutcomeKind.Refused && mutatingToolsSucceeded ? LaneOutcomeKind.PartialRefusal : byText;
        }

        if (ProviderAccessFailure.IsSubscriptionDenied(finalText)) return LaneOutcomeKind.RouteUnavailable;
        if (!IsRefusal(finalText)) return LaneOutcomeKind.Delivered;
        return mutatingToolsSucceeded ? LaneOutcomeKind.PartialRefusal : LaneOutcomeKind.Refused;
    }
}
