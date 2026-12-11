using System.Text.RegularExpressions;

namespace SwarmCore.Diagnostics.Support;

/// <summary>
/// Best-effort credential masking for bounded diagnostic narratives sent to support.
/// Callers must still exclude private source content; pattern matching cannot classify it.
/// </summary>
public static class RepairSupportRedactor
{
    private const int MaximumInputCharacters = 32 * 1024;
    private const string Redacted = "[redacted]";
    private const string Truncated = "… (truncated)";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
                                         | RegexOptions.Compiled | RegexOptions.NonBacktracking;

    private static readonly Regex PrivateKey = Pattern(
        @"-----BEGIN (?:[A-Z0-9 ]+ )?PRIVATE KEY-----[\s\S]*?(?:-----END (?:[A-Z0-9 ]+ )?PRIVATE KEY-----|$)");
    private static readonly Regex UrlUserInfo = Pattern(
        @"(?<prefix>\b[a-z][a-z0-9+.-]{1,15}://)[^/\s@]+@");
    // Query/fragment data often includes signed URLs or opaque auth values whose
    // parameter names vary by provider. Keep the origin/path and remove all of it.
    private static readonly Regex UrlQuery = Pattern(
        "(?<prefix>\\b[a-z][a-z0-9+.-]{1,15}://[^\\s?#<>\"']+)[?#][^\\s<>\"']*");
    private static readonly Regex CredentialAssignment = Pattern(
        """
        (?<prefix>\b(?:[a-z0-9]+[_-])*(?:password|passwd|pwd|secret|token|api[_-]?key|credential|authorization|cookie|private[_-]?key|client[_-]?secret|access[_-]?token|refresh[_-]?token|id[_-]?token|session[_-]?token|connection[_-]?string|sas|sig|signature)(?:[_-](?:value|key|secret|token))?["']?\s*[:=]\s*)(?:"(?:\\.|[^"\\])*(?:"|$)|'(?:\\.|[^'\\])*(?:'|$)|[^\s,;}\]]+)
        """);
    private static readonly Regex AuthorizationValue = Pattern(
        @"\b(?:Bearer|Basic)\s+[A-Za-z0-9._~+/-]+=*");
    private static readonly Regex CredentialHeader = Pattern(
        @"(?<prefix>\b(?:Cookie|Set-Cookie|Authorization|Proxy-Authorization)\s*:\s*)[^\r\n]+");
    private static readonly Regex CommonToken = Pattern(
        @"\b(?:sk-[A-Za-z0-9_-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AIza[A-Za-z0-9_-]{20,}|AKIA[A-Z0-9]{16}|eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,})\b");
    private static readonly Regex EmailAddress = Pattern(
        @"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b");
    private static readonly Regex UnixHomePath = Pattern(
        @"(?<prefix>/(?:Users|home)/)[^/\s'""<>|]+");
    private static readonly Regex WindowsHomePath = Pattern(
        @"(?<prefix>[A-Za-z]:\\Users\\)[^\\\s'""<>|]+");

    /// <summary>
    /// Scrubs emails, local user home directory names, and all credential/token/query patterns
    /// before diagnostic crash text leaves a machine.
    /// </summary>
    public static string RedactCrashText(string? value, int maximumCharacters)
    {
        if (string.IsNullOrWhiteSpace(value) || maximumCharacters <= 0) return string.Empty;
        var text = value[..Math.Min(value.Length, MaximumInputCharacters)];
        try
        {
            text = EmailAddress.Replace(text, "[redacted-email]");
            text = UnixHomePath.Replace(text, "${prefix}[user]");
            text = WindowsHomePath.Replace(text, "${prefix}[user]");
        }
        catch (RegexMatchTimeoutException)
        {
            return "[Diagnostic text withheld because PII redaction exceeded its limit.]";
        }
        return Redact(text, maximumCharacters);
    }

    public static string Redact(string? value, int maximumCharacters)
    {
        if (string.IsNullOrWhiteSpace(value) || maximumCharacters <= 0) return string.Empty;
        var inputWasTruncated = value.Length > MaximumInputCharacters;
        var text = value[..Math.Min(value.Length, MaximumInputCharacters)];
        try
        {
            text = PrivateKey.Replace(text, Redacted);
            text = UrlUserInfo.Replace(text, "${prefix}" + Redacted + "@");
            text = UrlQuery.Replace(text, "${prefix}?" + Redacted);
            text = AuthorizationValue.Replace(text, Redacted);
            text = CredentialHeader.Replace(text, "${prefix}" + Redacted);
            text = CredentialAssignment.Replace(text, "${prefix}\"" + Redacted + "\"");
            text = CommonToken.Replace(text, Redacted);
        }
        catch (RegexMatchTimeoutException)
        {
            // A failure to sanitize must never fall back to the original text.
            text = "[Diagnostic text withheld because credential redaction exceeded its limit.]";
        }

        if (text.Length <= maximumCharacters && !inputWasTruncated) return text;
        if (maximumCharacters <= Truncated.Length) return Truncated[..maximumCharacters];
        return text[..Math.Min(text.Length, maximumCharacters - Truncated.Length)] + Truncated;
    }

    private static Regex Pattern(string pattern) => new(pattern, Options, TimeSpan.FromMilliseconds(250));
}
