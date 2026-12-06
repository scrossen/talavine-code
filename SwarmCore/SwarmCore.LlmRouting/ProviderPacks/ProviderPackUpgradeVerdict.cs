namespace SwarmCore.LlmRouting.ProviderPacks;

public enum ProviderPackUpgradeOutcome
{
    Automatic = 0,
    ReviewRequired = 1,
}

public sealed record ProviderPackUpgradeResult(
    ProviderPackUpgradeOutcome Outcome,
    IReadOnlyList<string> Issues);

/// <summary>
/// Evaluates whether a reviewed provider-pack upgrade is safely additive
/// (<see cref="ProviderPackUpgradeOutcome.Automatic"/>) or silently removes
/// models, pricing, capabilities, or safety boundaries
/// (<see cref="ProviderPackUpgradeOutcome.ReviewRequired"/>).
/// </summary>
public static class ProviderPackUpgradeVerdict
{
    public static ProviderPackUpgradeResult Evaluate(
        ProviderPackDocument previous,
        ProviderPackDocument next,
        IReadOnlySet<string>? explicitlyRetiredModels = null)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(next);

        var issues = new List<string>();
        bool IsRetired(string model) => explicitlyRetiredModels?.Contains(model) == true;

        if (!string.Equals(previous.PackId, next.PackId, StringComparison.Ordinal))
            issues.Add($"PackId changed from '{previous.PackId}' to '{next.PackId}'.");
        if (!string.Equals(previous.ProviderName, next.ProviderName, StringComparison.OrdinalIgnoreCase))
            issues.Add($"ProviderName changed from '{previous.ProviderName}' to '{next.ProviderName}'.");
        if (!string.Equals(previous.ExecutionDialect, next.ExecutionDialect, StringComparison.Ordinal))
            issues.Add($"ExecutionDialect changed from '{previous.ExecutionDialect}' to '{next.ExecutionDialect}'.");

        CheckTierPreserved("Frontier", previous.ModelDefaults.Frontier, next.ModelDefaults.Frontier, issues);
        CheckTierPreserved("Balanced", previous.ModelDefaults.Balanced, next.ModelDefaults.Balanced, issues);
        CheckTierPreserved("Economy", previous.ModelDefaults.Economy, next.ModelDefaults.Economy, issues);
        CheckTierPreserved("Embedding", previous.ModelDefaults.Embedding, next.ModelDefaults.Embedding, issues);

        if (previous.DirectApi is { } prevDirect && next.DirectApi is { } nextDirect)
        {
            if (!string.Equals(prevDirect.BaseUrl, nextDirect.BaseUrl, StringComparison.OrdinalIgnoreCase))
                issues.Add($"DirectApi BaseUrl changed from '{prevDirect.BaseUrl}' to '{nextDirect.BaseUrl}'.");
            if (prevDirect.ListedPricesBoundCost != nextDirect.ListedPricesBoundCost)
                issues.Add($"ListedPricesBoundCost changed from {prevDirect.ListedPricesBoundCost} to {nextDirect.ListedPricesBoundCost}.");

            CheckModelsPreserved("DefaultModels", prevDirect.DefaultModels, nextDirect.DefaultModels, IsRetired, issues);
            CheckModelsPreserved("ModelScoutCandidates", prevDirect.ModelScoutCandidates, nextDirect.ModelScoutCandidates, IsRetired, issues);
            CheckModelsPreserved("AutomaticMeteredCandidates", prevDirect.AutomaticMeteredCandidates, nextDirect.AutomaticMeteredCandidates, IsRetired, issues);

            foreach (var (model, prevFacts) in prevDirect.ModelFacts)
            {
                if (IsRetired(model)) continue;
                if (!nextDirect.ModelFacts.TryGetValue(model, out var nextFacts))
                {
                    issues.Add($"ModelFacts entry '{model}' was removed without explicit retirement.");
                    continue;
                }

                if ((prevFacts.InputCostPer1K is not null && nextFacts.InputCostPer1K is null)
                    || (prevFacts.OutputCostPer1K is not null && nextFacts.OutputCostPer1K is null))
                {
                    issues.Add($"Model '{model}' lost reviewed pricing.");
                }
                if (prevFacts.SupportsChat == true && nextFacts.SupportsChat != true)
                    issues.Add($"Model '{model}' lost SupportsChat.");
                if (prevFacts.SupportsVision == true && nextFacts.SupportsVision != true)
                    issues.Add($"Model '{model}' lost SupportsVision.");
                if (prevFacts.MaxContextTokens is > 0 and var prevCtx
                    && (nextFacts.MaxContextTokens is null || nextFacts.MaxContextTokens < prevCtx))
                {
                    issues.Add($"Model '{model}' shrank MaxContextTokens from {prevCtx} to {nextFacts.MaxContextTokens?.ToString() ?? "null"}.");
                }
            }

            foreach (var (alias, _) in prevDirect.PricingAliases)
            {
                if (IsRetired(alias)) continue;
                if (!nextDirect.PricingAliases.ContainsKey(alias)
                    && !nextDirect.ModelFacts.ContainsKey(alias))
                {
                    issues.Add($"PricingAlias '{alias}' disappeared without retirement or promotion to ModelFacts.");
                }
            }
        }
        else if ((previous.DirectApi is null) != (next.DirectApi is null))
        {
            issues.Add("Provider pack kind (DirectApi) changed.");
        }

        if (previous.SubscriptionCli is { } prevCli && next.SubscriptionCli is { } nextCli)
        {
            CheckModelsPreserved("SubscriptionCli.BuiltInModels", prevCli.BuiltInModels, nextCli.BuiltInModels, IsRetired, issues);
        }
        else if ((previous.SubscriptionCli is null) != (next.SubscriptionCli is null))
        {
            issues.Add("Provider pack kind (SubscriptionCli) changed.");
        }

        if (previous.OpenRouter is { } prevOr && next.OpenRouter is { } nextOr)
        {
            if (!string.Equals(prevOr.BaseUrl, nextOr.BaseUrl, StringComparison.OrdinalIgnoreCase))
                issues.Add($"OpenRouter BaseUrl changed from '{prevOr.BaseUrl}' to '{nextOr.BaseUrl}'.");
            CheckModelsPreserved("OpenRouter.DefaultModels", prevOr.DefaultModels, nextOr.DefaultModels, IsRetired, issues);
        }
        else if ((previous.OpenRouter is null) != (next.OpenRouter is null))
        {
            issues.Add("Provider pack kind (OpenRouter) changed.");
        }

        return new ProviderPackUpgradeResult(
            issues.Count == 0
                ? ProviderPackUpgradeOutcome.Automatic
                : ProviderPackUpgradeOutcome.ReviewRequired,
            issues);
    }

    private static void CheckTierPreserved(
        string tierName,
        string? previous,
        string? next,
        List<string> issues)
    {
        if (!string.IsNullOrWhiteSpace(previous) && string.IsNullOrWhiteSpace(next))
            issues.Add($"ModelDefaults.{tierName} ('{previous}') was removed.");
    }

    private static void CheckModelsPreserved(
        string listName,
        IReadOnlyList<string> previous,
        IReadOnlyList<string> next,
        Func<string, bool> isRetired,
        List<string> issues)
    {
        var nextSet = new HashSet<string>(next, StringComparer.OrdinalIgnoreCase);
        foreach (var model in previous)
        {
            if (!isRetired(model) && !nextSet.Contains(model))
                issues.Add($"{listName} model '{model}' was removed without explicit retirement.");
        }
    }
}
