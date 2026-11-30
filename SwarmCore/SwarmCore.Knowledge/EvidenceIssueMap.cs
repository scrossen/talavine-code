namespace SwarmCore.Knowledge;

/// <summary>Organizes an entire grounded ledger for drafting. Topic membership is a search lead.
/// Stance belongs to the original review question and must be reassessed for each argument.</summary>
public sealed record EvidenceIssue(string Name, string[] Terms);
public sealed record EvidenceIssueBucket(string Name, IReadOnlyList<int> Findings,
    IReadOnlyDictionary<string, int> ReviewStances, int OriginalCount);

public sealed record EvidenceIssueMap(int FindingCount, int MatchedCount, IReadOnlyList<EvidenceIssueBucket> Buckets)
{
    public const string Unassigned = "unassigned";

    // Overlap is a navigation aid for a saved proposal, not a verdict on an allegation.
    public static HashSet<int> FindCitationOverlaps(IReadOnlyList<GroundedEvidenceFinding> findings,
        IEnumerable<FilingCitation> citations)
    {
        var byOriginal = citations.Where(c => c.Kind == "evidence" && c.Start >= 0
            && c.End > c.Start && c.Quote?.Length == c.End - c.Start).ToLookup(c => (c.Source, c.Version));
        var result = new HashSet<int>();
        for (var id = 0; id < findings.Count; id++)
        {
            var row = findings[id];
            if (row.Start < 0 || row.End <= row.Start || row.Finding.Quote.Length != row.End - row.Start) continue;
            foreach (var citation in byOriginal[(row.SourceId, row.Version)])
            {
                var start = Math.Max(citation.Start, row.Start);
                var end = Math.Min(citation.End, row.End);
                if (end <= start || !row.Finding.Quote.AsSpan(start - row.Start, end - start)
                    .SequenceEqual(citation.Quote.AsSpan(start - citation.Start, end - start))) continue;
                result.Add(id);
                break;
            }
        }
        return result;
    }

    public static EvidenceIssueMap Build(IReadOnlyList<GroundedEvidenceFinding> findings,
        IReadOnlyList<EvidenceIssue> issues, CancellationToken ct = default)
    {
        if (issues.Count is < 1 or > 24)
            throw new ArgumentException("Supply between one and 24 issues per map.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Unassigned };
        foreach (var issue in issues)
        {
            if (issue is null || string.IsNullOrWhiteSpace(issue.Name) || !names.Add(issue.Name.Trim())
                || issue.Name.Length > 160 || issue.Name != issue.Name.Trim()
                || issue.Terms is not { Length: > 0 and <= 32 }
                || issue.Terms.Any(term => string.IsNullOrWhiteSpace(term) || term.Length > 160 || term != term.Trim()))
                throw new ArgumentException("Each issue needs a unique name and short words or phrases. The name unassigned is reserved.");
        }

        var buckets = issues.Select(_ => new List<int>()).Append(new List<int>()).ToArray();
        for (var id = 0; id < findings.Count; id++)
        {
            ct.ThrowIfCancellationRequested();
            var finding = findings[id].Finding;
            var matched = false;
            for (var topic = 0; topic < issues.Count; topic++)
            {
                if (!issues[topic].Terms.Any(term =>
                    finding.Proposition.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || finding.Quote.Contains(term, StringComparison.OrdinalIgnoreCase))) continue;
                buckets[topic].Add(id);
                matched = true;
            }
            if (!matched) buckets[^1].Add(id);
        }

        // Interleave stances and originals. Repeated findings from a long document
        // cannot fill the first page ahead of every contrary or uncertain source.
        EvidenceIssueBucket Finish(string name, List<int> ids)
        {
            var stances = ids.GroupBy(id => findings[id].Finding.Stance).ToArray();
            var byStance = stances.OrderBy(group => group.Key switch
                { "contradicts" => 0, "uncertain" => 1, "supports" => 2, _ => 3 })
                .Select(group => Interleave(group.GroupBy(id => findings[id].SourceId).Select(rows => rows.AsEnumerable())));
            return new(name, Interleave(byStance).ToArray(), stances.ToDictionary(g => g.Key, g => g.Count()),
                ids.Select(id => findings[id].SourceId).Distinct(StringComparer.Ordinal).Count());
        }
        return new(findings.Count, findings.Count - buckets[^1].Count, issues.Select(i => i.Name)
            .Append(Unassigned).Select((name, i) => Finish(name, buckets[i])).ToArray());
    }

    private static IEnumerable<int> Interleave(IEnumerable<IEnumerable<int>> sets)
    {
        var queues = new Queue<Queue<int>>(sets.Select(set => new Queue<int>(set)).Where(set => set.Count > 0));
        while (queues.TryDequeue(out var queue))
        {
            yield return queue.Dequeue();
            if (queue.Count > 0) queues.Enqueue(queue);
        }
    }
}
