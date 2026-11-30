using System.Text;

namespace SwarmCore.Knowledge;

/// <summary>Lossless source coordinates for model-selected citations. The model
/// selects spans; only the host copies quotation text from the original.</summary>
public sealed class EvidenceSourceSpans
{
    public sealed record Span(string Id, int Start, int End);
    public IReadOnlyList<Span> Spans { get; }
    private readonly EvidenceTraversal.Passage passage;

    public EvidenceSourceSpans(EvidenceTraversal.Passage passage, string passageId)
    {
        this.passage = passage;
        var spans = new List<Span>();
        var start = 0;
        for (var i = 0; i < passage.Text.Length; i++)
        {
            var c = passage.Text[i];
            var nextIsWhitespace = i + 1 == passage.Text.Length || char.IsWhiteSpace(passage.Text[i + 1]);
            // Readable citation units, never a source-length or passage-count limit.
            if (c != '\n' && !(c is '.' or '!' or '?' && nextIsWhitespace)
                && !(i - start >= 256 && char.IsWhiteSpace(c))) continue;
            spans.Add(new($"{passageId}-S{spans.Count}", start, i + 1));
            start = i + 1;
        }
        if (start < passage.Text.Length) spans.Add(new($"{passageId}-S{spans.Count}", start, passage.Text.Length));
        Spans = spans;
    }

    public string Render()
    {
        var text = new StringBuilder();
        foreach (var span in Spans)
            text.Append('[').Append(span.Id).Append("] ").Append(passage.Text.AsSpan(span.Start, span.End - span.Start)).Append('\n');
        return text.ToString();
    }

    public EvidencePassageReview Resolve(CitedEvidencePassage review)
    {
        if (!review.Reviewed || review.Findings is null) throw new FormatException("Passage review not confirmed.");
        var byId = Spans.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var findings = review.Findings.Select(f =>
        {
            if (f.FirstSpan is null || f.LastSpan is null
                || !byId.TryGetValue(f.FirstSpan, out var first) || !byId.TryGetValue(f.LastSpan, out var last)
                || first.Start > last.Start)
                throw new FormatException("The finding cites unknown, reversed or foreign source spans.");
            return new EvidenceFinding(f.Proposition, passage.Text[first.Start..last.End], f.Stance, f.EventDate, first.Start);
        }).ToArray();
        return new(review.PassageId, true, findings);
    }
}
