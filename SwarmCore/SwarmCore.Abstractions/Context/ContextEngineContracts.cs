namespace SwarmCore.Abstractions.Context;

/// <summary>
/// Shared, host-neutral context engine contract. Consumers ask this service for a
/// source-backed <see cref="ContextPack"/> rather than assembling prompt context directly.
/// </summary>
public interface IContextPackEngine
{
    Task<ContextPack> BuildContextPackAsync(
        ContextPackRequest request,
        CancellationToken ct = default);
}

/// <summary>
/// Audits a built <see cref="ContextPack"/> for structural integrity, source grounding,
/// off-topic noise, and budget saturation.
/// </summary>
public interface IContextPackAuditService
{
    ContextPackAuditResult Audit(ContextPackRequest request, ContextPack pack);

    ContextPackAuditResult Audit(
        ContextPackRequest request,
        ContextPack pack,
        ContextTermFrequencies? termFrequencies)
        => Audit(request, pack);
}

/// <summary>
/// Repairs an audited <see cref="ContextPack"/> when audit findings indicate removable,
/// demotable, or re-orderable evidence issues.
/// </summary>
public interface IContextPackRepairService
{
    Task<ContextPack> RepairAsync(
        ContextPackRequest request,
        ContextPack pack,
        ContextPackAuditResult audit,
        CancellationToken ct = default);
}

/// <summary>
/// One retrieval lane plugged into the shared context engine. Lanes execute concurrently
/// within the same <see cref="Phase"/> and their outputs are merged in deterministic
/// <see cref="Order"/> so parallel execution produces byte-identical packs to sequential builds.
/// </summary>
public interface IContextRetrievalLane
{
    /// <summary>Stable lane name recorded in <see cref="ContextCoverage.Attempts"/>.</summary>
    string Name { get; }

    /// <summary>
    /// Execution phase (1-based). Phase 1 lanes run concurrently with empty seeds; Phase 2+
    /// lanes receive a read-only snapshot of earlier phases' items and sources.
    /// </summary>
    int Phase { get; }

    /// <summary>Deterministic merge order within the phase.</summary>
    int Order { get; }

    /// <summary>
    /// Collects candidate items and sources into <paramref name="context"/>. Implementations
    /// must write only to <see cref="ContextLaneExecutionContext.Items"/> and
    /// <see cref="ContextLaneExecutionContext.Sources"/> and honor <paramref name="ct"/>.
    /// </summary>
    Task CollectAsync(ContextLaneExecutionContext context, CancellationToken ct = default);
}

/// <summary>
/// Per-lane isolated execution state passed to each <see cref="IContextRetrievalLane"/>.
/// </summary>
public sealed class ContextLaneExecutionContext
{
    public ContextLaneExecutionContext(
        ContextPackRequest request,
        ContextQueryPlan plan,
        DateTimeOffset now,
        IReadOnlyList<ContextItem> seedItems,
        IReadOnlyList<ContextSource> seedSources,
        List<ContextItem> items,
        List<ContextSource> sources,
        Action<string> recordFailure,
        Action<int> recordExpansionRound,
        ContextTermFrequencies? termFrequencies = null)
    {
        Request = request;
        Plan = plan;
        Now = now;
        SeedItems = seedItems;
        SeedSources = seedSources;
        Items = items;
        Sources = sources;
        _recordFailure = recordFailure;
        _recordExpansionRound = recordExpansionRound;
        TermFrequencies = termFrequencies;
    }

    private readonly Action<string> _recordFailure;
    private readonly Action<int> _recordExpansionRound;

    public ContextPackRequest Request { get; }
    public ContextQueryPlan Plan { get; }
    public DateTimeOffset Now { get; }
    public ContextTermFrequencies? TermFrequencies { get; }

    /// <summary>Read-only snapshot of items produced by earlier phases.</summary>
    public IReadOnlyList<ContextItem> SeedItems { get; }

    /// <summary>Read-only snapshot of sources produced by earlier phases.</summary>
    public IReadOnlyList<ContextSource> SeedSources { get; }

    /// <summary>
    /// Lane-local item bucket initialized with <see cref="SeedItems"/> so dependent lanes
    /// can inspect earlier evidence while writing new candidates cleanly.
    /// </summary>
    public List<ContextItem> Items { get; }

    /// <summary>
    /// Lane-local source bucket initialized with <see cref="SeedSources"/>.
    /// </summary>
    public List<ContextSource> Sources { get; }

    /// <summary>Records a non-fatal lane degradation reason (for example, "unavailable", "timed-out", or "failed").</summary>
    public void RecordFailure(string reason) => _recordFailure(reason);

    /// <summary>Records the highest expansion round reached by this lane (0 = initial, 1 = expanded).</summary>
    public void RecordExpansionRound(int round) => _recordExpansionRound(round);
}

/// <summary>
/// Host-supplied probe reporting freshness and indexing completeness of underlying collections
/// (mailboxes, tenant knowledge stores, code repositories) for coverage and gap accounting.
/// </summary>
public interface IContextCollectionFreshnessProvider
{
    Task<ContextCollectionFreshnessReport> GetFreshnessAsync(
        ContextPackRequest request,
        DateTimeOffset now,
        CancellationToken ct = default);
}

public sealed record ContextCollectionFreshnessReport(
    IReadOnlyList<ContextCollectionFreshness> Collections,
    IReadOnlyList<ContextLaneAttempt>? MetadataAttempts = null);

/// <summary>
/// Optional host hook executed once before Phase 1 lanes start (for example, warming
/// the active profile's owner identity snapshot for term suppression).
/// </summary>
public interface IContextEngineWarmup
{
    Task WarmAsync(ContextPackRequest request, CancellationToken ct = default);
}

