using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Security;
using SwarmCore.Coding.Projects;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Computer;

internal sealed partial class TaskPreviewDiagnosticBuffer
{
    internal const int Capacity = 128;
    private const int MaxInputLength = 4096;
    private const int MaxLocationLength = 384;
    private const int MaxMessageLength = 512;
    private const string Redacted = "[redacted]";
    private readonly object sync = new();
    private readonly Queue<TaskPreviewDiagnostic> entries = new(Capacity);
    private readonly long[] totals = new long[5];
    private long sequence, dropped, truncated;
    private bool closed;

    public void Add(TaskPreviewDiagnosticKind kind, string? location, string? message = null, int? httpStatus = null,
        int? line = null, int? column = null)
    {
        var observedAt = DateTimeOffset.UtcNow;
        lock (sync)
        {
            if (closed) return;
            var limited = location?.Length > MaxInputLength;
            var safeLocation = Bound(SafeLocation(location), MaxLocationLength, ref limited);
            var safeMessage = SafeMessage(message, ref limited);
            totals[(int)kind]++;
            if (limited) truncated++;
            if (entries.Count == Capacity)
            {
                entries.Dequeue();
                dropped++;
            }
            entries.Enqueue(new(++sequence, kind, observedAt, safeLocation, line, column, httpStatus, safeMessage));
        }
    }

    public TaskPreviewDiagnosticsSnapshot Snapshot(TaskPreviewRun run)
    {
        lock (sync)
        {
            return new(run, new(totals[0], totals[1], totals[2], totals[3], totals[4], dropped, truncated), entries.ToArray());
        }
    }

    public void Clear(bool close = false)
    {
        lock (sync)
        {
            entries.Clear();
            Array.Clear(totals);
            dropped = truncated = 0;
            closed |= close;
        }
    }

    private static string? SafeLocation(string? location)
    {
        if (location is not { Length: > 0 and <= MaxInputLength }
            || !Uri.TryCreate(location, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return null;
        var safe = PlaywrightComputerSurface.SafeUrl(uri.AbsoluteUri);
        var decoded = PlainText(Uri.UnescapeDataString(safe));
        return !PercentEscape().IsMatch(decoded) && CredentialPatterns.Scrub(decoded, Redacted) == decoded && !SensitiveHeader().IsMatch(decoded)
            ? safe : new Uri(safe).GetLeftPart(UriPartial.Authority);
    }

    private static string? SafeMessage(string? message, ref bool limited)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        if (message.Length > MaxInputLength)
        {
            // Scrubbing a raw prefix can leave half a credential or URL in the result.
            limited = true;
            return null;
        }
        var plain = PlainText(message);
        if (plain.Length == 0) return null;
        if (plain.Contains("-----BEGIN ", StringComparison.Ordinal) || IsStructuredPayload(plain))
        {
            // Console text may represent a serialized object instead of a short message.
            limited = true;
            return null;
        }

        var cleaned = SensitiveHeader().Replace(plain, "${header}: [redacted]");
        cleaned = EmbeddedUrl().Replace(cleaned, match => SafeEmbeddedUrl(match.Value));
        if (PercentEscape().IsMatch(cleaned))
        {
            // A residual encoded token may contain credentials or a whole URL. Decoding it as
            // prose could manufacture whitespace inside a secret and leave the suffix visible.
            limited = true;
            return null;
        }
        cleaned = CredentialPatterns.Scrub(cleaned, Redacted);
        var newline = cleaned.AsSpan().IndexOfAny('\r', '\n');
        if (newline >= 0)
        {
            limited = true;
            cleaned = cleaned[..newline];
        }
        return Bound(cleaned.Trim(), MaxMessageLength, ref limited);
    }

    private static bool IsStructuredPayload(string message)
    {
        if (message[0] is not ('{' or '[')) return false;
        try
        {
            // The caller has already bounded the input. Skip exactly the leading JSON value,
            // because a message can include a serialized object followed by ordinary prose.
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(message), new JsonReaderOptions { MaxDepth = MaxInputLength });
            return reader.Read() && reader.TrySkip();
        }
        catch (JsonException) { return false; }
    }

    private static string PlainText(string value)
        => string.Concat(value.Where(c => (!char.IsControl(c) || c is '\r' or '\n' or '\t')
            && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)).Trim();

    private static string SafeEmbeddedUrl(string source)
    {
        var token = source.TrimEnd('"', '\'', '`');
        if (token.StartsWith("//", StringComparison.Ordinal)) return SafeLocation("https:" + token)?[6..] ?? Redacted;
        if (token.Contains("://", StringComparison.Ordinal)) return SafeLocation(token) ?? Redacted;
        var delimiter = token.AsSpan().IndexOfAny('?', '#');
        return delimiter <= 0 ? Redacted : token[..delimiter];
    }

    private static string? Bound(string? value, int max, ref bool limited)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= max) return value;
        limited = true;
        var prefix = max - 1;
        if (char.IsHighSurrogate(value[prefix - 1])) prefix--;
        return value[..prefix] + "…";
    }

    [GeneratedRegex("""\b(?<header>(?:proxy[-_ ]?)?authorization|(?:set[-_ ]?)?cookie)["']?\s*[:=][^\r\n]*""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveHeader();

    [GeneratedRegex("""(?:[a-z][a-z0-9+.\-]*://|//|(?:blob|data|file|javascript):)\S+|[^\s"'<>`=]+[?#]\S+|[?#][a-z0-9_%-]+=\S+""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex EmbeddedUrl();

    [GeneratedRegex("%[a-f0-9]{2}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PercentEscape();
}
