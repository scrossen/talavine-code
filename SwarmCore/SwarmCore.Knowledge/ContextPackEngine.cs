using System.Diagnostics;
using Microsoft.Extensions.Logging;
using SwarmCore.Abstractions.Context;

namespace SwarmCore.Knowledge;

/// <summary>
/// Configuration for <see cref="ContextPackEngine"/>. Hosts supply optional policies
/// (strict-window exempt kinds, group diversification tag prefixes, term suppression,
/// or custom wire-character measurement) without changing the shared engine loop.
/// </summary>
public sealed class ContextPackEngineOptions
{
    public IReadOnlySet<string> StrictWindowExemptKinds { get; init; } = ContextTemporalFilter.DefaultStrictWindowExemptKinds;
    public IReadOnlyList<string> GroupDiversificationTagPrefixes { get; init; } = ContextPackTrimmer.DefaultGroupTagPrefixes;
    public string? LaneDiversificationTagPrefix { get; init; }
    public IContextTermSuppressionPolicy? TermSuppressionPolicy { get; init; }
    public IContextTermFrequencyProvider? TermFrequencyProvider { get; init; }
    public Func<ContextPack, int>? WireCharacterMeasurer { get; init; }
    /// <summary>
    /// When true, applies parameter-free Otsu (1979) relevance separation after ranking so large
    /// dynamic headroom budgets never pad focused queries with low-relevance tail items.
    /// </summary>
    public bool EnableRelevanceOtsuCutoff { get; init; }
}

/// <summary>
/// Convenience <see cref="IContextRetrievalLane"/> backed by an async delegate.
/// Useful for hosts composing inline lanes or migrating legacy lane methods onto
/// <see cref="ContextPackEngine"/>.
/// </summary>
public sealed class DelegateContextRetrievalLane : IContextRetrievalLane
{
    private readonly Func<ContextLaneExecutionContext, CancellationToken, Task> _work;

    public DelegateContextRetrievalLane(
        string name,
        int phase,
        int order,
        Func<ContextLaneExecutionContext, CancellationToken, Task> work)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(work);
        Name = name;
        Phase = phase;
        Order = order;
        _work = work;
    }

    public string Name { get; }
    public int Phase { get; }
    public int Order { get; }

    public Task CollectAsync(ContextLaneExecutionContext context, CancellationToken ct = default)
        => _work(context, ct);
}

/// <summary>
/// Shared, source-neutral context orchestration engine for Talavine Desktop, Talavine CRM,
/// Talavine Code, and future SwarmCore hosts.
///
/// Owns:
/// - Query-plan normalization (<see cref="KnowledgeQueryPlanPolicy"/>)
/// - Optional pre-lane warmup hooks
/// - Concurrent phased lane execution with isolated buckets, cooperative per-lane deadlines,
///   exception containment, and deterministic concatenation in (Phase, Order) order
/// - Source-account, as-of clock, plan-window, strict temporal-window, and item-kind boundaries
/// - Discriminative aboutness gating, detail retention, group/thread diversification,
///   item-token budgeting, and source-count caps (<see cref="ContextPackTrimmer"/>)
/// - Deterministic source collation and provenance/temporal metadata stamping
/// - Coverage and gap accounting (<see cref="KnowledgeCoveragePolicy"/>)
/// - Fail-closed audit + optional repair
/// - Host source revalidation (<see cref="IContextSourceRevalidationService"/>)
/// - Complete measured wire-token budget enforcement (<see cref="KnowledgeContextBudget"/>)
/// </summary>
public sealed class ContextPackEngine : IContextPackEngine
{
    private readonly IReadOnlyList<IContextRetrievalLane> _lanes;
    private readonly IContextCollectionFreshnessProvider? _freshnessProvider;
    private readonly IContextPackAuditService? _auditor;
    private readonly IContextPackRepairService? _repairService;
    private readonly IContextSourceRevalidationService? _revalidationService;
    private readonly IReadOnlyList<IContextEngineWarmup> _warmups;
    private readonly ContextPackEngineOptions _options;
    private readonly ILogger? _logger;