/// <summary>
/// Host-supplied predicate identifying ubiquitous profile/workspace terms (such as the
/// profile owner's own name) that must not act as discriminative retrieval anchors.
/// </summary>
public interface IContextTermSuppressionPolicy
{
    bool IsSuppressedTerm(string term);
}

/// <summary>
/// Corpus-level document frequencies for query terms (for example, from SQLite FTS5
/// <c>fts5vocab</c>). Enables scale-invariant IDF weighting for retrieval admission,
/// aboutness gating, and deterministic auditing without brittle stop lists.
/// Distinguishes explicitly queried terms confirmed absent (<c>df == 0</c>) from
/// terms that were never queried (which receive a neutral fallback IDF weight).
/// </summary>
public sealed class ContextTermFrequencies
{
    public static ContextTermFrequencies Empty { get; } =
        new(0, new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase), isCompleteCorpus: false);

    private readonly Dictionary<string, long> _documentFrequencies;
    private readonly double _neutralFallbackIdf;

    public ContextTermFrequencies(
        long totalDocuments,
        IReadOnlyDictionary<string, long>? documentFrequencies = null,
        bool isCompleteCorpus = true)
    {
        TotalDocuments = Math.Max(0L, totalDocuments);
        IsCompleteCorpus = HasCorpus && isCompleteCorpus;
        _documentFrequencies = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (documentFrequencies is not null)
        {
            foreach (var (term, count) in documentFrequencies)
            {
                if (!string.IsNullOrWhiteSpace(term))
                {
                    _documentFrequencies[term.Trim()] = Math.Max(0L, count);
                }
            }
        }

        // Neutral IDF weight for terms not present in the queried vocabulary
        // (geometric mid-point df ≈ sqrt(N)), so unqueried domain/stemmed terms
        // NEVER get inflated to maximal df == 0 weight.
        _neutralFallbackIdf = HasCorpus
            ? Math.Log(1.0 + ((TotalDocuments + 1.0) / (Math.Sqrt(TotalDocuments + 1.0) + 1.0)))
            : 1.0;
    }

    public long TotalDocuments { get; }
    public bool HasCorpus => TotalDocuments > 0;
    /// <summary>
    /// True only when every in-scope corpus partition was queried with an up-to-date index
    /// (no failed accounts and no pending indexing backlog). Callers must check this (or
    /// <see cref="IsConfirmedAbsent"/>) before treating <c>df == 0</c> as proof of absence.
    /// </summary>
    public bool IsCompleteCorpus { get; }
    public IReadOnlyDictionary<string, long> DocumentFrequencies => _documentFrequencies;

    public bool TryGetDocumentFrequency(string term, out long documentFrequency)
    {
        documentFrequency = 0;
        if (!HasCorpus || string.IsNullOrWhiteSpace(term)) return false;
        var key = term.Trim();
        if (_documentFrequencies.TryGetValue(key, out documentFrequency)) return true;

        // Basic singular/plural bridge when one morphological form was queried.
        if (key.Length >= 4)
        {
            if (_documentFrequencies.TryGetValue(key + "s", out documentFrequency)) return true;
            if (key.EndsWith('s') && _documentFrequencies.TryGetValue(key[..^1], out documentFrequency)) return true;
            if (key.EndsWith("es", StringComparison.OrdinalIgnoreCase)
                && key.Length >= 5
                && _documentFrequencies.TryGetValue(key[..^2], out documentFrequency))
            {
                return true;
            }
        }

        return false;
    }

    public long GetDocumentFrequency(string term)
        => TryGetDocumentFrequency(term, out var count) ? count : 0L;

    /// <summary>
    /// Returns true only when the corpus is complete, <paramref name="term"/> was
    /// explicitly queried against the index, and its document frequency was confirmed 0.
    /// </summary>
    public bool IsConfirmedAbsent(string term)
        => IsCompleteCorpus && TryGetDocumentFrequency(term, out var count) && count == 0L;

    /// <summary>
    /// Smooth inverse document frequency <c>ln(1 + (N + 1) / (df + 1))</c>.
    /// Queried unfound terms (<c>df == 0</c>) carry maximal IDF weight <c>ln(N + 2)</c>;
    /// unqueried terms receive a neutral fallback weight rather than maximal <c>df == 0</c>.
    /// </summary>
    public double InverseDocumentFrequency(string term)
    {
        if (!HasCorpus) return 1.0;
        if (!TryGetDocumentFrequency(term, out var rawDf)) return _neutralFallbackIdf;
        var df = Math.Min(TotalDocuments, Math.Max(0L, rawDf));
        return Math.Log(1.0 + ((TotalDocuments + 1.0) / (df + 1.0)));
    }

    public double DocumentFrequencyRatio(string term)
    {
        if (!HasCorpus || !TryGetDocumentFrequency(term, out var rawDf)) return 0.0;
        var df = Math.Min(TotalDocuments, Math.Max(0L, rawDf));
        return Math.Clamp((double)df / TotalDocuments, 0.0, 1.0);
    }
}

/// <summary>
/// Optional host-supplied provider that looks up corpus document frequencies for a small
/// set of query terms (for example, via FTS5 <c>fts5vocab</c> across in-scope accounts).
/// </summary>
public interface IContextTermFrequencyProvider
{
    Task<ContextTermFrequencies> GetTermFrequenciesAsync(
        ContextPackRequest request,
        IReadOnlyCollection<string> terms,
        CancellationToken ct = default);
}
