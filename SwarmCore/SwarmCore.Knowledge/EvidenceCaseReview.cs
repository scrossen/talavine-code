using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwarmCore.Knowledge;

/// <summary>Source-backed observations, never adjudicated facts or legal conclusions.</summary>
public sealed record EvidenceFinding(string Proposition, string Quote, string Stance, string? EventDate = null, int? QuoteStart = null);
public sealed record GroundedEvidenceFinding(EvidenceFinding Finding, string SourceId, string Version, int Start, int End);
public sealed record EvidenceBatchReview([property: JsonRequired] IReadOnlyList<EvidencePassageReview> Reviews);
public sealed record EvidencePassageReview([property: JsonRequired] string PassageId,
    [property: JsonRequired] bool Reviewed, [property: JsonRequired] IReadOnlyList<EvidenceFinding> Findings);
public sealed record CitedEvidenceBatch([property: JsonRequired] IReadOnlyList<CitedEvidencePassage> Reviews);
public sealed record CitedEvidencePassage([property: JsonRequired] string PassageId,
    [property: JsonRequired] bool Reviewed, [property: JsonRequired] IReadOnlyList<CitedEvidenceFinding> Findings);
public sealed record CitedEvidenceFinding([property: JsonRequired] string Proposition,
    [property: JsonRequired] string FirstSpan, [property: JsonRequired] string LastSpan,
    [property: JsonRequired] string Stance, string? EventDate = null);

/// <summary>
/// Shared validation for case-building. Models interpret; the host verifies exact
/// quotations and coordinates. No top-k selection or reduction discards findings.
/// Failed validation fails the passage and cannot certify a complete review.
/// </summary>
public static class EvidenceCaseReview
{
    /// <summary>Independent completion check over processed passage receipts.</summary>
    public static bool HasCompleteCoverage(IEnumerable<EvidenceTraversal.Passage> receipts, int expectedSources)
    {
        var groups = receipts.GroupBy(p => p.SourceId, StringComparer.Ordinal).ToArray();
        if (expectedSources <= 0 || groups.Length != expectedSources) return false;
        foreach (var group in groups)
        {
            var ordered = group.OrderBy(p => p.Start).ToArray();
            var first = ordered[0];
            var next = 0;
            foreach (var p in ordered)
            {
                if (p.Start != next || p.End <= p.Start || p.End > first.Total
                    || p.Total != first.Total || p.Version != first.Version) return false;
                next = p.End;
            }
            if (next != first.Total) return false;
        }
        return true;
    }

    public static IReadOnlyList<GroundedEvidenceFinding> Parse(string response, EvidenceTraversal.Passage passage)
    {
        var json = response.Trim();
        if (json.StartsWith("```", StringComparison.Ordinal))
        {
            var newline = json.IndexOf('\n');
            var end = json.LastIndexOf("```", StringComparison.Ordinal);
            if (newline < 0 || end <= newline) throw new FormatException("Incomplete evidence findings JSON.");
            json = json[(newline + 1)..end];
        }
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("findings", out var findings) || findings.ValueKind != JsonValueKind.Array
            || !doc.RootElement.TryGetProperty("reviewed", out var reviewed) || reviewed.ValueKind != JsonValueKind.True)
            throw new FormatException("The model did not confirm review of this passage.");
        var result = new List<GroundedEvidenceFinding>();
        foreach (var row in findings.EnumerateArray())
        {
            var finding = JsonSerializer.Deserialize<EvidenceFinding>(row.GetRawText(), new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new FormatException("Missing evidence finding.");
            if (string.IsNullOrWhiteSpace(finding.Proposition) || string.IsNullOrWhiteSpace(finding.Quote)
                || finding.Stance is not ("supports" or "contradicts" or "context" or "uncertain"))
                throw new FormatException("Each finding needs a proposition, original quotation and evidence stance.");
            var (offset, length) = finding.QuoteStart is { } at
                ? (at >= 0 && at <= passage.Text.Length - finding.Quote.Length
                    && passage.Text.AsSpan(at, finding.Quote.Length).SequenceEqual(finding.Quote.AsSpan())
                    ? (at, finding.Quote.Length) : (-1, 0))
                : LocateQuotation(passage.Text, finding.Quote);
            if (offset < 0) throw new FormatException("A finding's quotation does not occur in its source passage.");
            // Always publish the original substring, including its original line breaks.
            // A unique whitespace-only match can recover PDF wrapping; words, punctuation,
            // case and Unicode characters must still agree exactly. Never use fuzzy matching.
            finding = finding with { Quote = passage.Text.Substring(offset, length) };
            result.Add(new(finding, passage.SourceId, passage.Version, passage.Start + offset,
                passage.Start + offset + finding.Quote.Length));
        }
        return result;
    }

    private static (int Offset, int Length) LocateQuotation(string original, string quote)
    {
        var exact = original.IndexOf(quote, StringComparison.Ordinal);
        if (exact >= 0) return (exact, quote.Length);
        var (text, starts, ends) = WhitespaceMap(original);
        var (needle, _, _) = WhitespaceMap(quote);
        if (needle.Length == 0) return (-1, 0);
        var at = text.IndexOf(needle, StringComparison.Ordinal);
        if (at < 0 || text.IndexOf(needle, at + 1, StringComparison.Ordinal) >= 0) return (-1, 0);
        return (starts[at], ends[at + needle.Length - 1] - starts[at]);
    }

    private static (string Text, List<int> Starts, List<int> Ends) WhitespaceMap(string value)
    {
        var text = new System.Text.StringBuilder();
        var starts = new List<int>(); var ends = new List<int>();
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsWhiteSpace(value[i]))
            {
                if (text.Length == 0) continue;
                if (text[^1] == ' ') { ends[^1] = i + 1; continue; }
                text.Append(' ');
            }
            else text.Append(value[i]);
            starts.Add(i); ends.Add(i + 1);
        }
        if (text.Length > 0 && text[^1] == ' ')
        { text.Length--; starts.RemoveAt(starts.Count - 1); ends.RemoveAt(ends.Count - 1); }
        return (text.ToString(), starts, ends);
    }
}
