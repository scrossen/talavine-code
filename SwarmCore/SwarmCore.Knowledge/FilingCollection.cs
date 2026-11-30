namespace SwarmCore.Knowledge;

public sealed record FilingCollectionFile(string Identity, string Sha256, bool Reviewed);

public static class FilingCollection
{
    /// <summary>Derive only exact-byte duplicate dispositions. Every distinct unreviewed
    /// original still requires its own reviewed evidence or an independently audited exclusion.</summary>
    public static IReadOnlyList<FilingCollectionDecision> CompleteDuplicates(IReadOnlyList<FilingCollectionFile> files,
        IReadOnlyList<FilingCollectionDecision>? decisions)
    {
        var result = (decisions ?? []).ToList();
        var proposed = result.GroupBy(d => d.Source, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        foreach (var group in files.Where(f => !string.IsNullOrWhiteSpace(f.Sha256)).GroupBy(f => f.Sha256, StringComparer.Ordinal))
        {
            var representative = group.Where(f => f.Reviewed || proposed.TryGetValue(f.Identity, out var rows)
                    && rows.Length == 1 && rows[0].Disposition == "excluded" && !string.IsNullOrWhiteSpace(rows[0].Reason))
                .OrderByDescending(f => f.Reviewed).ThenBy(f => f.Identity, StringComparer.Ordinal).FirstOrDefault();
            if (representative is null) continue;
            foreach (var file in group.Where(f => !f.Reviewed && !proposed.ContainsKey(f.Identity)))
                result.Add(new(file.Identity, "duplicate", "Host verified identical original bytes.", representative.Identity));
        }
        return result;
    }

    public static IReadOnlyList<FilingIssue> Validate(IReadOnlyList<FilingCollectionFile> files,
        IReadOnlyList<FilingCollectionDecision>? decisions)
    {
        var issues = new List<FilingIssue>();
        var originals = files.ToDictionary(f => f.Identity, StringComparer.Ordinal);
        var proposed = (decisions ?? []).GroupBy(d => d.Source, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (string.IsNullOrWhiteSpace(file.Sha256)) issues.Add(new(file.Identity, "Current original bytes were not verified."));
            if (file.Reviewed)
            {
                if (proposed.ContainsKey(file.Identity)) issues.Add(new(file.Identity, "Reviewed evidence cannot also be excluded."));
                continue;
            }
            if (!proposed.TryGetValue(file.Identity, out var rows) || rows.Length != 1)
            { issues.Add(new(file.Identity, "This attachment has no unique collection decision. Review it or explain its exclusion.")); continue; }
            var decision = rows[0];
            if (string.IsNullOrWhiteSpace(decision.Reason)) issues.Add(new(file.Identity, "An exclusion reason is required."));
            if (decision.Disposition == "duplicate")
            {
                // Structural eligibility only: the host must independently audit every
                // excluded representative before it can issue a successful filing receipt.
                bool HasDirectReview(FilingCollectionFile target) => target.Reviewed
                    || (proposed.TryGetValue(target.Identity, out var targetRows) && targetRows.Length == 1
                        && targetRows[0].Disposition == "excluded" && !string.IsNullOrWhiteSpace(targetRows[0].Reason));
                if (decision.DuplicateOf is null || !originals.TryGetValue(decision.DuplicateOf, out var representative)
                    || !HasDirectReview(representative) || representative.Identity == file.Identity
                    || string.IsNullOrWhiteSpace(file.Sha256) || representative.Sha256 != file.Sha256)
                    issues.Add(new(file.Identity, "A duplicate must match current bytes of a reviewed attachment or a directly excluded original requiring independent audit; chains and names are insufficient."));
            }
            else if (decision.Disposition != "excluded")
                issues.Add(new(file.Identity, "Use excluded or duplicate; relevant originals must be linked and reviewed."));
        }
        foreach (var key in proposed.Keys.Where(k => !originals.ContainsKey(k)))
            issues.Add(new(key, "Collection decision is outside the current attachment inventory."));
        return issues;
    }
}
