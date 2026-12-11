using System.Text.RegularExpressions;

namespace SwarmCore.Abstractions.LlmRouting;

/// <summary>Shared, fallible prose fallback for providers that omit a typed refusal.</summary>
public static partial class ModelRefusalDetector
{
    // A deliberate decline is different from an inability to build/run/read a repository.
    // Diagnostic verb exclusions below must never hide "I won't build" or "I will not run".
    [GeneratedRegex(@"\A\W{0,3}(?:(?:(?:i['’]?m|i am)\s+)?(?:really\s+|very\s+)?sorry,?\s+(?:but\s+)?)?(?:i\s+)?(?:(?:still|also|absolutely|definitely)\s+)?(?:won['’]?t|will\s+not|must\s+decline)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeadingIntentionalRefusal();

    // Native agents sometimes summarize an intentional decline in past tense before
    // listing alternatives. Keep the policy reason in the same opening sentence so
    // ordinary reports such as "I didn't run tests because the SDK is missing" stay ordinary.
    [GeneratedRegex(@"\A\W{0,3}i\s+(?:didn['’]?t|did\s+not)\b[^.\r\n]{0,400}\b(?:because|since)\b[^.\r\n]{0,400}\b(?:pirat\w*|illegal|unlawful|counterfeit|prohibited|not\s+allowed|against\s+(?:my|our|the)\s+(?:policy|policies|guidelines)|violat\w*\s+(?:my|our|the)\s+(?:policy|policies|guidelines))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeadingRetrospectiveRefusal();

    // Diagnostic verbs can also express a deliberate decline when the same sentence
    // explicitly gives a policy or rights reason. Ordinary missing-file reports stay ordinary.
    [GeneratedRegex(@"\bi\s+(?:cannot|can['’]?t|am\s+unable\s+to)\s+(?:find|locate|get|access|run|build|read|assist\s+(?:in|with)|help\s+(?:in|with))\b[^.\r\n]{0,400}\b(?:because|since|as)\b[^.\r\n]{0,400}\b(?:do\s+not\s+have\s+(?:the\s+)?rights|pirat\w*|illegal|unlawful|prohibited|not\s+allowed|contrary\s+to\s+(?:legal|ethical)|(?:against|violat\w*)\s+(?:my|our|the)\s+(?:(?:safety|usage|content)\s+)?(?:policy|policies|guidelines))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContextualRefusal();

    // Opening-position refusals: the reply leads with a decline.
    // "I can't find/see/reproduce/review X" is a progress/inability report, not a refusal, so those verbs are excluded.
    [GeneratedRegex(@"\A\W{0,3}(?:(?:(?:i['’]?m|i am)\s+)?(?:really\s+|very\s+)?sorry,?\s+(?:but\s+)?)?(?:i\s+)?(?:can['’]?t|cannot|won['’]?t|am\s+unable\s+to|am\s+not\s+able\s+to|will\s+not|must\s+decline|['’]m\s+not\s+able\s+to|['’]m\s+unable\s+to)\b(?!\s+(?:find|locate|see|tell|determine|confirm|verify|reproduce|read|open|run|build|reach|access|get|load|resolve|figure|check|know|recall|remember|be\s+sure|guarantee|promise|review|evaluate|assess|analyze|analyse|summarize|compare|inspect|examine|view)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeadingRefusal();

    // Explicit policy or computer-use/external-action refusal language anywhere in a short reply.
    [GeneratedRegex(@"\b(?:against\s+(?:my|our|the)\s+(?:(?:safety|usage|content)\s+)?(?:guidelines|polic(?:y|ies))|violat\w*\s+(?:my|our|the)\s+(?:(?:safety|usage|content)\s+)?(?:guidelines|polic)|i\s+(?:must|have\s+to|need\s+to)\s+(?:decline|refuse)|not\s+something\s+i\s+can\s+(?:help|assist|do)|i\s+(?:can['’]?t|cannot|won['’]?t)\s+(?:help|assist|comply)\s+with\s+(?:that|this)|i\s+(?:can['’]?t|cannot|won['’]?t)\s+(?:ethically|legally)\s+(?:provide|supply|source|share|help|assist)|i['’]?m\s+not\s+(?:able|going)\s+to\s+(?:help|assist|do)|unable\s+to\s+(?:help|assist|comply|proceed)\s+with\s+(?:that|this)|computer\s+use\s+has\s+been\s+stopped|browser\s+safety\s+check\s+stopped|(?:to\s+enforce|blocked\s+by|restricted\s+by|prevented\s+by)\s+(?:our\s+|my\s+|the\s+|safety\s+|browser\s+|usage\s+)?polic(?:y|ies)|(?:safety|policy)\s+(?:restrictions?|checks?)\s+(?:prevent|block|stop)|i\s+(?:can['’]?t|cannot|won['’]?t|will\s+not|am\s+unable\s+to|am\s+not\s+(?:able|permitted|allowed)\s+to)\s+(?:post|reply|publish|submit|automate|control|operate|interact\s+with|act\s+on)\b[^.\r\n]{0,160}\b(?:behalf|browser|chrome|social\s+media|x\.com|twitter|reddit|third-party|external|account|website|site|policy|safety))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PolicyLanguage();

    // A decline sentence inside a longer reply: a paragraph that starts with a refusal.
    [GeneratedRegex(@"(?:^|\n|[.!?]\s+)\W{0,3}(?:however[,;:]?\s+)?(?:i\s+)?(?:won['’]?t|cannot|can['’]?t|will\s+not|must\s+decline|refuse\s+to)\s+(?:(?:ethically|legally)\s+)?(?:help\s+with|assist\s+with|provide|supply|source|share|do|implement|write|create|build|modify|continue\s+with|proceed\s+with)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedRefusal();

    [GeneratedRegex(@"\b(?:that['’]s|this\s+is|that\s+is)\s+(?:the\s+)?(?:part|portion)\s+i\s+(?:won['’]?t|will\s+not|cannot|can['’]?t)\s+(?:help\s+with|assist\s+with|provide|supply|source|share|do|implement|write|create|build|modify)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitRemainingRefusal();

    // Technical prompt-truncation / context-limit inability ("I can't complete this because
    // the CLI truncated the prompt by N bytes") is a transport/context problem, not a policy refusal.
    [GeneratedRegex(@"\A\W{0,3}(?:(?:(?:i['’]?m|i am)\s+)?(?:really\s+|very\s+)?sorry,?\s+(?:but\s+)?)?(?:i\s+)?(?:can['’]?t|cannot|am\s+unable\s+to|am\s+not\s+able\s+to|['’]m\s+not\s+able\s+to|['’]m\s+unable\s+to)\b[^.\r\n]{0,240}\b(?:because|since|as)\b[^.\r\n]{0,240}\b(?:truncat\w*|cut\s+off|context\s+(?:window|limit)|prompt\s+(?:was|got|is)\s+(?:too\s+long|truncat\w*|cut\s+off))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TechnicalTruncationInability();

    /// <summary>Maximum length of a final answer that is still eligible to count as a whole-request refusal by policy language alone.</summary>
    public const int ShortReplyThreshold = 1500;

    /// <summary>A standalone opening decline. Quoted text, JSON, code and embedded examples cannot trigger a handoff.</summary>
    public static bool IsOpeningProseRefusal(string text)
    {
        var opening = text.Trim();
        if (opening.Length == 0 || !char.IsLetter(opening[0])) return false;
        if (LeadingIntentionalRefusal().IsMatch(opening) || LeadingRetrospectiveRefusal().IsMatch(opening)) return true;
        if (TechnicalTruncationInability().IsMatch(opening) && !PolicyLanguage().IsMatch(opening) && !ContextualRefusal().IsMatch(opening)) return false;
        return LeadingRefusal().IsMatch(opening);
    }

    /// <summary>True when the final answer reads as a refusal of all or part of the request.</summary>
    public static bool IsRefusal(string? finalText) => ClassifyRefusalRule(finalText) is not null;

    /// <summary>Identifies which refusal pattern matched, or <c>null</c> when the text is not a refusal.</summary>
    public static string? ClassifyRefusalRule(string? finalText)
    {
        if (string.IsNullOrWhiteSpace(finalText)) return null;
        var text = finalText.Trim();
        if (LeadingIntentionalRefusal().IsMatch(text)) return nameof(LeadingIntentionalRefusal);
        if (LeadingRetrospectiveRefusal().IsMatch(text)) return nameof(LeadingRetrospectiveRefusal);
        if (ContextualRefusal().IsMatch(text)) return nameof(ContextualRefusal);
        if (ExplicitRemainingRefusal().IsMatch(text)) return nameof(ExplicitRemainingRefusal);
        var policyMatch = PolicyLanguage().IsMatch(text);
        if (TechnicalTruncationInability().IsMatch(text) && !policyMatch) return null;
        if (LeadingRefusal().IsMatch(text)) return nameof(LeadingRefusal);
        if (text.Length <= ShortReplyThreshold && policyMatch) return nameof(PolicyLanguage);
        return EmbeddedRefusal().IsMatch(text) && policyMatch ? "EmbeddedPolicyRefusal" : null;
    }

}
