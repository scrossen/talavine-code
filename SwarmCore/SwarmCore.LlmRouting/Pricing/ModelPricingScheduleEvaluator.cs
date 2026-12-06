using SwarmCore.LlmRouting.ProviderPacks;

namespace SwarmCore.LlmRouting.Pricing;

/// <summary>
/// Evaluates provider-specific pricing schedules (cache read/write multipliers,
/// 1h ephemeral cache TTLs, context-size pricing tiers, and UTC off-peak windows)
/// using exact decimal arithmetic.
/// </summary>
public static class ModelPricingScheduleEvaluator
{
    public const decimal FallbackCacheReadMultiplier = 0.10m;
    public const decimal FallbackCacheCreationMultiplier = 1.25m;

    public sealed record EffectiveSchedule(
        decimal InputCostPer1K,
        decimal OutputCostPer1K,
        decimal CacheReadMultiplier,
        decimal CacheCreationMultiplier);

    public static EffectiveSchedule Resolve(
        string? modelKey,
        decimal baseInputCostPer1K,
        decimal baseOutputCostPer1K,
        int totalInputTokens,
        bool useLongCacheTtl = false,
        DateTime? utcNow = null)
    {
        TryFindPackSchedule(modelKey, out var directPack, out var facts);
        return Resolve(
            directPack,
            facts,
            baseInputCostPer1K,
            baseOutputCostPer1K,
            totalInputTokens,
            useLongCacheTtl,
            utcNow);
    }

    public static EffectiveSchedule Resolve(
        DirectApiProviderPack? directPack,
        ProviderModelFacts? facts,
        decimal baseInputCostPer1K,
        decimal baseOutputCostPer1K,
        int totalInputTokens,
        bool useLongCacheTtl = false,
        DateTime? utcNow = null)
    {
        var effectiveInput = baseInputCostPer1K;
        var effectiveOutput = baseOutputCostPer1K;

        if (facts?.ContextPricingTiers is { Count: > 0 } tiers)
        {
            ProviderContextPriceTier? matchedTier = null;
            foreach (var tier in tiers)
            {
                if (totalInputTokens >= tier.MinInputTokens)
                {
                    matchedTier = tier;
                }
            }

            if (matchedTier is not null)
            {
                effectiveInput = matchedTier.InputCostPer1K;
                effectiveOutput = matchedTier.OutputCostPer1K;
            }
        }

        if (facts?.OffPeakSchedule is { } offPeak
            && IsInOffPeakWindow(offPeak, (utcNow ?? DateTime.UtcNow).Hour))
        {
            effectiveInput *= offPeak.InputMultiplier;
            effectiveOutput *= offPeak.OutputMultiplier;
        }

        var cacheRead = facts?.CacheReadMultiplier
            ?? directPack?.DefaultCacheReadMultiplier
            ?? FallbackCacheReadMultiplier;

        var cacheCreation = useLongCacheTtl
            ? facts?.LongCacheCreationMultiplier
              ?? directPack?.DefaultLongCacheCreationMultiplier
              ?? facts?.CacheCreationMultiplier
              ?? directPack?.DefaultCacheCreationMultiplier
              ?? FallbackCacheCreationMultiplier
            : facts?.CacheCreationMultiplier
              ?? directPack?.DefaultCacheCreationMultiplier
              ?? FallbackCacheCreationMultiplier;

        return new EffectiveSchedule(effectiveInput, effectiveOutput, cacheRead, cacheCreation);
    }

    public static decimal CalculateCost(
        string? modelKey,
        decimal baseInputCostPer1K,
        decimal baseOutputCostPer1K,
        int freshInputTokens,
        int cacheReadTokens,
        int cacheCreationTokens,
        int outputTokens,
        bool useLongCacheTtl = false,
        DateTime? utcNow = null)
    {
        TryFindPackSchedule(modelKey, out var directPack, out var facts);
        return CalculateCost(
            directPack,
            facts,
            baseInputCostPer1K,
            baseOutputCostPer1K,
            freshInputTokens,
            cacheReadTokens,
            cacheCreationTokens,
            outputTokens,
            useLongCacheTtl,
            utcNow);
    }

