using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.LlmRouting.ProviderPacks;

namespace SwarmCore.LlmRouting.Services;

/// <summary>
/// Effort-variant resolution and admissibility checks so reasoning models are
/// ranked using quality, latency, and cost evidence measured at the effort
/// actually requested.
/// </summary>
public static class ModelScoutEffortPolicy
{
    public static string? NormalizeEffort(string? effort)
        => string.IsNullOrWhiteSpace(effort) ? null : effort.Trim().ToLowerInvariant();

    public static string? ResolveTargetEffort(
        ModelScoutRecommendationRequest request,
        ModelScoutCandidate candidate)
    {
        if (NormalizeEffort(request.RequestedReasoningEffort) is { } requested)
            return requested;

        var separator = candidate.Model.LastIndexOf('@');
        if (separator > 0 && separator < candidate.Model.Length - 1)
            return NormalizeEffort(candidate.Model[(separator + 1)..]);

        return NormalizeEffort(candidate.ReasoningEffort);
    }

    public static ModelScoutEffortVariantEvidence? ResolveVariant(
        ModelScoutRecommendationRequest request,
        ModelScoutCandidate candidate)
    {
        if (candidate.EffortVariants is not { Count: > 0 } variants)
            return null;

        var effort = ResolveTargetEffort(request, candidate);
        if (effort is null)
            return null;

        if (variants.TryGetValue(effort, out var exact))
            return exact;

        foreach (var pair in variants)
        {
            if (string.Equals(NormalizeEffort(pair.Key), effort, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        }

        return null;
    }

    public static string? RejectionReason(
        ModelScoutRecommendationRequest request,
        ModelScoutCandidate candidate,
        ModelScoutEffortVariantEvidence? variant)
    {
        if (NormalizeEffort(request.RequestedReasoningEffort) is { } requested)
        {
            if (TryGetDeclaredEfforts(candidate.Provider, candidate.Model, out var supported)
                && !supported.Contains(requested, StringComparer.OrdinalIgnoreCase))
            {
                return $"reasoning effort '{requested}' is not supported by {candidate.Provider}/{candidate.Model}";
            }
        }

        if (variant is { IsEstimated: true }
            && request.RequireMeasuredCapabilityScore
            && variant.CapabilityScore is not null)
        {
            return "a measured capability score is required; estimated effort-variant scores are not admissible";
        }

        return null;
    }

    public static decimal EffectiveCapabilityScore(
        ModelScoutCandidate candidate,
        ModelScoutEffortVariantEvidence? variant)
        => variant?.CapabilityScore ?? candidate.CapabilityScore;

    public static bool MatchesWarmRoute(ModelScoutWarmRoute? warm, ModelScoutCandidate candidate)
    {
        if (warm is null || candidate is null)
            return false;
        if (!candidate.Provider.Equals(warm.Provider, StringComparison.OrdinalIgnoreCase))
            return false;

        var candidateBase = StripEffortSuffix(candidate.Model);
        var warmBase = StripEffortSuffix(warm.Model);
        return candidate.Model.Equals(warm.Model, StringComparison.OrdinalIgnoreCase)
               || candidateBase.Equals(warmBase, StringComparison.OrdinalIgnoreCase);
    }

    private static string StripEffortSuffix(string model)
    {
        var at = model.LastIndexOf('@');
        return at > 0 ? model[..at] : model;
    }

    public static decimal? EffectiveCost(
        ModelScoutRecommendationRequest request,
        ModelScoutCandidate candidate,
        ModelScoutEffortVariantEvidence? variant)
    {
        if (candidate.IsLocal || candidate.IsSubscription)
            return 0m;

        if (request.WarmRoute is { EstimatedCachedInputTokens: > 0 } warm
            && (request.EstimatedInputTokens > 0 || request.EstimatedOutputTokens > 0)
            && MatchesWarmRoute(warm, candidate)
            && candidate.InputCostPer1K is { } warmInCost
            && candidate.OutputCostPer1K is { } warmOutCost)
        {
            var cacheMultiplier = ResolveCacheReadMultiplier(candidate.Provider, candidate.Model);
            var totalInput = Math.Max(0, request.EstimatedInputTokens);
            var cachedInput = Math.Min(totalInput, warm.EstimatedCachedInputTokens);
            var uncachedInput = totalInput - cachedInput;
            var outputMultiplier = variant?.ReasoningOutputMultiplier is > 0m and var rm ? rm : 1m;
            return (uncachedInput / 1000m) * warmInCost
                   + (cachedInput / 1000m) * warmInCost * cacheMultiplier
                   + (Math.Max(0, request.EstimatedOutputTokens) * outputMultiplier / 1000m) * warmOutCost;
        }

        if (variant?.EstimatedCostUsd is { } variantCost)
            return variantCost;

        if (variant?.ReasoningOutputMultiplier is > 0m and var mult)
        {
            if (candidate.InputCostPer1K is { } inCost && candidate.OutputCostPer1K is { } outCost)
            {
                return (Math.Max(0, request.EstimatedInputTokens) / 1000m) * inCost
                       + (Math.Max(0, request.EstimatedOutputTokens) * mult / 1000m) * outCost;
            }

            if (candidate.EstimatedCostUsd is { } baseCost)
                return baseCost * mult;
        }

        return candidate.EstimatedCostUsd;
    }

    private static decimal ResolveCacheReadMultiplier(string provider, string model)
    {
        var baseModel = StripEffortSuffix(model);
        var multiplier = Pricing.ModelPricingScheduleEvaluator.FallbackCacheReadMultiplier;
        if (ProviderPackCatalog.TryGetModelFacts(provider, baseModel, out var facts)
            && facts?.CacheReadMultiplier is { } modelMult)
        {
            multiplier = modelMult;
        }
        else if (ProviderPackCatalog.TryGet(provider, out var pack)
                 && pack?.DirectApi?.DefaultCacheReadMultiplier is { } packMult)
        {
            multiplier = packMult;
        }

        return Math.Clamp(multiplier, 0m, 1m);
    }

    public static int EffectiveEstimatedOutputTokens(
        int requestedOutputTokens,
        ModelScoutEffortVariantEvidence? variant)
    {
        var baseTokens = Math.Max(1, requestedOutputTokens);
        if (variant is null
            || variant.EstimatedLatencyMs is > 0m
            || variant.ReasoningOutputMultiplier is not > 0m)
        {
            return baseTokens;
        }

        var scaled = baseTokens * variant.ReasoningOutputMultiplier.Value;
        if (scaled >= int.MaxValue) return int.MaxValue;
        return Math.Max(1, (int)Math.Ceiling(scaled));
    }

    private static bool TryGetDeclaredEfforts(
        string provider,
        string model,
        out IReadOnlyList<string> efforts)
    {
        efforts = [];
        if (!ProviderPackCatalog.TryGet(provider, out var pack) || pack is null)
            return false;

        var separator = model.LastIndexOf('@');
        var baseModel = separator > 0 ? model[..separator] : model;

        if (pack.ModelReasoningEfforts.Count > 0)
        {
            if (pack.ModelReasoningEfforts.TryGetValue(baseModel, out var exactList)
                && exactList.Count > 0)
            {
                efforts = exactList;
                return true;
            }

            foreach (var pair in pack.ModelReasoningEfforts)
            {
                if (baseModel.StartsWith(pair.Key, StringComparison.OrdinalIgnoreCase)
                    && pair.Value.Count > 0)
                {
                    efforts = pair.Value;
                    return true;
                }
            }
        }

        if (pack.SubscriptionCli is { ReasoningEfforts.Count: > 0 } cli)
        {
            efforts = cli.ReasoningEfforts;
            return true;
        }

        return false;
    }
}
