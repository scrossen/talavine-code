using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Context;

namespace SwarmCore.Knowledge;

/// <summary>
/// Shared ranking, aboutness gating, detail retention, group/thread diversification,
/// and item/source budget trimming for <see cref="ContextPackEngine"/>.
/// </summary>
public static class ContextPackTrimmer
{
    public const string ThreadTagPrefix = "thread:";
    public const string GroupTagPrefix = "group:";
    public const string LaneTagPrefix = "lane:";
    public const double DefaultLaneDiversificationMinRelevance = 0.35;

    public static readonly IReadOnlyList<string> DefaultGroupTagPrefixes = [ThreadTagPrefix, GroupTagPrefix];

    public static int EstimateTokens(int charCount)
        => Math.Max(1, charCount / 4);

    /// <summary>
    /// Ranks, gates, diversifies, and trims candidate items to <paramref name="maxTokens"/>
    /// using one unified aboutness score (discriminative terms + whole proper nouns, boosted
    /// when matching the item's subject line).
    /// </summary>
    public static List<ContextItem> TrimToBudget(
        IReadOnlyList<ContextItem> items,
        int maxTokens,
        string query,
        DateTimeOffset now,
        bool enforceDiscriminativeTopicGate = true,
        Action<string>? trace = null,
        Func<string, bool>? isSuppressedTerm = null,
        IReadOnlyList<string>? groupTagPrefixes = null,
        ContextTermFrequencies? termFrequencies = null,
        IReadOnlyList<ContextSource>? sources = null,
        string? laneTagPrefix = null,
        bool enableRelevanceOtsu = false,
        List<ContextItem>? budgetDropped = null)
    {
        if (items.Count == 0) return [];

        var sourceById = sources is { Count: > 0 }
            ? sources
                .Where(static s => !string.IsNullOrWhiteSpace(s.Id))
                .GroupBy(static s => s.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase)
            : null;

        string GroundingText(ContextItem item)
        {
            if (sourceById is null || item.SourceIds.Count == 0)
            {
                return item.Text;
            }

            var extra = string.Join(
                " ",
                item.SourceIds
                    .Select(id => sourceById.TryGetValue(id, out var src)
                        ? $"{src.Title} {src.Excerpt}"
                        : string.Empty)
                    .Where(static s => !string.IsNullOrWhiteSpace(s)));
            return string.IsNullOrWhiteSpace(extra) ? item.Text : $"{item.Text} {extra}";
        }

        string? ItemSubjectOrTitle(ContextItem item)
        {
            var subject = ContextQueryAnalyzer.ExtractSubjectFromItemText(item.Text);
            if (!string.IsNullOrWhiteSpace(subject) || sourceById is null || item.SourceIds.Count == 0)
            {
                return subject;
            }

            foreach (var id in item.SourceIds)
            {
                if (sourceById.TryGetValue(id, out var src) && !string.IsNullOrWhiteSpace(src.Title))
                {
                    return src.Title;
                }
            }

            return null;
        }

        bool MatchesQuotedPhraseInSubjectOrTitle(ContextItem item, IReadOnlyList<string> quotedPhrases)
        {
            if (quotedPhrases.Count == 0) return false;
            var subjectOrTitle = ItemSubjectOrTitle(item);
            return !string.IsNullOrWhiteSpace(subjectOrTitle)
                   && ContextQueryAnalyzer.MatchesAnyQuotedPhrase(subjectOrTitle, quotedPhrases);
        }

        var budget = Math.Max(maxTokens, 200);
        var isEvidenceRequest = ContextQueryAnalyzer.ShouldExpandThreadEvidence(query);
        var anchors = ContextQueryAnalyzer.ExtractStrictAnchors(query, isSuppressedTerm);
        var initialQuerySpecificTerms = ContextQueryAnalyzer.BuildSpecificEvidenceTerms(query, [], isSuppressedTerm);
        var initialQueryTopicTerms = ContextQueryAnalyzer.BuildQueryTopicTerms(query, isSuppressedTerm);
        var initialEvidenceTerms = ContextQueryAnalyzer.BuildEvidenceTermSet(query);

        // Strict anchor satisfaction:
        // 1) Whenever the query specifies a substantive quoted phrase/title, BOTH the
        //    trimmer and auditor require at least one item to match the quoted phrase.
        //    For quoted-only lookups, gate out non-matching items (preserving thread siblings).
        // 2) Otherwise, when the query specifies a code-like identifier or mid-sentence
        //    proper-noun anchor and ZERO items match any anchor (or distinctive phrase),
        //    fail closed to empty rather than fabricating off-topic evidence.
        if (enforceDiscriminativeTopicGate && anchors.QuotedPhrases.Count > 0)
        {
            var anyQuotedMatch = items.Any(item =>
                ContextQueryAnalyzer.MatchesAnyQuotedPhrase(GroundingText(item), anchors.QuotedPhrases));
            if (!anyQuotedMatch)
            {
                trace?.Invoke($"trim quoted-phrase gate: {items.Count} -> 0 (no item matched required quoted phrase)");
                return [];
            }

            if (anchors.HasQuotedOnlyAnchors)
            {
                items = items
                    .Where(item => ContextQueryAnalyzer.MatchesAnyQuotedPhrase(GroundingText(item), anchors.QuotedPhrases)
                                   || item.Tags.Any(static t => t.Equals("thread-sibling", StringComparison.OrdinalIgnoreCase)
                                                                || t.Equals("conversation-sibling", StringComparison.OrdinalIgnoreCase)))
                    .ToArray();
                trace?.Invoke($"trim quoted-phrase gate: kept {items.Count} item(s) matching exact quoted phrase");
                if (items.Count == 0) return [];
            }
        }
        else if (enforceDiscriminativeTopicGate && anchors.HasStrictNamedAnchors)
        {
            var anyAnchorMatch = items.Any(item =>
            {
                var grounding = GroundingText(item);
                return ContextQueryAnalyzer.MatchesStrictAnchor(grounding, anchors, isSuppressedTerm)
                       || ContextQueryAnalyzer.MatchesAnyDistinctivePhrase(grounding, anchors.DistinctivePhrases);
            });
            if (!anyAnchorMatch)
            {
                trace?.Invoke($"trim strict-anchor gate: {items.Count} -> 0 (no item matched required query anchors)");
                return [];
            }
        }

        var discriminativeQueryTerms = ContextQueryAnalyzer.BuildDiscriminativeQueryTerms(items, initialQueryTopicTerms);
        var applyDiscriminativeTopicGate = enforceDiscriminativeTopicGate
                                           && discriminativeQueryTerms.Count >= (isEvidenceRequest ? 2 : 1);
        var minimumDiscriminativeOverlap = discriminativeQueryTerms.Count >= 3
                                           && items.Any(item => ContextQueryAnalyzer.CountSpecificTermOverlap(item.Text, discriminativeQueryTerms) >= 2)
            ? 2
            : 1;

        var anchorTerms = discriminativeQueryTerms
            .Concat(anchors.ProperNounPhrases.Where(static phrase => phrase.Length >= 4))
            .Concat(anchors.CodeIdentifiers)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var hasCorpusIdf = termFrequencies?.HasCorpus == true;
        var averageTopicIdf = hasCorpusIdf && initialQueryTopicTerms.Count > 0
            ? initialQueryTopicTerms.Average(term => termFrequencies!.InverseDocumentFrequency(term))
            : 1.0;
        if (averageTopicIdf <= 0) averageTopicIdf = 1.0;

        double AboutnessScore(ContextItem item)
        {
            var score = 0.0;
            var subjectOrTitle = ItemSubjectOrTitle(item);
            if (MatchesQuotedPhraseInSubjectOrTitle(item, anchors.QuotedPhrases))
            {
                score += 12.0;
            }
            else if (ContextQueryAnalyzer.MatchesAnyQuotedPhrase(GroundingText(item), anchors.QuotedPhrases))
            {
                score += 8.0;
            }

            if (ContextQueryAnalyzer.MatchesStrictAnchor(GroundingText(item), anchors, isSuppressedTerm))
            {
                score += 4.0;
                if (!string.IsNullOrWhiteSpace(subjectOrTitle)
                    && ContextQueryAnalyzer.MatchesStrictAnchor(subjectOrTitle, anchors, isSuppressedTerm))
                {
                    score += 3.0;
                }
            }

            if (ContextQueryAnalyzer.MatchesAnyDistinctivePhrase(item.Text, anchors.DistinctivePhrases))
            {
                score += 2.5;
            }

            if (hasCorpusIdf && initialQueryTopicTerms.Count > 0)
            {
                foreach (var term in anchorTerms)
                {
                    var normalizedWeight = termFrequencies!.InverseDocumentFrequency(term) / averageTopicIdf;
                    if (MatchesTermOrCompoundIdentifier(item.Text, term))
                    {
                        score += normalizedWeight;
                    }

                    if (!string.IsNullOrWhiteSpace(subjectOrTitle)
                        && MatchesTermOrCompoundIdentifier(subjectOrTitle, term))
                    {
                        score += normalizedWeight;
                    }
                }
            }
            else
            {
                score += CountTermOrCompoundOverlap(item.Text, anchorTerms)
                         + (!string.IsNullOrWhiteSpace(subjectOrTitle)
                             ? CountTermOrCompoundOverlap(subjectOrTitle, anchorTerms)
                             : 0);
            }

            return score;
        }

        int AboutnessOverlap(ContextItem item)
        {
            var subjectOrTitle = ItemSubjectOrTitle(item);
            return CountTermOrCompoundOverlap(item.Text, anchorTerms)
                   + (!string.IsNullOrWhiteSpace(subjectOrTitle)
                       ? CountTermOrCompoundOverlap(subjectOrTitle, anchorTerms)
                       : 0);
        }

        bool PassesUnanchoredIdfCoherence(ContextItem item)
        {
            if (!enforceDiscriminativeTopicGate || anchors.HasStrictNamedAnchors || initialQueryTopicTerms.Count < 3)
            {
                return true;
            }

            // Corpus frequencies come from the Messages FTS5 index; do not penalize
            // non-message items (Notes, Documents, ContextFacts, Matters, CRM) using
            // email-only vocabulary statistics.
            if (!item.Kind.Equals("message-evidence", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (ContextQueryAnalyzer.MatchesAnyDistinctivePhrase(item.Text, anchors.DistinctivePhrases))
            {
                return true;
            }

            if (initialEvidenceTerms.Count > 0
                && ContextQueryAnalyzer.CountEvidenceTermOverlap(GroundingText(item), initialEvidenceTerms) >= 2)
            {
                return true;
            }

            if (hasCorpusIdf)
            {
                var coverage = ContextQueryAnalyzer.ComputeIdfCoverage(item.Text, initialQueryTopicTerms, termFrequencies);
                // Require either meaningful IDF mass (>= 48%) across at least two topic terms,
                // or a single genuinely rare corpus term carrying >= 60% of the query's IDF weight.
                return (coverage.MatchedCount >= 2 && coverage.CoverageRatio >= 0.48)
                       || (coverage.MatchedCount == 1 && coverage.CoverageRatio >= 0.60);
            }

            // Corpus-free fallback for broad multi-term unanchored queries (e.g., general
            // knowledge questions hitting two incidental words out of 5+ content terms):
            // reject low-overlap message-evidence items.
            if (initialQueryTopicTerms.Count >= 5)
            {
                var coverage = ContextQueryAnalyzer.ComputeIdfCoverage(item.Text, initialQueryTopicTerms, null);
                if (coverage.CoverageRatio < 0.50)
                {
                    return false;
                }
            }

            return true;
        }

        var rankedItems = applyDiscriminativeTopicGate
            ? items.Where(item =>
                (ContextQueryAnalyzer.MatchesAnyQuotedPhrase(GroundingText(item), anchors.QuotedPhrases)
                 || AboutnessOverlap(item) >= minimumDiscriminativeOverlap)
                && PassesUnanchoredIdfCoherence(item)).ToArray()
            : items.Where(PassesUnanchoredIdfCoherence).ToArray();
        trace?.Invoke($"trim gate: {items.Count} -> {rankedItems.Length} (min overlap {minimumDiscriminativeOverlap}, terms {discriminativeQueryTerms.Count}, corpusIdf={hasCorpusIdf})");

        var ordered = rankedItems
            .OrderByDescending(i => MatchesQuotedPhraseInSubjectOrTitle(i, anchors.QuotedPhrases))
            .ThenByDescending(i => ContextQueryAnalyzer.MatchesAnyQuotedPhrase(GroundingText(i), anchors.QuotedPhrases))
            .ThenByDescending(AboutnessScore)
            .ThenByDescending(i => ContextItemQueryFitScore(
                i,
                initialQuerySpecificTerms,
                initialQueryTopicTerms,
                initialEvidenceTerms))
            .ThenByDescending(i => i.Relevance)
            .ThenByDescending(i => i.Confidence)
            .ThenByDescending(i => i.IsActionable)
            .ThenByDescending(i => i.ObservedAt)
            .ThenBy(i => i.Id, StringComparer.Ordinal)
            .ToArray();

        if (isEvidenceRequest)
        {
            var querySpecificTerms = ContextQueryAnalyzer.BuildSpecificEvidenceTerms(query, [], isSuppressedTerm);
            var queryTopicTerms = ContextQueryAnalyzer.BuildQueryTopicTerms(query, isSuppressedTerm);
            var supportSeedItems = ordered
                .Where(i => i.Kind.Equals("message-evidence", StringComparison.OrdinalIgnoreCase)
                            && !i.Tags.Any(tag => tag.Equals("source-detail", StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            if (queryTopicTerms.Count > 0)
            {
                var topicalSeedItems = supportSeedItems
                    .Where(i => ContextQueryAnalyzer.CountSpecificTermOverlap(i.Text, queryTopicTerms) > 0
                                || ContextQueryAnalyzer.CountSpecificTermOverlap(i.Text, querySpecificTerms) > 0)
                    .ToArray();
                if (topicalSeedItems.Length > 0)
                {
                    supportSeedItems = topicalSeedItems;
                }
            }

            var supportingSpecificTerms = ContextQueryAnalyzer.BuildSupportingSpecificEvidenceTerms(
                supportSeedItems.Take(8).Select(static i => i.Text),
                isSuppressedTerm);
            var evidenceTerms = ContextQueryAnalyzer.BuildEvidenceTermSet(query);
            var dateRange = ContextQueryAnalyzer.TryInferMonthRange(query, now);
            var detailItems = rankedItems
                .Where(IsSourceDetailContextItem)
                .Select(i => (
                    Item: i,
                    AnchorOverlap: ContextQueryAnalyzer.CountSpecificTermOverlap(i.Text, discriminativeQueryTerms),
                    Score: SourceDetailRetentionScore(i, querySpecificTerms, queryTopicTerms, supportingSpecificTerms, evidenceTerms, dateRange)))
                .Where(i => i.Score >= 0.28 || ContextQueryAnalyzer.SubjectTermOverlap(i.Item.Text, discriminativeQueryTerms) >= 2)
                .OrderByDescending(i => i.AnchorOverlap
                                        + ContextQueryAnalyzer.SubjectTermOverlap(i.Item.Text, discriminativeQueryTerms)
                                        + ContextQueryAnalyzer.SubjectTermOverlap(i.Item.Text, queryTopicTerms))
                .ThenByDescending(i => i.Score)
                .ThenByDescending(i => i.Item.Relevance)
                .ThenByDescending(i => i.Item.ObservedAt)
                .ThenBy(i => i.Item.Id, StringComparer.Ordinal)
                .Select(i => i.Item)
                .Take(24)
                .ToArray();

            var retainedDetailIds = detailItems
                .Select(static i => i.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var filteredOrdered = ordered
                .Where(i => !IsSourceDetailContextItem(i) || retainedDetailIds.Contains(i.Id))
                .ToArray();
            trace?.Invoke($"trim detail retention: {ordered.Length} -> {filteredOrdered.Length} (detail kept {detailItems.Length})");
            foreach (var droppedDetail in ordered.Where(i => IsSourceDetailContextItem(i) && !retainedDetailIds.Contains(i.Id)))
            {
                trace?.Invoke($"trim detail dropped {droppedDetail.Id}");
            }

            var anchorItems = filteredOrdered
                .Where(static i => !IsSourceDetailContextItem(i))
                .OrderByDescending(i => ContextQueryAnalyzer.CountSpecificTermOverlap(i.Text, discriminativeQueryTerms))
                .ThenBy(i => i.Id, StringComparer.Ordinal)
                .Take(2)
                .ToArray();
            var leadingSeedItems = filteredOrdered
                .Where(static i => i.Kind.Equals("message-evidence", StringComparison.OrdinalIgnoreCase)
                                   && !ContextQueryAnalyzer.LooksLikeQuotedThreadAggregate(i.Text))
                .Take(3)
                .ToArray();
            var qualitativeComparisonItems = filteredOrdered
                .Where(i => IsQualitativeComparisonEvidence(i, query))
                .OrderByDescending(i => QualitativeComparisonEvidenceScore(i.Text))
                .ThenByDescending(i => i.Relevance)
                .ThenByDescending(i => i.ObservedAt)
                .ThenBy(i => i.Id, StringComparer.Ordinal)
                .Take(4)
                .ToArray();

            ordered = leadingSeedItems
                .Concat(qualitativeComparisonItems)
                .Concat(detailItems)
                .Concat(anchorItems)
                .Concat(filteredOrdered)
                .DistinctBy(i => i.Id)
                .ToArray();
        }

        if (enableRelevanceOtsu && ordered.Length >= 4)
        {
            // Group by lane tag (when present) so each retrieval lane's score distribution is
            // thresholded independently — a high-scoring chat title never suppresses the #1
            // genuine hit from markdown, skills, or the symbol graph.
            string ResolveLaneKey(ContextItem item)
            {
                if (!string.IsNullOrWhiteSpace(laneTagPrefix))
                {
                    var tag = item.Tags.FirstOrDefault(t => t.StartsWith(laneTagPrefix, StringComparison.OrdinalIgnoreCase));
                    if (tag is not null) return tag;
                }
                return item.Kind;
            }

            var keepIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in ordered.GroupBy(ResolveLaneKey, StringComparer.OrdinalIgnoreCase))
            {
                var laneItems = group.ToArray();
                if (laneItems.Length < 4)
                {
                    foreach (var item in laneItems) keepIds.Add(item.Id);
                    continue;
                }

                var signals = laneItems
                    .Select(i => AboutnessScore(i) + Math.Max(0.0, i.Relevance))
                    .ToArray();
                var distinct = signals.Distinct().OrderBy(static s => s).ToArray();
                if (distinct.Length < 3 || distinct[^1] <= distinct[0] * 1.5)
                {
                    foreach (var item in laneItems) keepIds.Add(item.Id);
                    continue;
                }

                var otsuThreshold = ComputeOtsuThreshold(signals);
                for (var idx = 0; idx < laneItems.Length; idx++)
                {
                    var item = laneItems[idx];
                    var pinned = idx == 0
                        || item.Kind.Equals("coding-working-set", StringComparison.OrdinalIgnoreCase)
                        || item.Tags.Any(static t => t.Equals("exact-phrase-match", StringComparison.OrdinalIgnoreCase));
                    if (pinned || signals[idx] >= otsuThreshold)
                        keepIds.Add(item.Id);
                }
            }

            if (keepIds.Count > 0 && keepIds.Count < ordered.Length)
            {
                trace?.Invoke($"trim per-lane relevance-otsu: {ordered.Length} -> {keepIds.Count}");
                ordered = ordered.Where(i => keepIds.Contains(i.Id)).ToArray();
            }
        }

        ordered = DiversifyGroups(ordered, groupTagPrefixes ?? DefaultGroupTagPrefixes);
        if (!string.IsNullOrWhiteSpace(laneTagPrefix))
        {
            ordered = DiversifyLanes(ordered, laneTagPrefix);
            trace?.Invoke($"trim lane diversification ({laneTagPrefix}): {ordered.Length} item(s)");
        }

        var kept = new List<ContextItem>();
        var chars = 0;
        foreach (var item in ordered)
        {
            var next = chars + item.Text.Length;
            if (EstimateTokens(next) > budget)
            {
                budgetDropped?.Add(item);
                continue;
            }

            kept.Add(item);
            chars = next;
        }

        return kept;
    }

    /// <summary>
    /// Parameter-free Otsu (1979) 1D variance-maximizing threshold separating high-signal candidates
    /// from low-relevance tail noise without an arbitrary item-count cap.
    /// </summary>
    internal static double ComputeOtsuThreshold(IReadOnlyList<double> scores)
    {
        if (scores.Count == 0) return double.PositiveInfinity;
        var distinct = scores.Distinct().OrderBy(static s => s).ToArray();
        if (distinct.Length <= 1) return distinct[0];

        var n = (double)scores.Count;
        var bestVar = -1.0;
        var bestT = distinct[1];
        for (var i = 1; i < distinct.Length; i++)
        {
            var t = distinct[i];
            var lc = 0;
            var ls = 0.0;
            var hc = 0;
            var hs = 0.0;
            foreach (var s in scores)
            {
                if (s < t) { lc++; ls += s; }
                else { hc++; hs += s; }
            }
            if (lc == 0 || hc == 0) continue;
            var diff = (ls / lc) - (hs / hc);
            var v = (lc / n) * (hc / n) * diff * diff;
            if (v > bestVar)
            {
                bestVar = v;
                bestT = t;
            }
        }
        return bestT;
    }

    /// <summary>
    /// Enforces <see cref="ContextPolicy.MaxSources"/> greedily in rank order, dropping any item
    /// whose newly introduced source IDs would push the admitted source count over the cap.
    /// </summary>
    public static List<ContextItem> EnforceSourceCap(
        IReadOnlyList<ContextItem> items,
        int maxSources,
        List<ContextItem>? dropped = null)
    {
        var admittedSources = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<ContextItem>(items.Count);
        foreach (var item in items)
        {
            var additional = item.SourceIds
                .Where(id => !admittedSources.Contains(id))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (admittedSources.Count + additional.Length > maxSources)
            {
                dropped?.Add(item);
                continue;
            }
            admittedSources.UnionWith(additional);
            kept.Add(item);
        }
        return kept;
    }

    /// <summary>
    /// Round-robin across reply threads (<c>thread:</c> tags).
    /// </summary>
    public static ContextItem[] DiversifyThreads(IReadOnlyList<ContextItem> ordered)
        => DiversifyGroups(ordered, [ThreadTagPrefix]);

    /// <summary>
    /// Round-robin across source groups (reply threads, files, tickets, artifacts): every
    /// group's best-ranked item comes before any group's second item, second before any third,
    /// with rank order preserved inside each round. Ungrouped items stay in round zero. A pack
    /// containing only a single group is returned unchanged.
    /// </summary>
    public static ContextItem[] DiversifyGroups(
        IReadOnlyList<ContextItem> ordered,
        IReadOnlyList<string>? tagPrefixes = null)
    {
        if (ordered.Count == 0) return [];
        var prefixes = tagPrefixes is { Count: > 0 } ? tagPrefixes : DefaultGroupTagPrefixes;
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        return ordered
            .Select((item, position) =>
            {
                string? groupKey = null;
                foreach (var tag in item.Tags)
                {
                    foreach (var prefix in prefixes)
                    {
                        if (tag.StartsWith(prefix, StringComparison.Ordinal))
                        {
                            groupKey = tag;
                            break;
                        }
                    }

                    if (groupKey is not null) break;
                }

                var round = 0;
                if (groupKey is not null)
                {
                    round = seen.GetValueOrDefault(groupKey);
                    seen[groupKey] = round + 1;
                }

                return (Item: item, Round: round, Position: position);
            })
            .ToArray()
            .OrderBy(static entry => entry.Round)
            .ThenBy(static entry => entry.Position)
            .Select(static entry => entry.Item)
            .ToArray();
    }

    /// <summary>
    /// Round-robin across retrieval lanes (e.g., <c>lane:markdown</c>, <c>lane:skills</c>,
    /// <c>lane:chats</c>, <c>lane:workspace-files</c>) so one high-volume lane cannot crowd out
    /// distinct evidence lanes under <see cref="EnforceSourceCap"/> or token limits.
    /// Preserves intra-lane order (including prior <see cref="DiversifyGroups"/> ordering),
    /// orders lanes by their strongest eligible item's original rank, and leaves items below
    /// <paramref name="minPromotionRelevance"/> in their original tail order after the
    /// round-robin waves so weak noise cannot jump ahead of strong hits.
    /// Returns <paramref name="ordered"/> unchanged when fewer than two distinct lane tags
    /// matching <paramref name="laneTagPrefix"/> are present.
    /// </summary>
    public static ContextItem[] DiversifyLanes(
        IReadOnlyList<ContextItem> ordered,
        string laneTagPrefix,
        double minPromotionRelevance = DefaultLaneDiversificationMinRelevance)
    {
        if (ordered.Count <= 1 || string.IsNullOrWhiteSpace(laneTagPrefix))
        {
            return [.. ordered];
        }

        var distinctMatchedLanes = new HashSet<string>(StringComparer.Ordinal);
        var laneKeys = new string[ordered.Count];
        for (var i = 0; i < ordered.Count; i++)
        {
            var laneKey = string.Empty;
            foreach (var tag in ordered[i].Tags)
            {
                if (tag.Length > laneTagPrefix.Length
                    && tag.StartsWith(laneTagPrefix, StringComparison.Ordinal))
                {
                    laneKey = tag;
                    distinctMatchedLanes.Add(tag);
                    break;
                }
            }

            laneKeys[i] = laneKey;
        }

        if (distinctMatchedLanes.Count < 2)
        {
            return [.. ordered];
        }

        var laneOrder = new List<string>();
        var buckets = new Dictionary<string, List<ContextItem>>(StringComparer.Ordinal);
        var tail = new List<ContextItem>();

        for (var i = 0; i < ordered.Count; i++)
        {
            var item = ordered[i];
            if (item.Relevance < minPromotionRelevance)
            {
                tail.Add(item);
                continue;
            }

            var key = laneKeys[i];
            if (!buckets.TryGetValue(key, out var bucket))
            {
                bucket = [];
                buckets[key] = bucket;
                laneOrder.Add(key);
            }

            bucket.Add(item);
        }

        if (laneOrder.Count < 2)
        {
            return [.. ordered];
        }

        var result = new List<ContextItem>(ordered.Count);
        var maxDepth = 0;
        foreach (var lane in laneOrder)
        {
            var count = buckets[lane].Count;
            if (count > maxDepth) maxDepth = count;
        }

        for (var round = 0; round < maxDepth; round++)
        {
            foreach (var lane in laneOrder)
            {
                var bucket = buckets[lane];
                if (round < bucket.Count)
                {
                    result.Add(bucket[round]);
                }
            }
        }

        result.AddRange(tail);
        return result.ToArray();
    }

    private static double ContextItemQueryFitScore(
        ContextItem item,
        IReadOnlySet<string> querySpecificTerms,
        IReadOnlySet<string> queryTopicTerms,
        IReadOnlySet<string> evidenceTerms)
    {
        if (querySpecificTerms.Count == 0 && queryTopicTerms.Count == 0 && evidenceTerms.Count == 0)
        {
            return 0;
        }

        var score = 0.0;
        score += Math.Min(0.54, ContextQueryAnalyzer.CountSpecificTermOverlap(item.Text, querySpecificTerms) * 0.18);
        score += Math.Min(0.72, ContextQueryAnalyzer.CountSpecificTermOverlap(item.Text, queryTopicTerms) * 0.24);
        score += Math.Min(0.54, ContextQueryAnalyzer.CountEvidenceTermOverlap(item.Text, evidenceTerms) * 0.18);
        if (item.SourceIds.Count > 0) score += 0.06;
        if (item.IsUserConfirmed) score += 0.04;
        return score;
    }

    private static bool IsSourceDetailContextItem(ContextItem item)
        => item.Kind.Equals("message-evidence", StringComparison.OrdinalIgnoreCase)
           && (ContextQueryAnalyzer.ContainsEvidenceDenseSignals(item.Text)
               || item.Tags.Any(tag => tag.Equals("source-detail", StringComparison.OrdinalIgnoreCase)));

    private static double SourceDetailRetentionScore(
        ContextItem item,
        IReadOnlySet<string> querySpecificTerms,
        IReadOnlySet<string> queryTopicTerms,
        IReadOnlySet<string> supportingSpecificTerms,
        IReadOnlySet<string> evidenceTerms,
        (DateTime Start, DateTime End)? dateRange)
    {
        var querySpecificOverlap = ContextQueryAnalyzer.CountSpecificTermOverlap(item.Text, querySpecificTerms);
        var queryTopicOverlap = ContextQueryAnalyzer.CountSpecificTermOverlap(item.Text, queryTopicTerms);
        var supportingSpecificOverlap = ContextQueryAnalyzer.CountSpecificTermOverlap(item.Text, supportingSpecificTerms);
        var evidenceOverlap = ContextQueryAnalyzer.CountEvidenceTermOverlap(item.Text, evidenceTerms);
        var detailSignalScore = ComputeEvidenceDetailSignalScore(item.Text);
        var isInDateRange = dateRange is not null
                            && item.ObservedAt is not null
                            && item.ObservedAt.Value.UtcDateTime >= dateRange.Value.Start
                            && item.ObservedAt.Value.UtcDateTime < dateRange.Value.End;
        var hasExpansionTag = HasSourceDetailExpansionTag(item);

        if (queryTopicTerms.Count > 0 && queryTopicOverlap == 0 && querySpecificOverlap == 0 && !isInDateRange && !hasExpansionTag)
            return 0;
        if (queryTopicTerms.Count > 0 && queryTopicOverlap == 0 && querySpecificOverlap == 0 && supportingSpecificOverlap == 0 && !isInDateRange)
            return 0;
        if (queryTopicTerms.Count > 0 && queryTopicOverlap == 0 && querySpecificOverlap == 0 && !isInDateRange
            && (supportingSpecificOverlap < 2 || evidenceOverlap < 2 || detailSignalScore < 0.18))
            return 0;
        if (queryTopicTerms.Count > 0 && queryTopicOverlap == 0 && querySpecificOverlap == 0 && evidenceOverlap < 2 && !isInDateRange)
            return 0;
        if (isInDateRange && queryTopicTerms.Count > 0 && queryTopicOverlap == 0 && querySpecificOverlap == 0 && supportingSpecificOverlap == 0 && evidenceOverlap < 2)
            return 0;
        if (querySpecificOverlap == 0 && supportingSpecificOverlap == 0 && evidenceOverlap < 2 && !isInDateRange)
            return 0;

        var score = Math.Min(0.44, querySpecificOverlap * 0.22)
                    + Math.Min(0.36, queryTopicOverlap * 0.18)
                    + Math.Min(0.30, supportingSpecificOverlap * 0.15)
                    + Math.Min(0.40, evidenceOverlap * 0.18);
        score += detailSignalScore;
        if (querySpecificOverlap == 0 && queryTopicOverlap == 0 && supportingSpecificOverlap == 0 && !isInDateRange)
            score *= 0.45;
        if (isInDateRange) score += 0.15;
        if (item.Tags.Any(tag => tag.Equals("lexical-supplement", StringComparison.OrdinalIgnoreCase))) score += 0.04;
        if (item.Tags.Any(tag => tag.Equals("keyword-supplement", StringComparison.OrdinalIgnoreCase))) score += 0.03;
        if (item.Tags.Any(tag => tag.Equals("subject-supplement", StringComparison.OrdinalIgnoreCase))) score += 0.10;
        if (item.Tags.Any(tag => tag.Equals("thread-sibling", StringComparison.OrdinalIgnoreCase))) score += 0.02;
        if (item.Tags.Any(tag => tag.Equals("conversation-sibling", StringComparison.OrdinalIgnoreCase))) score += 0.08;
        if (Regex.IsMatch(item.Text, @"\$\d[\d,]*(?:\.\d{2})?", RegexOptions.CultureInvariant)) score += 0.04;
        if (Regex.IsMatch(item.Text, @"\b[A-Z]{2,}[A-Z0-9]*-\d{2,}\b|\b\d{3,6}(?:-[A-Z0-9]{2,})+\b", RegexOptions.CultureInvariant)) score += 0.04;
        score += item.Relevance * 0.05;
        if (ContextQueryAnalyzer.LooksLikeQuotedThreadAggregate(item.Text)) score *= 0.55;
        return score;
    }

    private static bool HasSourceDetailExpansionTag(ContextItem item)
        => item.Tags.Any(tag =>
            tag.Equals("lexical-supplement", StringComparison.OrdinalIgnoreCase)
            || tag.Equals("keyword-supplement", StringComparison.OrdinalIgnoreCase)
            || tag.Equals("subject-supplement", StringComparison.OrdinalIgnoreCase)
            || tag.Equals("thread-sibling", StringComparison.OrdinalIgnoreCase)
            || tag.Equals("conversation-sibling", StringComparison.OrdinalIgnoreCase));

    private static double ComputeEvidenceDetailSignalScore(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;

        var score = 0.0;
        if (Regex.IsMatch(text, @"\$\d[\d,]*(?:\.\d{2})?", RegexOptions.CultureInvariant)) score += 0.08;
        if (Regex.IsMatch(text, @"\b\d+(?:\.\d+)?\s*(?:%|percent)\b|\bAPR\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) score += 0.10;
        if (Regex.IsMatch(text, @"\b(?:rate|financ(?:e|ing)|promo|term|months?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) score += 0.05;
        if (Regex.IsMatch(text, @"\b(?:expires?|ends?|good through|through|deadline|due|before|by)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) score += 0.06;
        if (Regex.IsMatch(text, @"\b(?:out-the-door|OTD|total|invoice|receipt|deposit|refund|payoff|trade|allowance|buyer'?s? order|charge|charged|paid)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) score += 0.08;
        if (Regex.IsMatch(text, @"\b(?:first|second|third|backup|fallback|worth|risk|urgent|recommend(?:ed|ation)?|chase|compare|dependable|better|best|worst|prefer(?:red)?|priority|prioritize|avoid)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) score += 0.12;
        if (Regex.IsMatch(text, @"\b(?:jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:t(?:ember)?)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)\s+\d{1,2}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) score += 0.04;
        return Math.Min(0.34, score);
    }

    private static bool IsQualitativeComparisonEvidence(ContextItem item, string query)
    {
        if (!item.Kind.Equals("message-evidence", StringComparison.OrdinalIgnoreCase)
            || !ShouldPreserveQualitativeComparisonEvidence(query)
            || ContextQueryAnalyzer.LooksLikeQuotedThreadAggregate(item.Text))
        {
            return false;
        }

        return QualitativeComparisonEvidenceScore(item.Text) >= 0.16;
    }

    private static bool ShouldPreserveQualitativeComparisonEvidence(string query)
        => ContextQueryAnalyzer.ContainsAny(
            query,
            "compare", "comparison", "decide", "which", "first", "priority", "prioritize",
            "chase", "option", "options", "offer", "offers", "deal", "deals", "choose", "choice");

    private static double QualitativeComparisonEvidenceScore(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;

        var score = 0.0;
        if (Regex.IsMatch(text, @"\b(?:first|second|third|backup|fallback|priority|prioritize)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) score += 0.14;
        if (Regex.IsMatch(text, @"\b(?:worth|risk|low(?:est)? risk|urgent|dependable|better|best|worst|avoid|not exciting)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) score += 0.12;
        if (Regex.IsMatch(text, @"\b(?:recommend(?:ed|ation)?|chase|compare|prefer(?:red)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) score += 0.10;
        if (Regex.IsMatch(text, @"\$\d[\d,]*(?:\.\d{2})?|\b\d+(?:\.\d+)?\s*(?:%|percent)\b|\b(?:APR|rate|financ(?:e|ing)|deposit|total|deadline|expires?|through)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) score += 0.08;
        return Math.Min(0.5, score);
    }

    private static int CountTermOrCompoundOverlap(string text, IReadOnlySet<string> terms)
    {
        if (terms.Count == 0 || string.IsNullOrWhiteSpace(text)) return 0;
        var count = 0;
        foreach (var term in terms)
        {
            if (MatchesTermOrCompoundIdentifier(text, term))
            {
                count++;
                if (count >= 3) return count;
            }
        }
        return count;
    }

    private static bool MatchesTermOrCompoundIdentifier(string text, string term)
    {
        if (ContextQueryAnalyzer.SpecificTermMatches(text, term))
            return true;

        // Compound code identifiers (PascalCase, camelCase, snake_case, dotted names)
        // such as "OAuthLoopbackListener" match prose discussing the same components
        // ("OAuth loopback listener") when at least two distinct >= 3-char components match.
        // Never used to bypass the strict quoted/literal anchor gate above.
        if (term.Length < 6 || term.Any(char.IsWhiteSpace))
            return false;

        var parts = SplitCompoundIdentifierParts(term);
        if (parts.Count < 2)
            return false;

        var matchedParts = 0;
        foreach (var part in parts)
        {
            if (ContextQueryAnalyzer.SpecificTermMatches(text, part) && ++matchedParts >= 2)
                return true;
        }
        return false;
    }

    private static List<string> SplitCompoundIdentifierParts(string term)
    {
        var parts = new List<string>();
        var start = 0;
        for (var i = 1; i < term.Length; i++)
        {
            var prev = term[i - 1];
            var cur = term[i];
            var next = i + 1 < term.Length ? term[i + 1] : '\0';
            var isDelimiter = cur is '_' or '.' or '-' or '/';
            var isCamelBoundary = !isDelimiter && char.IsUpper(cur)
                && (char.IsLower(prev) || (char.IsUpper(prev) && next != '\0' && char.IsLower(next)));
            if (!isDelimiter && !isCamelBoundary) continue;

            if (i > start)
                AddPart(term[start..i], parts);
            start = isDelimiter ? i + 1 : i;
        }
        if (start < term.Length)
            AddPart(term[start..], parts);

        return parts.Count < 2 ? [] : parts;

        static void AddPart(string raw, List<string> dst)
        {
            var cleaned = raw.Trim('_', '.', '-', '/');
            if (cleaned.Length >= 3
                && cleaned.Any(char.IsLetter)
                && !dst.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
            {
                dst.Add(cleaned);
            }
        }
    }
}