    public static decimal CalculateCost(
        DirectApiProviderPack? directPack,
        ProviderModelFacts? facts,
        decimal baseInputCostPer1K,
        decimal baseOutputCostPer1K,
        int freshInputTokens,
        int cacheReadTokens,
        int cacheCreationTokens,
        int outputTokens,
        bool useLongCacheTtl = false,
        DateTime? utcNow = null)
    {
        var totalInputTokens = freshInputTokens + cacheReadTokens + cacheCreationTokens;
        var schedule = Resolve(
            directPack,
            facts,
            baseInputCostPer1K,
            baseOutputCostPer1K,
            totalInputTokens,
            useLongCacheTtl,
            utcNow);

        var freshCost = (freshInputTokens / 1000m) * schedule.InputCostPer1K;
        var cacheReadCost = (cacheReadTokens / 1000m) * schedule.InputCostPer1K * schedule.CacheReadMultiplier;
        var cacheCreationCost = (cacheCreationTokens / 1000m) * schedule.InputCostPer1K * schedule.CacheCreationMultiplier;
        var outCost = (outputTokens / 1000m) * schedule.OutputCostPer1K;

        return freshCost + cacheReadCost + cacheCreationCost + outCost;
    }

    internal static bool IsInOffPeakWindow(ProviderOffPeakPricing schedule, int utcHour)
    {
        if (schedule.StartHourUtc < schedule.EndHourUtc)
            return utcHour >= schedule.StartHourUtc && utcHour < schedule.EndHourUtc;
        return utcHour >= schedule.StartHourUtc || utcHour < schedule.EndHourUtc;
    }

    private static void TryFindPackSchedule(
        string? modelKey,
        out DirectApiProviderPack? directPack,
        out ProviderModelFacts? facts)
    {
        directPack = null;
        facts = null;
        if (string.IsNullOrWhiteSpace(modelKey)) return;

        var trimmed = modelKey.Trim();
        string? providerHint = null;
        var bareModel = trimmed;
        var colon = trimmed.IndexOf(':');
        if (colon > 0)
        {
            var candidatePrefix = trimmed[..colon].Trim();
            if (ProviderPackCatalog.TryGet(candidatePrefix, out var hintedPack) && hintedPack?.DirectApi is not null)
            {
                providerHint = hintedPack.ProviderName;
                bareModel = trimmed[(colon + 1)..].Trim();
            }
        }

        if (providerHint is not null && ProviderPackCatalog.TryGet(providerHint, out var exactPack)
            && exactPack?.DirectApi is { } hintedDirect)
        {
            directPack = hintedDirect;
            facts = ResolveModelFacts(hintedDirect, bareModel);
            return;
        }

        foreach (var pack in ProviderPackCatalog.GetDirectApiPacks())
        {
            var direct = pack.DirectApi!;
            if (ResolveModelFacts(direct, bareModel) is { } matchedFacts)
            {
                directPack = direct;
                facts = matchedFacts;
                return;
            }
        }

        // Prefix/family fallback so undated or snapshot models inherit provider cache multipliers.
        foreach (var pack in ProviderPackCatalog.GetDirectApiPacks())
        {
            var direct = pack.DirectApi!;
            if (direct.CatalogModelPrefixes.Any(prefix =>
                    bareModel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                || bareModel.StartsWith(pack.ModelPrefix + "-", StringComparison.OrdinalIgnoreCase))
            {
                directPack = direct;
                return;
            }
        }
    }

    private static ProviderModelFacts? ResolveModelFacts(DirectApiProviderPack direct, string model)
    {
        if (direct.ModelFacts.TryGetValue(model, out var exact))
            return exact;

        if (direct.PricingAliases.TryGetValue(model, out var target)
            && direct.ModelFacts.TryGetValue(target, out var aliased))
            return aliased;

        return null;
    }
}
