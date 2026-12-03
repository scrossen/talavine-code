namespace SwarmCore.Knowledge;

/// <summary>
/// Shared retrieval fusion and round-robin multi-query admission primitives used across
/// Talavine, CRM, and Talavine Code retrieval lanes.
/// </summary>
public static class ContextRetrievalFusion
{
    public const int DefaultReciprocalRankK = 60;

    /// <summary>
    /// Combines ranked lexical and semantic candidate lists via Reciprocal Rank Fusion
    /// (<c>1 / (k + rank_lex) + 1 / (k + rank_sem)</c>), normalized to [0, 1] relative to
    /// the theoretical dual-rank-1 ceiling (<c>2 / (k + 1)</c>), and computes the blended
    /// relevance score <c>max(vectorScore, 0.5 * vectorScore + 0.5 * fusedScore)</c> so
    /// keyword-only hits receive a real position while semantic confidence gates still read
    /// the raw vector score.
    /// </summary>
    public static IReadOnlyList<FusedRetrievalCandidate<TItem>> FuseLexicalAndSemantic<TItem, TKey>(
        IReadOnlyList<(TKey Key, TItem Item, double Score)> lexicalHits,
        IReadOnlyList<(TKey Key, TItem Item, double Score)> semanticHits,
        IEqualityComparer<TKey>? comparer = null,
        int k = DefaultReciprocalRankK)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(lexicalHits);
        ArgumentNullException.ThrowIfNull(semanticHits);
        ArgumentOutOfRangeException.ThrowIfLessThan(k, 1);

        var cmp = comparer ?? EqualityComparer<TKey>.Default;
        var entries = new Dictionary<TKey, (TItem Item, double LexicalScore, double VectorScore, int? LexicalRank, int? SemanticRank)>(cmp);

        for (var i = 0; i < lexicalHits.Count; i++)
        {
            var (key, item, score) = lexicalHits[i];
            if (!entries.ContainsKey(key))
            {
                entries[key] = (item, Math.Clamp(score, 0, 1), 0d, i + 1, null);
            }
        }

        for (var i = 0; i < semanticHits.Count; i++)
        {
            var (key, item, score) = semanticHits[i];
            var clampedVector = Math.Clamp(score, 0, 1);
            if (entries.TryGetValue(key, out var existing))
            {
                if (existing.SemanticRank is null)
                {
                    entries[key] = (existing.Item, existing.LexicalScore, clampedVector, existing.LexicalRank, i + 1);
                }
            }
            else
            {
                entries[key] = (item, 0d, clampedVector, null, i + 1);
            }
        }

        var maxRrf = 2.0 / (k + 1.0);
        return entries
            .Select(kv =>
            {
                var e = kv.Value;
                var rawRrf = (e.LexicalRank is { } lr ? 1.0 / (k + lr) : 0.0)
                             + (e.SemanticRank is { } sr ? 1.0 / (k + sr) : 0.0);
                var normalizedRrf = Math.Clamp(rawRrf / maxRrf, 0.0, 1.0);
                var blended = BlendVectorAndFused(e.VectorScore, normalizedRrf);
                return new FusedRetrievalCandidate<TItem>(
                    e.Item,
                    e.LexicalScore,
                    e.VectorScore,
                    normalizedRrf,
                    blended,
                    e.LexicalRank,
                    e.SemanticRank);
            })
            .OrderByDescending(static c => c.BlendedRelevance)
            .ThenByDescending(static c => c.FusedRelevance)
            .ThenByDescending(static c => c.VectorScore)
            .ThenByDescending(static c => c.LexicalScore)
            .ThenBy(static c => c.LexicalRank ?? int.MaxValue)
            .ThenBy(static c => c.SemanticRank ?? int.MaxValue)
            .ToArray();
    }

    /// <summary>
    /// Computes <c>max(vectorScore, 0.5 * vectorScore + 0.5 * fusedScore)</c>, clamped to [0, 1].
    /// </summary>
    public static double BlendVectorAndFused(double vectorScore, double fusedScore)
    {
        var v = Math.Clamp(vectorScore, 0.0, 1.0);
        var f = Math.Clamp(fusedScore, 0.0, 1.0);
        return Math.Clamp(Math.Max(v, (0.5 * v) + (0.5 * f)), 0.0, 1.0);
    }

    /// <summary>
    /// Admits candidates round-robin across multiple query result sets: every primary query
    /// admits its best remaining eligible hit before any query admits a second hit, so a broad
    /// anchor cannot exhaust the lane cap before narrower anchors get a turn. Fallback queries
    /// run only when primary queries are exhausted, admitted zero candidates, and
    /// <paramref name="allowFallbackWhenPrimaryEmpty"/> is true.
    /// </summary>
    public static async Task<int> AdmitRoundRobinAsync<TQuery, THit>(
        IReadOnlyList<RoundRobinQueryBatch<TQuery, THit>> batches,
        int laneCap,
        bool allowFallbackWhenPrimaryEmpty,
        Func<TQuery, THit, bool, CancellationToken, Task<bool>> tryAdmitAsync,
        Func<int, bool>? shouldStop = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(batches);
        ArgumentNullException.ThrowIfNull(tryAdmitAsync);
        if (batches.Count == 0 || laneCap <= 0)
        {
            return 0;
        }

        var admittedCount = 0;
        var cursors = new int[batches.Count];
        var primariesExhausted = false;
        var progressed = true;

        while (progressed)
        {
            ct.ThrowIfCancellationRequested();
            progressed = false;

            for (var batchIndex = 0; batchIndex < batches.Count; batchIndex++)
            {
                var batch = batches[batchIndex];
                if (batch.IsFallback && !primariesExhausted)
                {
                    continue;
                }

                var admittedThisRound = false;
                while (!admittedThisRound && cursors[batchIndex] < batch.Hits.Count)
                {
                    ct.ThrowIfCancellationRequested();
                    var hit = batch.Hits[cursors[batchIndex]++];
                    progressed = true;

                    if (!await tryAdmitAsync(batch.Query, hit, batch.IsFallback, ct))
                    {
                        continue;
                    }

                    admittedCount++;
                    admittedThisRound = true;

                    if (shouldStop?.Invoke(admittedCount) == true || admittedCount >= laneCap)
                    {
                        return admittedCount;
                    }
                }
            }

            if (!progressed && !primariesExhausted)
            {
                if (admittedCount > 0 || !allowFallbackWhenPrimaryEmpty)
                {
                    return admittedCount;
                }

                primariesExhausted = true;
                progressed = true;
            }
        }

        return admittedCount;
    }
}

public sealed record FusedRetrievalCandidate<TItem>(
    TItem Item,
    double LexicalScore,
    double VectorScore,
    double FusedRelevance,
    double BlendedRelevance,
    int? LexicalRank,
    int? SemanticRank);

public sealed record RoundRobinQueryBatch<TQuery, THit>(
    TQuery Query,
    IReadOnlyList<THit> Hits,
    bool IsFallback = false);
