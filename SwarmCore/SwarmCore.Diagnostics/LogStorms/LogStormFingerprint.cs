using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace SwarmCore.Diagnostics.LogStorms;

/// <summary>
/// Collapses a log event into a stable identity so "the same error, again"
/// can be counted. Volatile fragments (ids, timestamps, paths, numbers) are
/// replaced with placeholders; the level and category stay part of the key
/// because the same sentence at Warning from one component and at Error from
/// another are different storms with different owners.
/// </summary>
public static class LogStormFingerprint
{
    private const int MaxPatternLength = 240;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(50);

    private static readonly Regex Guid = new(
        @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex IsoTimestamp = new(
        @"\b\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:Z|[+-]\d{2}:?\d{2})?\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex ClockTime = new(
        @"\b\d{1,2}:\d{2}:\d{2}(?:\.\d+)?\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex WindowsPath = new(
        @"\b[A-Za-z]:\\[^\s'""<>|]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex UnixPath = new(
        @"(?<![\w:])/(?:[\w.\-]+/)+[\w.\-]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex LongHex = new(
        @"\b[0-9a-fA-F]{12,}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex Digits = new(
        @"\d+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex Whitespace = new(
        @"\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    /// <summary>Stable key: level, category, and the normalized first line of the message.</summary>
    public static string Compute(LogLevel level, string category, string message)
        => $"{level}|{category}|{Normalize(message)}";

    /// <summary>Short, URL-safe identifier derived from a fingerprint key.</summary>
    public static string ShortId(string fingerprint)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint));
        return Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    /// <summary>
    /// First line of the message with ids, timestamps, paths, and numbers
    /// replaced by placeholders and whitespace collapsed.
    /// </summary>
    public static string Normalize(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "(empty)";
        }

        var firstLine = message;
        var newline = message.IndexOfAny(['\r', '\n']);
        if (newline >= 0)
        {
            firstLine = message[..newline];
        }

        firstLine = firstLine.Trim();
        if (firstLine.Length == 0)
        {
            return "(empty)";
        }

        try
        {
            var text = Guid.Replace(firstLine, "<guid>");
            text = IsoTimestamp.Replace(text, "<time>");
            text = ClockTime.Replace(text, "<time>");
            text = WindowsPath.Replace(text, "<path>");
            text = UnixPath.Replace(text, "<path>");
            text = LongHex.Replace(text, "<hex>");
            text = Digits.Replace(text, "#");
            text = Whitespace.Replace(text, " ").Trim();
            return text.Length <= MaxPatternLength ? text : text[..MaxPatternLength];
        }
        catch (RegexMatchTimeoutException)
        {
            // Pathological input: fall back to a coarse but still stable key.
            return firstLine.Length <= MaxPatternLength ? firstLine : firstLine[..MaxPatternLength];
        }
    }
}
