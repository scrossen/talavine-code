using System.Text.RegularExpressions;

namespace SwarmCore.Coding.Routing;

/// <summary>
/// A provider's subscription-access diagnostic can arrive as ordinary assistant text,
/// even in a successful CLI result. Keep this anchored to the diagnostic itself so
/// answers quoting or discussing it do not become route failures.
/// </summary>
internal static partial class ProviderAccessFailure
{
    internal static bool IsSubscriptionDenied(string? text)
        => !string.IsNullOrWhiteSpace(text) && SubscriptionDenied().IsMatch(text.Trim());

    [GeneratedRegex(@"\A(?:your|the)\s+(?:organi[sz]ation|administrator|admin)\s+(?:has\s+)?(?:disabled|blocked|revoked)\s+"
        + @"(?:[\p{L}\p{N}_+.-]+\s+){0,12}subscription\s+access(?=\s*(?:[.·:;!]|$)|\s+(?:for|to)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SubscriptionDenied();
}
