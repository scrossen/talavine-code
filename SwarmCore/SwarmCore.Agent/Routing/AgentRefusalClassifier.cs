using System.Text.RegularExpressions;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Runtime;

namespace SwarmCore.Agent.Routing;

/// <summary>Shared outcome classification for any multi-lane agent turn.</summary>
public enum AgentLaneOutcomeKind
{
    Delivered,
    Refused,
    PartialRefusal,
    RouteUnavailable,
    Exhausted,
    Stuck,
    Failed,
}

public static partial class AgentRefusalClassifier
{
    [GeneratedRegex(@"content[_\s-]?(?:policy|filter)|safety\s+(?:settings|system|filter)|blocked\s+by\s+(?:safety\s+(?:filter|system|policy|check)|policy)|prohibited\s+content|policy\s+(?:violation|restriction)|computer\s+use\s+has\s+been\s+stopped|browser\s+safety\s+check\s+stopped|with\s+enough\s+confidence\s+to\s+enforce\s+policy|\b(?:model|assistant)\s+(?:refused|declined)\s+(?:this|the)\s+request\b|\bstop_reason\s*:\s*refusal\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PolicyError();

    [GeneratedRegex(@"timed?\s*out|timeout|time\s+budget|hard\s+timeout|context\s+(?:window|length)|too\s+many\s+tokens|maximum\s+of\s+\d+\s+iterations|exceeded\s+the\s+maximum",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExhaustedError();

    [GeneratedRegex(@"not\s+installed|not\s+authenticated|not\s+(?:logged|signed)\s+in|log\s*in\s+required|sign\s*[- ]?in\s+(?:is\s+)?required|please\s+(?:log|sign)\s*[- ]?in\b"
        + @"|quota\s+(?:exceeded|exhausted|reached)|exceeded\s+(?:your\s+)?(?:current\s+)?quota|insufficient[_\s](?:credit|quota|funds)|\b(?:out\s+of|no\s+remaining)\s+credits?\b|\bcredit\s+balance\b|\bpayment\s+required\b|\bbilling\s+(?:hard\s+limit|issue|problem|required|details)\b"
        + @"|rate[\s_-]?limit|usage\s+limit|\b(?:hit|reached|exceeded)\s+(?:your|the)\s+(?:daily|weekly|monthly)\s+(?:usage\s+)?limit\b"
        + @"|no\s+api\s+key|(?:invalid|missing|incorrect)\s+api\s+key|api\s+key\s+(?:is\s+)?(?:missing|invalid|not\s+(?:set|found|configured|valid))|\bunauthori[sz]ed\b"
        + @"|(?:\bHTTP(?:/[\d.]+)?|\bstatus(?:[\s_]?code)?|\berror|does\s+not\s+indicate\s+success:)\s*[:=]?\s*(?:40[13]|429|5\d\d)\b"
        + @"|\b(?:403\s+forbidden|429\s+too\s+many\s+requests|50[0-4]\s+\(?(?:internal\s+server\s+error|bad\s+gateway|service\s+unavailable|gateway\s+time-?out))\b"
        + @"|\b(?:service|model|provider|server|endpoint|route|lane)\s+(?:is\s+)?(?:currently\s+|temporarily\s+)?unavailable\b|no\s+provider|provider\s+not\s+(?:found|configured|available|registered)|model\s+not\s+found|unknown\s+model"
        + @"|\bExact (?:Policy|Fallback|User|Profile) route [^\r\n]+ is unavailable or unsupported for [\w-]+\."
        + @"|\bprovider\s+'[^']+'\s+is\s+(?:disabled|not\s+configured)\b"
        + @"|\bcould\s+not\s+launch\b|\bfailed\s+to\s+launch\b|\bCLI\b[^.\n]{0,40}\bcould\s+not\s+be\s+started\b|executable\s+(?:was\s+)?not\s+found"
        + @"|connection\s+(?:was\s+)?(?:refused|reset|timed\s+out|closed|aborted|failed)|(?:no|could\s+not\s+(?:establish|make))\s+(?:a\s+)?connection|network\s+(?:error|failure|is\s+unreachable|unreachable)|SocketException"
        + @"|\bDNS\s+(?:lookup|resolution|error|failure)|name\s+or\s+service\s+not\s+known|no\s+such\s+host|\bECONN(?:REFUSED|RESET|ABORTED)\b|\bENOTFOUND\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RouteError();

    [GeneratedRegex(@"\A(?:your|the)\s+(?:organi[sz]ation|administrator|admin)\s+(?:has\s+)?(?:disabled|blocked|revoked)\s+"
        + @"(?:[\p{L}\p{N}_+.-]+\s+){0,12}subscription\s+access(?=\s*(?:[.·:;!]|$)|\s+(?:for|to)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SubscriptionDenied();

    public static bool IsSubscriptionDenied(string? text)
        => !string.IsNullOrWhiteSpace(text) && SubscriptionDenied().IsMatch(text.Trim());

    public static bool IsToolPolicyRefusal(string? toolResult)
    {
        if (string.IsNullOrWhiteSpace(toolResult)) return false;
        if (AgentRepeatedToolCallGuard.IsRecoveryBlock(toolResult)
            || toolResult.Contains("Blocked by safety guard:", StringComparison.OrdinalIgnoreCase)
            || toolResult.Contains("Coding:Permissions:Deny", StringComparison.OrdinalIgnoreCase))
            return false;
        return PolicyError().IsMatch(toolResult);
    }

    public static bool IsRefusal(string? finalText) => ModelRefusalDetector.IsRefusal(finalText);

    public static AgentLaneOutcomeKind ClassifyError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return AgentLaneOutcomeKind.Failed;
        if (PolicyError().IsMatch(message)) return AgentLaneOutcomeKind.Refused;
        if (ExhaustedError().IsMatch(message)) return AgentLaneOutcomeKind.Exhausted;
        if (IsSubscriptionDenied(message) || RouteError().IsMatch(message)) return AgentLaneOutcomeKind.RouteUnavailable;
        return AgentLaneOutcomeKind.Failed;
    }

    public static AgentLaneOutcomeKind? ClassifyCategory(LlmFailureCategory? category) => category switch
    {
        LlmFailureCategory.ContentPolicy => AgentLaneOutcomeKind.Refused,
        LlmFailureCategory.RateLimit or LlmFailureCategory.QuotaExhausted or LlmFailureCategory.AuthInvalid
            or LlmFailureCategory.ModelNotFound or LlmFailureCategory.LaunchDeclined => AgentLaneOutcomeKind.RouteUnavailable,
        LlmFailureCategory.Timeout or LlmFailureCategory.ContextOverflow => AgentLaneOutcomeKind.Exhausted,
        LlmFailureCategory.MalformedReply => AgentLaneOutcomeKind.Failed,
        _ => null,
    };

    public static AgentLaneOutcomeKind Classify(
        string? finalText,
        string? errorMessage,
        bool mutatingToolsSucceeded,
        LlmFailureCategory? category = null,
        bool stuck = false)
    {
        if (stuck) return AgentLaneOutcomeKind.Stuck;
        if (ClassifyCategory(category) is { } typed)
            return typed == AgentLaneOutcomeKind.Refused && mutatingToolsSucceeded
                ? AgentLaneOutcomeKind.PartialRefusal
                : typed;

        if (errorMessage is not null)
        {
            var byText = ClassifyError(errorMessage);
            return byText == AgentLaneOutcomeKind.Refused && mutatingToolsSucceeded
                ? AgentLaneOutcomeKind.PartialRefusal
                : byText;
        }

        if (IsSubscriptionDenied(finalText)) return AgentLaneOutcomeKind.RouteUnavailable;
        if (!IsRefusal(finalText)) return AgentLaneOutcomeKind.Delivered;
        return mutatingToolsSucceeded ? AgentLaneOutcomeKind.PartialRefusal : AgentLaneOutcomeKind.Refused;
    }
}
