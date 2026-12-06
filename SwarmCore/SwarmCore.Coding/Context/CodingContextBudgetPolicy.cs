namespace SwarmCore.Coding.Context;

/// <summary>Resolved item, wire, and source budgets for one Context Engine build.</summary>
public readonly record struct ResolvedCodingContextBudget(
    int MaxTokens,
    int MaxWireTokens,
    int MaxSources,
    int MaxMarkdownExcerptChars,
    bool IsDynamicHeadroom);

/// <summary>
/// Computes Context Engine headroom dynamically from the active route's real context window and
/// already-consumed prompt/transcript tokens instead of applying one fixed 2,000-token ceiling
/// to both 32k local models and 400k–1M cloud models.
/// </summary>
public static class CodingContextBudgetPolicy
{
    public const int ProtocolMaxWireTokens = 32_000;
    public const int ProtocolMaxItemTokens = 28_000;
    public const int ProtocolMaxSources = 64;
    public const int MinWireTokens = 256;
    private const int ComfortableFloorWireTokens = 1_024;
    private const int DefaultGenerationReserveCap = 16_000;

    public static ResolvedCodingContextBudget Compute(
        CodingContextEngineOptions opts,
        int? routeContextWindowTokens,
        int? estimatedUsedTokens,
        bool hasExplicitOverride = false)
    {
        ArgumentNullException.ThrowIfNull(opts);

        if (hasExplicitOverride
            || !opts.UseDynamicHeadroom
            || routeContextWindowTokens is null or <= 0)
        {
            var fixedWire = Math.Clamp(opts.MaxWireTokens, MinWireTokens, ProtocolMaxWireTokens);
            var fixedItems = Math.Clamp(opts.MaxTokens, 200, Math.Min(ProtocolMaxItemTokens, fixedWire));
            var fixedSources = Math.Clamp(opts.MaxSources, 1, ProtocolMaxSources);
            var fixedExcerpt = Math.Clamp(fixedWire / 2, 700, 3_200);
            return new ResolvedCodingContextBudget(fixedItems, fixedWire, fixedSources, fixedExcerpt, IsDynamicHeadroom: false);
        }

        var window = routeContextWindowTokens.Value;
        var used = Math.Max(0, estimatedUsedTokens ?? 0);
        // Reserve generation + reasoning room proportionally (same principle as ContextWindowBudget).
        var reserve = Math.Min(DefaultGenerationReserveCap, (int)Math.Floor(window * 0.25));
        var freeHeadroom = Math.Max(0, window - used - reserve);

        int wireBudget;
        if (freeHeadroom < ComfortableFloorWireTokens * 2)
        {
            // Tight or nearly-saturated context window: contract gracefully so injection never pushes a turn into overflow.
            wireBudget = Math.Clamp(freeHeadroom / 2, MinWireTokens, ComfortableFloorWireTokens);
        }
        else
        {
            // Allocate up to 1/8 (12.5%) of remaining free headroom; relevance Otsu gating ensures focused
            // queries stay small while deep architectural specs have room to breathe without arbitrary 2k cuts.
            wireBudget = Math.Clamp(freeHeadroom / 8, ComfortableFloorWireTokens, ProtocolMaxWireTokens);
        }

        var itemBudget = Math.Clamp((int)Math.Floor(wireBudget * 0.85), 200, ProtocolMaxItemTokens);
        var sourceBudget = Math.Clamp(wireBudget / 160, 8, ProtocolMaxSources);
        var excerptChars = Math.Clamp(wireBudget / 2, 700, 3_200);

        return new ResolvedCodingContextBudget(
            itemBudget,
            wireBudget,
            sourceBudget,
            excerptChars,
            IsDynamicHeadroom: true);
    }
}