    public ContextPackEngine(
        IEnumerable<IContextRetrievalLane> lanes,
        IContextCollectionFreshnessProvider? freshnessProvider = null,
        IContextPackAuditService? auditor = null,
        IContextPackRepairService? repairService = null,
        IContextSourceRevalidationService? revalidationService = null,
        IEnumerable<IContextEngineWarmup>? warmups = null,
        ContextPackEngineOptions? options = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(lanes);
        _lanes = lanes
            .OrderBy(static lane => lane.Phase)
            .ThenBy(static lane => lane.Order)
            .ThenBy(static lane => lane.Name, StringComparer.Ordinal)
            .ToArray();
        _freshnessProvider = freshnessProvider;
        _auditor = auditor;
        _repairService = repairService;
        _revalidationService = revalidationService;
        _warmups = warmups?.ToArray() ?? [];
        _options = options ?? new ContextPackEngineOptions();
        _logger = logger;
    }

    public IReadOnlyList<IContextRetrievalLane> RegisteredLanes => _lanes;

    public async Task<ContextPack> BuildContextPackAsync(
        ContextPackRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        request = NormalizePlan(request);
        var plan = request.Plan!;
        var now = request.Now ?? DateTimeOffset.UtcNow;
        var attempts = new List<ContextLaneAttempt>();

        // Validate RetrievalLaneTimeout upfront even when zero lanes are registered,
        // preserving exact argument validation semantics across all hosts.
        if (request.Policy.RetrievalLaneTimeout is { } configuredTimeout)
        {
            if (configuredTimeout <= TimeSpan.Zero || configuredTimeout > TimeSpan.FromMinutes(5))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(request),
                    "RetrievalLaneTimeout must be greater than zero and at most 5 minutes.");
            }
        }

        await RunWarmupsAsync(request, ct);

        Func<string, bool>? isSuppressed = _options.TermSuppressionPolicy is { } policy
            ? policy.IsSuppressedTerm
            : null;
        var termFrequencies = await LoadTermFrequenciesAsync(request, isSuppressed, ct);

        var items = new List<ContextItem>();
        var sources = new List<ContextSource>();

        foreach (var phaseGroup in _lanes.GroupBy(static l => l.Phase).OrderBy(static g => g.Key))
        {
            var phaseLanes = phaseGroup.ToArray();
            (items, sources) = await RunPhaseAsync(
                request,
                plan,
                now,
                items,
                sources,
                attempts,
                phaseLanes,
                termFrequencies,
                ct);
        }

        ContextTemporalFilter.ApplySourceAccountBoundary(request.Policy, items, sources);
        if (request.Now is { } asOf)
        {
            items = ContextTemporalFilter.ApplyAsOfBoundary(asOf, items, sources);
        }

        if (plan.From.HasValue || plan.To.HasValue)
        {
            items = items.Where(i => (i.EffectiveAt ?? i.ObservedAt) is { } at &&
                                     (!plan.From.HasValue || at >= plan.From) &&
                                     (!plan.To.HasValue || at <= plan.To)).ToList();
        }

        if (ContextTemporalGrounding.TryResolveRequestWindow(request.Query, request.Now) is { IsStrict: true } window)
        {
            items = ContextTemporalFilter.FilterItemsForStrictTemporalWindow(items, window, _options.StrictWindowExemptKinds);
        }

        if (request.Policy.RequiredItemKindPrefix is { Length: > 0 } kindPrefix)
        {
            items = items.Where(item => item.Kind.StartsWith(kindPrefix, StringComparison.Ordinal)).ToList();
        }

        var enforceDiscriminativeTopicGate = !request.Hints.TryGetValue(
            "context.discriminative-topic-gate",
            out var discriminativeTopicGateMode)
            || !string.Equals(discriminativeTopicGateMode, "off", StringComparison.OrdinalIgnoreCase);

        var itemsBeforeTrim = items;
        Action<string>? trimTrace = _logger?.IsEnabled(LogLevel.Debug) == true
            ? message => _logger.LogDebug("{TrimTrace}", message)
            : null;

        var preCollationSourcesById = sources
            .Where(static s => !string.IsNullOrWhiteSpace(s.Id))
            .GroupBy(static s => s.Id, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.Ordinal);
        var budgetDropped = new List<ContextItem>();

        items = ContextPackTrimmer.TrimToBudget(
            items,
            request.Policy.MaxTokens,
            request.Query,
            now,
            enforceDiscriminativeTopicGate,
            trimTrace,
            isSuppressed,
            _options.GroupDiversificationTagPrefixes,
            termFrequencies,
            sources,
            _options.LaneDiversificationTagPrefix,
            _options.EnableRelevanceOtsuCutoff,
            budgetDropped);

        items = ContextPackTrimmer.EnforceSourceCap(items, request.Policy.MaxSources, budgetDropped);

        if (_logger?.IsEnabled(LogLevel.Debug) == true && itemsBeforeTrim.Count != items.Count)
        {
            var keptIds = items.Select(static i => i.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var dropped in itemsBeforeTrim.Where(i => !keptIds.Contains(i.Id)))
            {
                _logger.LogDebug(
                    "Context pack trim dropped {Kind} item {ItemId} (relevance {Relevance:0.00}, {Chars} chars)",
                    dropped.Kind,
                    dropped.Id,
                    dropped.Relevance,
                    dropped.Text.Length);
            }
        }

        sources = CollateSources(items, sources, plan, request.Policy);
        var estimatedTokens = ContextPackTrimmer.EstimateTokens(items.Sum(static i => i.Text.Length));
        var coverage = await BuildCoverageAsync(request, plan, now, items, itemsBeforeTrim.Count > items.Count, attempts, ct);
        var overflowManifest = budgetDropped
            .DistinctBy(static i => i.Id, StringComparer.Ordinal)
            .OrderByDescending(static i => i.Relevance)
            .Select(item =>
            {
                var src = item.SourceIds
                    .Select(id => preCollationSourcesById.TryGetValue(id, out var found) ? found : null)
                    .FirstOrDefault(static s => s is not null);
                return new ContextOverflowEntry(
                    item.Id,
                    src?.Kind ?? item.Kind,
                    src?.Title ?? item.Id,
                    src?.RecordId,
                    item.Relevance,
                    ContextPackTrimmer.EstimateTokens(item.Text.Length));
            })
            .ToArray();

        var pack = new ContextPack
        {
            Purpose = request.Purpose,
            Audience = request.Audience,
            Items = items,
            Sources = sources,
            Policy = request.Policy,
            EstimatedTokens = estimatedTokens,
            Plan = plan,
            Coverage = coverage,
            OverflowManifest = overflowManifest
        };

        pack = await AuditAndRepairAsync(request, pack, termFrequencies, ct);

        if (_revalidationService is not null)
        {
            pack = await _revalidationService.RevalidateAsync(pack, ct);
        }

        var measureWire = _options.WireCharacterMeasurer ?? (static p => KnowledgeContextPackFormatter.Render(p).Length);
        return KnowledgeContextBudget.Fit(pack, measureWire);
    }

    public static ContextPackRequest NormalizePlan(ContextPackRequest request)
    {
        var plan = KnowledgeQueryPlanPolicy.Normalize(request.Plan, request.Policy, request.Query);
        return request with
        {
            Plan = plan,
            Policy = request.Policy with
            {
                MaxSources = plan.MaximumSources,
                MaxTokens = plan.MaximumTokens
            }
        };
    }

    private async Task RunWarmupsAsync(ContextPackRequest request, CancellationToken ct)
    {
        foreach (var warmup in _warmups)
        {
            try
            {
                await warmup.WarmAsync(request, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Context engine warmup {WarmupType} failed; continuing", warmup.GetType().Name);
            }
        }
    }

    private async Task<ContextTermFrequencies?> LoadTermFrequenciesAsync(
        ContextPackRequest request,
        Func<string, bool>? isSuppressed,
        CancellationToken ct)
    {
        if (_options.TermFrequencyProvider is null || string.IsNullOrWhiteSpace(request.Query))
        {
            return null;
        }

        var lookupTerms = ContextQueryAnalyzer.BuildCorpusFrequencyLookupTerms(request.Query, isSuppressed);
        if (lookupTerms.Count == 0)
        {
            return null;
        }

        try
        {
            return await _options.TermFrequencyProvider.GetTermFrequenciesAsync(request, lookupTerms, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Corpus term-frequency lookup failed; continuing without corpus IDF weighting");
            return null;
        }
    }

    private async Task<(List<ContextItem> Items, List<ContextSource> Sources)> RunPhaseAsync(
        ContextPackRequest request,
        ContextQueryPlan plan,
        DateTimeOffset now,
        IReadOnlyList<ContextItem> seedItems,
        IReadOnlyList<ContextSource> seedSources,
        List<ContextLaneAttempt> attempts,
        IReadOnlyList<IContextRetrievalLane> lanes,
        ContextTermFrequencies? termFrequencies,
        CancellationToken ct)
    {
        var buckets = new (List<ContextItem> Items, List<ContextSource> Sources)[lanes.Count];
        for (var i = 0; i < lanes.Count; i++)
        {
            buckets[i] = ([.. seedItems], [.. seedSources]);
        }

        var laneTimeout = request.Policy.RetrievalLaneTimeout;

        // Launch every lane on the thread pool so synchronous SQLite/file IO in one lane
        // cannot serialize independent lanes inside the same phase.
        var observations = await Task.WhenAll(lanes.Select((lane, index) => Task.Run(
            async () =>
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (laneTimeout is { } budget)
                {
                    deadline.CancelAfter(budget);
                }

                return await ObserveLaneAsync(
                    lane,
                    request,
                    plan,
                    now,
                    seedItems,
                    seedSources,
                    buckets[index].Items,
                    buckets[index].Sources,
                    termFrequencies,
                    deadline.Token,
                    ct);
            }, ct)));

        attempts.AddRange(observations);

        var mergedItems = new List<ContextItem>(seedItems);
        var mergedSources = new List<ContextSource>(seedSources);
        var seenItemIds = new HashSet<string>(seedItems.Select(static item => item.Id), StringComparer.Ordinal);

        foreach (var (laneItems, laneSources) in buckets)
        {
            foreach (var item in laneItems.Skip(seedItems.Count))
            {
                if (seenItemIds.Add(item.Id))
                {
                    mergedItems.Add(item);
                }
            }

            mergedSources.AddRange(laneSources.Skip(seedSources.Count));
        }

        return (mergedItems, mergedSources);
    }

    private async Task<ContextLaneAttempt> ObserveLaneAsync(
        IContextRetrievalLane lane,
        ContextPackRequest request,
        ContextQueryPlan plan,
        DateTimeOffset now,
        IReadOnlyList<ContextItem> seedItems,
        IReadOnlyList<ContextSource> seedSources,
        List<ContextItem> items,
        List<ContextSource> sources,
        ContextTermFrequencies? termFrequencies,
        CancellationToken laneCt,
        CancellationToken callerCt)
    {
        var initialCount = seedItems.Count;
        var stopwatch = Stopwatch.StartNew();
        string? failure = null;
        var round = 0;

        var executionContext = new ContextLaneExecutionContext(
            request,
            plan,
            now,
            seedItems,
            seedSources,
            items,
            sources,
            reason => failure = reason,
            r => round = Math.Max(round, r),
            termFrequencies);

        try
        {
            await lane.CollectAsync(executionContext, laneCt);
            var count = items.Count - initialCount;
            return new ContextLaneAttempt
            {
                Lane = lane.Name,
                Candidates = count,
                Round = round,
                Status = failure is null
                    ? count > 0 ? "completed" : "empty"
                    : count > 0 ? "partial" : failure,
                Reason = failure
            };
        }
        catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            // Cooperative lane deadlines preserve fully hydrated evidence gathered before the
            // deadline expired; auditing and source revalidation still guard every retained item.
            var count = items.Count - initialCount;
            return new ContextLaneAttempt
            {
                Lane = lane.Name,
                Candidates = count,
                Round = round,
                Status = count > 0 ? "partial" : "timed-out",
                Reason = "retrieval-deadline"
            };
        }
        catch (Exception ex)
        {
            // Discard partial items when a lane aborts. Never copy exception messages into the pack.
            items.RemoveRange(initialCount, items.Count - initialCount);
            return new ContextLaneAttempt
            {
                Lane = lane.Name,
                Status = "failed",
                Reason = ex.GetType().Name
            };
        }
        finally
        {
            _logger?.LogDebug(
                "Context lane {Lane} finished in {ElapsedMs}ms ({CandidateCount} candidates, {Status})",
                lane.Name,
                stopwatch.ElapsedMilliseconds,
                items.Count - initialCount,
                callerCt.IsCancellationRequested ? "canceled" : failure ?? "completed");
        }
    }

    private static List<ContextSource> CollateSources(
        IReadOnlyList<ContextItem> items,
        IReadOnlyList<ContextSource> rawSources,
        ContextQueryPlan plan,
        ContextPolicy policy)
    {
        var sourceById = rawSources
            .GroupBy(static source => source.Id, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group
                    .OrderByDescending(static source => source.ObservedAt)
                    .ThenBy(static source => source.Kind, StringComparer.Ordinal)
                    .ThenBy(static source => source.Title, StringComparer.Ordinal)
                    .ThenBy(static source => source.AccountId)
                    .ThenBy(static source => source.RecordId, StringComparer.Ordinal)
                    .ThenBy(static source => source.Uri, StringComparer.Ordinal)
                    .ThenBy(static source => source.Excerpt, StringComparer.Ordinal)
                    .First() with
                    {
                        FactSupports = group.SelectMany(static s => s.FactSupports).Distinct().ToArray(),
                        SourceVersion = group.Select(static s => s.SourceVersion).FirstOrDefault(static v => v is not null)
                    },
                StringComparer.Ordinal);

        // Source aliases derive from this list, so derive order from final admitted item order.
        return items
            .SelectMany(static item => item.SourceIds)
            .Distinct(StringComparer.Ordinal)
            .Where(sourceById.ContainsKey)
            .Select(sourceId => sourceById[sourceId] with
            {
                TemporalIntent = plan.TemporalIntent,
                EffectiveAt = plan.EffectiveAt,
                KnownAt = plan.KnownAt,
                SensitiveAccess = policy.IncludeSensitive
            })
            .ToList();
    }

    private async Task<ContextCoverage> BuildCoverageAsync(
        ContextPackRequest request,
        ContextQueryPlan plan,
        DateTimeOffset now,
        List<ContextItem> items,
        bool budgetLimited,
        List<ContextLaneAttempt> attempts,
        CancellationToken ct)
    {
        var collections = new List<ContextCollectionFreshness>();
        if (_freshnessProvider is not null)
        {
            try
            {
                var report = await _freshnessProvider.GetFreshnessAsync(request, now, ct);
                if (report.Collections.Count > 0)
                {
                    collections.AddRange(report.Collections);
                }

                if (report.MetadataAttempts is { Count: > 0 })
                {
                    attempts.AddRange(report.MetadataAttempts);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                attempts.Add(new ContextLaneAttempt
                {
                    Lane = "collection-status",
                    Status = "failed",
                    Reason = "metadata-unavailable"
                });
            }
        }

        var assessment = KnowledgeCoveragePolicy.Assess(
            items.Count,
            items.Any(static i => i.TemporalStatus == "contested"),
            budgetLimited,
            attempts.Select(static a => a.Status),
            collections.Select(static c => c.Status));

        var gaps = assessment.Gaps
            .Concat(KnowledgeCoveragePolicy.MissingClaimSlots(plan, items))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return new ContextCoverage
        {
            Status = assessment.Status,
            StopReason = assessment.StopReason,
            CollectedAt = now,
            Attempts = attempts.ToArray(),
            Collections = collections,
            Gaps = gaps,
            SupportsAbsence = false
        };
    }

    private async Task<ContextPack> AuditAndRepairAsync(
        ContextPackRequest request,
        ContextPack pack,
        ContextTermFrequencies? termFrequencies,
        CancellationToken ct)
    {
        if (_auditor is null)
        {
            return pack;
        }

        try
        {
            var audit = _auditor.Audit(request, pack, termFrequencies);
            var auditedPack = pack with { Audit = audit };
            if (!audit.ShouldAttemptRepair || _repairService is null)
            {
                return auditedPack;
            }

            var repairedPack = await _repairService.RepairAsync(request, auditedPack, audit, ct);
            var repairedAudit = _auditor.Audit(request, repairedPack, termFrequencies);
            return repairedPack with { Audit = repairedAudit };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Context-pack audit/repair failed; returning an explicitly failed audit receipt");
            return pack with
            {
                Audit = new ContextPackAuditResult
                {
                    Score = 0,
                    Passed = false,
                    ShouldAttemptRepair = false,
                    Issues =
                    [
                        new ContextPackAuditIssue
                        {
                            Code = "context-audit-execution-failed",
                            Severity = ContextPackAuditSeverity.Critical,
                            Message = $"Context-pack auditing failed with {ex.GetType().Name}; the pack is not certified."
                        }
                    ]
                }
            };
        }
    }
}
