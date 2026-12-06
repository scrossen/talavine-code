using SwarmCore.Abstractions.Context;
namespace SwarmCore.Knowledge;

/// <summary>Enforces a measured final payload cap; adapters supply their actual wire serializer.</summary>
public static class KnowledgeContextBudget
{
    public static ContextPack Fit(ContextPack pack, Func<ContextPack, int> measureCharacters)
    {
        if (pack.Policy.MaxWireTokens is < 128 or > 32000)
            throw new ArgumentOutOfRangeException(nameof(pack), "Wire budget must be between 128 and 32000 estimated tokens.");
        var maximum = checked(pack.Policy.MaxWireTokens * 4);
        var candidate = pack;
        // Track omitted items so the caller never suffers silent truncation when wire headroom is tight.
        var manifest = candidate.OverflowManifest.ToList();
        var manifestIds = manifest.Select(static m => m.Id).ToHashSet(StringComparer.Ordinal);
        var sourceById = candidate.Sources
            .Where(static s => !string.IsNullOrWhiteSpace(s.Id))
            .GroupBy(static s => s.Id, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.Ordinal);

        // First check if trimming only the overflow manifest tail makes all real evidence items fit.
        while (candidate.OverflowManifest.Count > 0 && measureCharacters(candidate) > maximum)
        {
            manifest.RemoveAt(manifest.Count - 1);
            candidate = candidate with { OverflowManifest = manifest.ToArray() };
        }

        // Each iteration removes a whole claim and its orphan sources; aliases never change.
        for (var remaining = candidate.Items.Count; remaining >= 0; remaining--)
        {
            var measured = measureCharacters(candidate);
            if (measured <= maximum) return candidate with { WireCharacters = measured };

            if (candidate.Items.Count == 0) break;
            var dropped = candidate.Items[^1];
            if (manifestIds.Add(dropped.Id))
            {
                var src = dropped.SourceIds
                    .Select(id => sourceById.TryGetValue(id, out var found) ? found : null)
                    .FirstOrDefault(static s => s is not null);
                manifest.Insert(0, new ContextOverflowEntry(
                    dropped.Id,
                    src?.Kind ?? dropped.Kind,
                    src?.Title ?? dropped.Id,
                    src?.RecordId,
                    dropped.Relevance,
                    ContextPackTrimmer.EstimateTokens(dropped.Text.Length)));
            }

            var items = candidate.Items.Take(Math.Max(0, candidate.Items.Count - 1)).ToArray();
            var used = items.SelectMany(i => i.SourceIds).ToHashSet(StringComparer.Ordinal);
            candidate = candidate with
            {
                Items = items,
                Sources = candidate.Sources.Where(s => used.Contains(s.Id)).ToArray(),
                OverflowManifest = manifest.ToArray(),
                EstimatedTokens = (int)Math.Ceiling(items.Sum(i => i.Text.Length) / 4d),
                Coverage = candidate.Coverage with
                {
                    Status = "partial",
                    StopReason = "wire-budget-exhausted",
                    SupportsAbsence = false,
                    Gaps = candidate.Coverage.Gaps.Append("wire-budget-exhausted").Distinct(StringComparer.Ordinal).ToArray()
                }
            };

            // If adding the manifest pushed us over while items remain, trim manifest entries before dropping more evidence.
            while (candidate.OverflowManifest.Count > 0 && candidate.Items.Count > 0 && measureCharacters(candidate) > maximum)
            {
                manifest.RemoveAt(manifest.Count - 1);
                candidate = candidate with { OverflowManifest = manifest.ToArray() };
            }
        }
        candidate = candidate with
        {
            Plan = null,
            Items = [],
            Sources = [],
            OverflowManifest = [],
            EstimatedTokens = 0,
            Coverage = new() { Status = "insufficient-budget", StopReason = "wire-budget-exhausted", Gaps = ["wire-budget-exhausted"] }
        };
        var minimal = measureCharacters(candidate);
        if (minimal > maximum) throw new InvalidOperationException("wire-budget-too-small");
        return candidate with { WireCharacters = minimal };
    }
}
