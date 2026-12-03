using System.Globalization;
using System.Text.RegularExpressions;

namespace SwarmCore.Knowledge;

public sealed record EvidenceConnectionCitation(string Source, string Version, int Start, int End,
    string Quote, string? Location);
public sealed record EvidenceConnectionHit(EvidenceConnectionCitation Citation, string? OriginalBytes,
    int ReferenceStart, int ReferenceEnd);
public sealed record EvidenceConnection(string Key, string Label, string Kind, int Sources,
    int Occurrences, int DeepestPage);

/// <summary>Indexes exact references as a bipartite graph. A shared reference is a lead,
/// never proof that two records describe the same event or independently corroborate a claim.</summary>
public sealed partial class EvidenceConnectionIndex
{
    private readonly Dictionary<string, List<EvidenceConnectionHit>> _hits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _sourceToKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Label, string Kind)> _labels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _lastPage = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(string Version, int Start, string Page)>> _pages = new(StringComparer.Ordinal);
    private (string Source, string Version, int Offset, string Text)? _pendingLine;

    [GeneratedRegex(@"(?<![\p{L}\d])(?:(?<id>[A-Z]{1,12}\d{4,}(?:[-–/]\d{2,})*|[A-Z]{1,12}[-–/]\d{3,}(?:[-–/][A-Z\d]{2,})*|\d{4,}[-–/][A-Z\d]{3,}(?:[-–/][A-Z\d]{2,})*)|(?<money>[$€£]\s*(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d{2})?)(?![\d,]|\.\d))(?![\p{L}\d@])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex References();

    [GeneratedRegex(@"^\[PDF page (?<page>[0-9]+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex PdfLocator();

    [GeneratedRegex("""(?:\[cid:[^\]\r\n]*\]|(?:cid:|https?://)[^\s<>"\]]+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TransportReferences();

    public void Add(EvidenceTraversal.Passage passage, string? originalBytes, CancellationToken ct = default)
    {
        var text = passage.Text;
        var offset = passage.Start;
        if (_pendingLine is { } pending)
        {
            if (pending.Source != passage.SourceId || pending.Version != passage.Version
                || pending.Offset + pending.Text.Length != passage.Start)
                throw new InvalidOperationException("Connection passages must be supplied in original order.");
            offset = pending.Offset;
            text = pending.Text + text;
            _pendingLine = null;
        }
        var start = 0;
        var previous = _lastPage.GetValueOrDefault(passage.SourceId);
        while (start < text.Length)
        {
            ct.ThrowIfCancellationRequested();
            var next = text.IndexOf('\n', start);
            if (next < 0 && passage.End < passage.Total)
            {
                _pendingLine = (passage.SourceId, passage.Version, offset + start, text[start..]);
                break;
            }
            if (next < 0) next = text.Length;
            var line = text[start..next];
            var page = PdfLocator().Match(line);
            if (page.Success)
            {
                previous = page.Groups["page"].Value;
                _lastPage[passage.SourceId] = previous;
                if (!_pages.TryGetValue(passage.SourceId, out var pages)) _pages[passage.SourceId] = pages = [];
                pages.Add((passage.Version, offset + start, previous));
            }
            // Original byte hashes and extractor-owned labels are identity metadata.
            // They should never become a relationship in the graph.
            else if (!line.StartsWith("[Original file SHA-256:", StringComparison.Ordinal))
            {
                var transport = TransportReferences().Matches(line);
                foreach (Match match in References().Matches(line))
                {
                    if (transport.Any(tag => tag.Index < match.Index + match.Length && match.Index < tag.Index + tag.Length))
                        continue;
                    var kind = match.Groups["money"].Success ? "Amount" : "Identifier";
                    var canonical = match.Value.Replace("–", "-", StringComparison.Ordinal).ToUpperInvariant();
                    if (kind == "Amount")
                    {
                        if (!decimal.TryParse(match.Value.AsSpan(1).Trim(), NumberStyles.AllowThousands | NumberStyles.AllowDecimalPoint,
                            CultureInfo.InvariantCulture, out var amount)) continue;
                        canonical = match.Value[0] + amount.ToString("0.00", CultureInfo.InvariantCulture);
                    }
                    else if (!IsMeaningfulIdentifier(canonical))
                    {
                        continue;
                    }
                    var key = kind + ":" + canonical;
                    // Keep a readable excerpt around the match. The exact UTF-16 range
                    // and quote survive even for very long single-line records.
                    var left = Math.Max(0, match.Index - 170);
                    var right = Math.Min(line.Length, match.Index + match.Length + 170);
                    if (left > 0 && char.IsLowSurrogate(line[left])) left--;
                    if (right < line.Length && char.IsLowSurrogate(line[right])) right++;
                    var citation = new EvidenceConnectionCitation(passage.SourceId, passage.Version,
                        offset + start + left, offset + start + right, line[left..right],
                        previous is null ? null : "PDF page " + previous);
                    if (!_hits.TryGetValue(key, out var hits)) _hits[key] = hits = [];
                    if (!_sourceToKeys.TryGetValue(passage.SourceId, out var keys)) _sourceToKeys[passage.SourceId] = keys = new(StringComparer.Ordinal);
                    keys.Add(key);
                    _labels.TryAdd(key, (canonical, kind));
                    hits.Add(new(citation, originalBytes, offset + start + match.Index,
                        offset + start + match.Index + match.Length));
                }
            }
            start = next + 1;
        }
    }

    public string? Location(string source, string version, int offset)
    {
        if (!_pages.TryGetValue(source, out var pages)) return null;
        var page = pages.LastOrDefault(item => item.Version == version && item.Start <= offset);
        return page.Page is null ? null : "PDF page " + page.Page;
    }

    public IReadOnlyList<EvidenceConnectionHit> Hits(string key) => _hits.TryGetValue(key, out var hits) ? hits : [];

    public IReadOnlyList<EvidenceConnection> Connections(string? source = null)
    {
        var keys = source is null ? _hits.Keys.AsEnumerable()
            : _sourceToKeys.TryGetValue(source, out var linked) ? linked : [];
        return keys.Select(key =>
            {
                var rows = _hits[key];
                var label = _labels[key];
                // Copies with identical original bytes do not create additional evidence.
                var origins = rows.Select(hit => hit.OriginalBytes ?? hit.Citation.Version).Distinct(StringComparer.Ordinal).Count();
                var deepestPage = rows.Select(hit => hit.Citation.Location is { } place
                    && int.TryParse(place.AsSpan("PDF page ".Length), CultureInfo.InvariantCulture, out var page) ? page : 0).Max();
                return new EvidenceConnection(key, label.Label, label.Kind, origins, rows.Count, deepestPage);
            })
            .Where(item => item.Sources > 1)
            .OrderByDescending(item => item.Sources)
            .ThenBy(item => item.Kind == "Identifier" ? 0 : 1)
            .ThenByDescending(item => item.DeepestPage)
            .ThenBy(item => item.Key, StringComparer.Ordinal)
            .ToArray();
    }

    private static readonly HashSet<string> NoiseIdentifierPrefixes = new(StringComparer.Ordinal)
    {
        "DATED", "DATE", "PAGE", "PAGES", "LINE", "LINES", "PHONE", "FAX", "TEL", "EXT",
        "SUITE", "STE", "BOX", "UNIT", "APT", "FLOOR", "BLDG", "ROOM", "FILE", "COPY",
        "DRAFT", "ITEM", "PART", "RULE", "CODE", "FORM", "YEAR", "MONTH", "WEEK", "DAYS",
        "TIME", "TOTAL", "NET", "TAX", "FEE", "CHECK", "PAID", "DUE", "SENT", "FROM",
        "MAIL", "EMAIL", "COUNTER", "SIGNED", "FILED", "ENTER", "ORDER", "STATE", "COUNTY",
        "CITY", "ZIP", "USA", "NORTH", "SOUTH", "EAST", "WEST", "ROAD", "AVE", "BLVD",
        "STREET", "DRIVE", "LANE", "COURT", "HTTP", "HTTPS", "UTF", "ISO", "MIME",
        "JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "SEPT", "OCT", "NOV", "DEC",
        "JANUARY", "FEBRUARY", "MARCH", "APRIL", "JUNE", "JULY", "AUGUST", "SEPTEMBER", "OCTOBER", "NOVEMBER", "DECEMBER",
        "MON", "TUE", "WED", "THU", "FRI", "SAT", "SUN",
        "ARIZONA", "CALIFORNIA", "COLORADO", "FLORIDA", "GEORGIA", "ILLINOIS", "INDIANA",
        "MICHIGAN", "MINNESOTA", "NEVADA", "NEWYORK", "OREGON", "TEXAS", "UTAH", "VIRGINIA", "WASHINGTON"
    };

    /// <summary>
    /// Reject PDF line-wrap accidents (e.g. "ARIZONA85004", "SANTILLI1220"),
    /// document header stamps ("DATED/1144", "COUNTER-041726"), and bare year ranges
    /// while preserving genuine case, account, invoice, policy, and transaction IDs.
    /// </summary>
    internal static bool IsMeaningfulIdentifier(string canonical)
    {
        if (string.IsNullOrWhiteSpace(canonical) || canonical.Length < 5) return false;

        // Extract leading letters (if any)
        var letterCount = 0;
        while (letterCount < canonical.Length && char.IsLetter(canonical[letterCount]))
            letterCount++;

        var hasSeparator = canonical.IndexOfAny(['-', '/']) >= 0;
        if (letterCount > 0)
        {
            var prefix = canonical[..letterCount];
            if (NoiseIdentifierPrefixes.Contains(prefix)) return false;

            if (!hasSeparator)
            {
                // Unseparated alphanumeric IDs like CV2024002168 or BATES001234
                // have a compact prefix (<=5 letters) and >=5 trailing digits.
                // Longer English words glued to 4-5 digit ZIP/street numbers fail this check.
                var trailingDigits = canonical.Length - letterCount;
                if (letterCount > 5 || trailingDigits < 5) return false;
                if (letterCount == 5 && trailingDigits < 6) return false;
            }
            else
            {
                // Separated IDs like CV2026-001060, TXN-942556, AG-524879 have compact prefixes (<=5 letters).
                // Words >5 letters before a hyphen/slash (e.g. COUNTER-041726) are prose stamps.
                if (letterCount > 5) return false;
                // Slash-separated "WORD/1234" stamps need a short code prefix (<=3 letters)
                if (canonical.Contains('/') && letterCount > 3 && !canonical.Contains('-')) return false;
            }
        }
        else if (canonical.Length == 9 && (canonical[4] == '-' || canonical[4] == '/'))
        {
            // Reject bare year ranges like 2024-2025 or 2025/2026
            if (int.TryParse(canonical.AsSpan(0, 4), CultureInfo.InvariantCulture, out var y1)
                && int.TryParse(canonical.AsSpan(5, 4), CultureInfo.InvariantCulture, out var y2)
                && y1 is >= 1900 and <= 2099 && y2 is >= 1900 and <= 2099)
                return false;
        }

        return true;
    }
}
