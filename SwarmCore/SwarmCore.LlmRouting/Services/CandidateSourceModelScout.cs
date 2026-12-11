using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.Services;

/// <summary>
/// Reusable <see cref="IModelScout"/> for hosts that supply evidence through
/// <see cref="IModelScoutCandidateSource"/>: apply persisted policy weights,
/// rank with the shared <see cref="ModelScoutCandidateRanker"/>, fall back to a
/// disclosed best-effort selection when exact function proof is not yet
/// available, and append a durable recommendation receipt. Hosts with richer
/// evidence pipelines (local hardware fingerprints, proof recovery episodes)
/// register their own <see cref="IModelScout"/> instead.
/// </summary>
public sealed class CandidateSourceModelScout(
    IModelScoutCandidateSource candidateSource,
    ILlmRoutingAuditStore auditStore,
    IRoutingPolicyStore? routingPolicyStore = null,
    ILogger<CandidateSourceModelScout>? logger = null,
    ISubscriptionQuotaTracker? subscriptionQuotaTracker = null,
    ILlmRouteLoadTracker? routeLoadTracker = null,
    TimeSpan? candidateLoadTimeout = null,
    IModelScoutRoutingSnapshotStore? snapshotStore = null,
    IProviderReadinessStore? readinessStore = null,
    ILlmProviderCooldownTracker? cooldownTracker = null) : IModelScout
{
    private const int MaxAuditedCandidates = 10;
    private const int MaxLastKnownGoodEntries = 64;
    private static readonly TimeSpan LastKnownGoodTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PublishedSnapshotTtl = TimeSpan.FromMinutes(15);
    private readonly TimeSpan _candidateLoadTimeout = candidateLoadTimeout is { } timeout && timeout > TimeSpan.Zero
        ? timeout
        : ModelScoutProgressPolicy.InactivityTolerance;
    private readonly ConcurrentDictionary<string, (IReadOnlyList<ModelScoutCandidate> Candidates, DateTime ObservedAtUtc)> _lastKnownGood =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Refresh-plane entry point: loads fresh candidates off the interactive
    /// path and publishes an immutable serving snapshot for subsequent turns.
    /// </summary>
    public async Task<ModelScoutRoutingSnapshot> RefreshSnapshotAsync(
        ModelScoutRecommendationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var effectiveRequest = await ApplyPersistedPolicyWeightsAsync(request, cancellationToken)
            .ConfigureAwait(false);
        var cacheKey = BuildLastKnownGoodKey(effectiveRequest);
        var readinessVersion = readinessStore?.Version ?? 0;
        using var loadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        loadCts.CancelAfter(_candidateLoadTimeout);
        var candidates = await candidateSource.LoadCandidatesAsync(effectiveRequest, loadCts.Token)
            .ConfigureAwait(false);
        if (candidates.Count > 0)
        {
            RecordLastKnownGood(cacheKey, candidates);
        }

        return snapshotStore?.Publish(cacheKey, candidates, readinessVersion, source: "background-refresh")
               ?? new ModelScoutRoutingSnapshot(
                   cacheKey,
                   Version: 0,
                   ReadinessVersion: readinessVersion,
                   PublishedAtUtc: DateTime.UtcNow,
                   Candidates: candidates.ToArray(),
                   Source: "background-refresh");
    }

    public async Task<ModelScoutRecommendationDecision> RecommendAsync(
        ModelScoutRecommendationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var effectiveRequest = await ApplyPersistedPolicyWeightsAsync(request, cancellationToken)
            .ConfigureAwait(false);

        ModelScoutRecommendationDecision decision;
        var cacheKey = BuildLastKnownGoodKey(effectiveRequest);
        var readinessVersion = readinessStore?.Version ?? 0;

        if (!effectiveRequest.AllowLiveInventoryRefresh
            && snapshotStore?.TryGetCurrent(cacheKey, PublishedSnapshotTtl, readinessVersion) is { } published)
        {
            decision = RankDecision(effectiveRequest, published.Candidates, fallbackPrefix: null);
            if (effectiveRequest.PersistAudit)
            {
                await AppendRecommendationAuditAsync(decision, cancellationToken).ConfigureAwait(false);
            }

            return decision;
        }

        try
        {
            using var loadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            loadCts.CancelAfter(_candidateLoadTimeout);
            var candidates = await candidateSource.LoadCandidatesAsync(effectiveRequest, loadCts.Token)
                .ConfigureAwait(false);
            if (candidates.Count > 0)
            {
                RecordLastKnownGood(cacheKey, candidates);
                snapshotStore?.Publish(cacheKey, candidates, readinessVersion, source: "live-capture");
            }

            decision = RankDecision(effectiveRequest, candidates, fallbackPrefix: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            logger?.LogWarning(
                ex,
                "Model Scout candidate discovery timed out after {TimeoutSeconds:0.#}s for {FunctionType}",
                _candidateLoadTimeout.TotalSeconds,
                effectiveRequest.FunctionType);
            if (TryGetLastKnownGood(cacheKey, out var cachedCandidates))
            {
                decision = RankDecision(
                    effectiveRequest,
                    cachedCandidates,
                    fallbackPrefix: "Using last-known-good candidate evidence after candidate load timed out");
            }
            else
            {
                decision = new ModelScoutRecommendationDecision
                {
                    Request = effectiveRequest,
                    Failure = ModelScoutRecommendationFailure.CandidateEvidenceStalled,
                    Reason = $"Model Scout candidate evidence loading timed out for {effectiveRequest.FunctionType} after {_candidateLoadTimeout.TotalSeconds:0.#}s.",
                };
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                ex,
                "Model Scout candidate discovery failed for {FunctionType}; returning an auditable no-route decision",
                effectiveRequest.FunctionType);
            if (TryGetLastKnownGood(cacheKey, out var cachedCandidates))
            {
                decision = RankDecision(
                    effectiveRequest,
                    cachedCandidates,
                    fallbackPrefix: "Using last-known-good candidate evidence after transient load failure");
            }
            else
            {
                decision = new ModelScoutRecommendationDecision
                {
                    Request = effectiveRequest,
                    Reason = $"Model Scout could not load candidate evidence for {effectiveRequest.FunctionType}: "
                             + (RoutingDiagnosticSanitizer.Sanitize(ex.Message, 300) ?? "candidate evidence load failed"),
                };
            }
        }

        if (effectiveRequest.PersistAudit)
        {
            await AppendRecommendationAuditAsync(decision, cancellationToken).ConfigureAwait(false);
        }

        return decision;
    }

    private ModelScoutRecommendationDecision RankDecision(
        ModelScoutRecommendationRequest effectiveRequest,
        IReadOnlyList<ModelScoutCandidate> candidates,
        string? fallbackPrefix)
    {
        var subscriptionQuota = ModelScoutSubscriptionQuotaContext.FromTracker(subscriptionQuotaTracker);
        var routeLoad = routeLoadTracker?.Snapshot();
        var liveCandidates = ApplyCooldownFilter(candidates);
        var decision = ModelScoutCandidateRanker.Rank(effectiveRequest, liveCandidates, subscriptionQuota, routeLoad);
        if (decision.Selected is null
            && effectiveRequest.RequireCurrentFunctionEvidence
            && !ModelScoutFunctionEvidence.NormalizeFunctionType(effectiveRequest.FunctionType)
                .Equals(FunctionTypes.MessagePipeline, StringComparison.OrdinalIgnoreCase))
        {
            // Exact function proof is a promotion gate, not a circuit breaker:
            // re-rank the same inventory without the temporary proof
            // requirement, keeping every hard capability/privacy/cost gate,
            // and disclose that the selection is provisional.
            var bestEffort = ModelScoutCandidateRanker.Rank(
                CopyWithoutProofRequirement(effectiveRequest),
                liveCandidates,
                subscriptionQuota,
                routeLoad);
            if (bestEffort.Selected is not null)
            {
                decision = new ModelScoutRecommendationDecision
                {
                    Request = effectiveRequest,
                    Demand = bestEffort.Demand,
                    AuditCorrelationId = decision.AuditCorrelationId,
                    Selected = bestEffort.Selected,
                    Candidates = bestEffort.Candidates,
                    Reason =
                        $"Best available route while exact {effectiveRequest.FunctionType} proof is refreshed: {bestEffort.Reason}",
                };
            }
        }

        if (!string.IsNullOrWhiteSpace(fallbackPrefix))
        {
            decision = new ModelScoutRecommendationDecision
            {
                Request = decision.Request,
                Demand = decision.Demand,
                AuditCorrelationId = decision.AuditCorrelationId,
                Selected = decision.Selected,
                Candidates = decision.Candidates,
                Failure = decision.Failure,
                Reason = $"{fallbackPrefix}: {decision.Reason}",
            };
        }

        return decision;
    }

    private IReadOnlyList<ModelScoutCandidate> ApplyCooldownFilter(IReadOnlyList<ModelScoutCandidate> candidates)
    {
        if (cooldownTracker is null || candidates.Count == 0)
            return candidates;

        List<ModelScoutCandidate>? adjusted = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (!c.IsAvailable || cooldownTracker.IsRouteOrProviderAvailable(c.Provider, c.Model))
                continue;

            adjusted ??= [.. candidates];
            adjusted[i] = new ModelScoutCandidate
            {
                Provider = c.Provider,
                Model = c.Model,
                CapabilityScore = c.CapabilityScore,
                CapabilityEvidenceKind = c.CapabilityEvidenceKind,
                LatencySampleOutputTokens = c.LatencySampleOutputTokens,
                EstimatedLatencyMs = c.EstimatedLatencyMs,
                TokensPerSecond = c.TokensPerSecond,
                EstimatedCostUsd = c.EstimatedCostUsd,
                InputCostPer1K = c.InputCostPer1K,
                OutputCostPer1K = c.OutputCostPer1K,
                ReliabilityScore = c.ReliabilityScore,
                ReliabilitySampleCount = c.ReliabilitySampleCount,
                IsAvailable = false,
                IsLocal = c.IsLocal,
                IsActiveLocalModel = c.IsActiveLocalModel,
                IsSubscription = c.IsSubscription,
                SupportsVision = c.SupportsVision,
                SupportsToolUse = c.SupportsToolUse,
                SupportsStructuredOutput = c.SupportsStructuredOutput,
                MaxContextTokens = c.MaxContextTokens,
                MaxGrowableContextTokens = c.MaxGrowableContextTokens,
                CapabilityEvidenceSource = c.CapabilityEvidenceSource,
                EvidenceFunctionType = c.EvidenceFunctionType,
                EvidenceSource = c.EvidenceSource,
                EvidenceVersion = c.EvidenceVersion,
                EvidenceTimestampUtc = c.EvidenceTimestampUtc,
                EvidenceExpiresAtUtc = c.EvidenceExpiresAtUtc,
                IsEvidenceCurrent = c.IsEvidenceCurrent,
                RoutingPrior = c.RoutingPrior,
                FunctionEvidence = c.FunctionEvidence,
                ReasoningEffort = c.ReasoningEffort,
                EffortVariants = c.EffortVariants,
            };
        }

        return adjusted ?? candidates;
    }

    private static string BuildLastKnownGoodKey(ModelScoutRecommendationRequest request)
    {
        var allowed = request.AllowedProviders is { Count: > 0 }
            ? string.Join(',', request.AllowedProviders
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim().ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(p => p, StringComparer.Ordinal))
            : string.Empty;
        return string.Join(
            '|',
            ModelScoutFunctionEvidence.NormalizeFunctionType(request.FunctionType),
            request.Provider?.Trim().ToLowerInvariant() ?? string.Empty,
            request.ExactModel?.Trim().ToLowerInvariant() ?? string.Empty,
            allowed,
            request.PrivacyClass,
            request.RequiresVision,
            request.RequiresToolUse,
            request.RequiresStructuredOutput);
    }

    private void RecordLastKnownGood(string key, IReadOnlyList<ModelScoutCandidate> candidates)
    {
        var now = DateTime.UtcNow;
        if (_lastKnownGood.Count >= MaxLastKnownGoodEntries && !_lastKnownGood.ContainsKey(key))
        {
            foreach (var entry in _lastKnownGood)
            {
                if (now - entry.Value.ObservedAtUtc > LastKnownGoodTtl)
                {
                    _lastKnownGood.TryRemove(entry.Key, out _);
                }
            }

            if (_lastKnownGood.Count >= MaxLastKnownGoodEntries)
            {
                var oldestKey = _lastKnownGood.OrderBy(entry => entry.Value.ObservedAtUtc).FirstOrDefault().Key;
                if (oldestKey is not null)
                {
                    _lastKnownGood.TryRemove(oldestKey, out _);
                }
            }
        }

        _lastKnownGood[key] = (candidates.ToArray(), now);
    }

    private bool TryGetLastKnownGood(string key, out IReadOnlyList<ModelScoutCandidate> candidates)
    {
        if (_lastKnownGood.TryGetValue(key, out var entry)
            && DateTime.UtcNow - entry.ObservedAtUtc <= LastKnownGoodTtl)
        {
            candidates = entry.Candidates;
            return true;
        }

        candidates = [];
        return false;
    }

    private async Task<ModelScoutRecommendationRequest> ApplyPersistedPolicyWeightsAsync(
        ModelScoutRecommendationRequest request,
        CancellationToken ct)
    {
        if (routingPolicyStore is null)
            return request;

        RoutingPolicy policy;
        try
        {
            policy = await routingPolicyStore.GetAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(
                ex,
                "Could not read the routing policy; ranking with tier-default Scout weights");
            return request;
        }

        policy = RoutingPolicy.NormalizeUntrusted(policy);

        return new ModelScoutRecommendationRequest
        {
            FunctionType = request.FunctionType,
            Provider = request.Provider,
            ExactModel = request.ExactModel,
            ModelRequest = request.ModelRequest?.Snapshot(),
            PreferredModelConnection = policy.PreferredModelConnection,
            AllowedProviders = request.AllowedProviders,
            Tier = request.Tier,
            Interactivity = request.Interactivity,
            Workload = request.Workload,
            Demand = request.Demand,
            SubscriptionQuotaThreshold = request.SubscriptionQuotaThreshold ?? policy.SubscriptionQuotaThreshold,
            PrivacyClass = request.PrivacyClass,
            RequiresVision = request.RequiresVision,
            RequiresToolUse = request.RequiresToolUse,
            RequiresStructuredOutput = request.RequiresStructuredOutput,
            StructuredOutputRepairAvailable = request.StructuredOutputRepairAvailable,
            MinimumContextTokens = request.MinimumContextTokens,
            EstimatedInputTokens = request.EstimatedInputTokens,
            EstimatedOutputTokens = request.EstimatedOutputTokens,
            RequestedReasoningEffort = request.RequestedReasoningEffort,
            MaximumEstimatedCostUsd = request.MaximumEstimatedCostUsd,
            LatencyTargetMs = request.LatencyTargetMs,
            MinimumCapabilityScore = request.MinimumCapabilityScore,
            RequireMeasuredCapabilityScore = request.RequireMeasuredCapabilityScore,
            MinimumReliabilityScore = request.MinimumReliabilityScore,
            Weights = request.Weights ?? (policy.UseCustomModelScoutWeights ? new ModelScoutScoreWeights(
                policy.ModelScoutCapabilityWeight,
                policy.ModelScoutSpeedWeight,
                policy.ModelScoutCostWeight) : null),
            PersistAudit = request.PersistAudit,
            AuditSessionId = request.AuditSessionId,
            AuditTurnId = request.AuditTurnId,
            Progress = request.Progress,
            RequireCurrentFunctionEvidence = request.RequireCurrentFunctionEvidence,
            MaintainCurrentFunctionEvidenceRecovery = request.MaintainCurrentFunctionEvidenceRecovery,
            AllowLiveInventoryRefresh = request.AllowLiveInventoryRefresh,
            MaintainServingInventory = request.MaintainServingInventory,
            WarmRoute = request.WarmRoute,
        };
    }

    private static ModelScoutRecommendationRequest CopyWithoutProofRequirement(
        ModelScoutRecommendationRequest source) => new()
    {
        FunctionType = source.FunctionType,
        Provider = source.Provider,
        ExactModel = source.ExactModel,
        ModelRequest = source.ModelRequest?.Snapshot(),
        PreferredModelConnection = source.PreferredModelConnection,
        AllowedProviders = source.AllowedProviders,
        Tier = source.Tier,
        Interactivity = source.Interactivity,
        Workload = source.Workload,
        Demand = source.Demand,
        SubscriptionQuotaThreshold = source.SubscriptionQuotaThreshold,
        PrivacyClass = source.PrivacyClass,
        RequiresVision = source.RequiresVision,
        RequiresToolUse = source.RequiresToolUse,
        RequiresStructuredOutput = source.RequiresStructuredOutput,
        StructuredOutputRepairAvailable = source.StructuredOutputRepairAvailable,
        MinimumContextTokens = source.MinimumContextTokens,
        EstimatedInputTokens = source.EstimatedInputTokens,
        EstimatedOutputTokens = source.EstimatedOutputTokens,
        RequestedReasoningEffort = source.RequestedReasoningEffort,
        MaximumEstimatedCostUsd = source.MaximumEstimatedCostUsd,
        LatencyTargetMs = source.LatencyTargetMs,
        MinimumCapabilityScore = source.MinimumCapabilityScore,
        RequireMeasuredCapabilityScore = source.RequireMeasuredCapabilityScore,
        MinimumReliabilityScore = source.MinimumReliabilityScore,
        Weights = source.Weights,
        PersistAudit = source.PersistAudit,
        AuditSessionId = source.AuditSessionId,
        AuditTurnId = source.AuditTurnId,
        Progress = source.Progress,
        RequireCurrentFunctionEvidence = false,
        MaintainCurrentFunctionEvidenceRecovery = source.MaintainCurrentFunctionEvidenceRecovery,
        AllowLiveInventoryRefresh = source.AllowLiveInventoryRefresh,
        MaintainServingInventory = source.MaintainServingInventory,
        WarmRoute = source.WarmRoute,
    };

    private async Task AppendRecommendationAuditAsync(
        ModelScoutRecommendationDecision decision,
        CancellationToken ct)
    {
        var selected = decision.Selected?.Candidate;
        var evidence = JsonSerializer.Serialize(new
        {
            request = new
            {
                decision.Request.ModelRequest,
                decision.Request.PreferredModelConnection,
                decision.Request.RequiresStructuredOutput,
                decision.Request.StructuredOutputRepairAvailable,
            },
            weights = decision.Selected?.Score.AppliedWeights,
            candidates = decision.Candidates
                .Take(MaxAuditedCandidates)
                .Select(ranked => new
                {
                    ranked.Candidate.Provider,
                    ranked.Candidate.Model,
                    ranked.Candidate.CapabilityScore,
                    CapabilityProvenance = ranked.Candidate.CapabilityEvidenceKind.ToString(),
                    ranked.Candidate.LatencySampleOutputTokens,
                    ranked.Candidate.EstimatedLatencyMs,
                    ranked.Candidate.TokensPerSecond,
                    ranked.Candidate.EstimatedCostUsd,
                    ranked.Candidate.ReliabilityScore,
                    ranked.Candidate.EvidenceSource,
                    ranked.Score,
                    ranked.RejectionReason,
                }),
            truncatedCandidates = Math.Max(0, decision.Candidates.Count - MaxAuditedCandidates),
        });

        try
        {
            await auditStore.AppendAsync(
                new LlmRoutingAuditEntry
                {
                    EventKind = LlmRoutingAuditEventKinds.Recommendation,
                    Actor = "model-scout",
                    Trigger = "recommendation-request",
                    FunctionType = ModelScoutFunctionEvidence.NormalizeFunctionType(
                        decision.Request.FunctionType),
                    Context =
                        $"{decision.Request.Tier}/{decision.Request.Interactivity}/{decision.Request.PrivacyClass}",
                    AfterProvider = selected?.Provider,
                    AfterModel = selected?.Model,
                    AdvisorOrPolicy = nameof(ModelScoutCandidateRanker),
                    Reason = decision.Reason,
                    EvidenceJson = evidence,
                    CorrelationId = decision.AuditCorrelationId,
                    SessionId = decision.Request.AuditSessionId,
                    TurnId = decision.Request.AuditTurnId,
                    Succeeded = selected is not null,
                    Error = selected is null ? decision.Reason : null,
                },
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // PersistAudit is an explicit contract: callers must never receive a
            // successful recommendation that has no durable receipt.
            throw new InvalidOperationException(
                "Model Scout could not persist the requested recommendation audit receipt.",
                ex);
        }
    }
}
