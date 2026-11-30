using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCore.LlmRouting;

/// <summary>
/// Shared refusal cascade ordering for all SwarmCore agents:
/// try other standard cloud/subscription models first, then cloud reduced-refusal models,
/// then local on-device abliterated/uncensored models as the final refusal option,
/// excluding embedding models from generation fallbacks.
/// </summary>
public static class LlmRefusalCascadePolicy
{
    public static bool IsLocalProvider(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return false;
        var channel = LlmRouteSurvivalSetValidation.CanonicalExecutionChannel(provider);
        return string.Equals(channel, "ollama", StringComparison.OrdinalIgnoreCase)
            || provider.Equals("LMStudio", StringComparison.OrdinalIgnoreCase)
            || provider.Equals("FoundryLocal", StringComparison.OrdinalIgnoreCase)
            || provider.Equals("Local", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsEmbeddingModelName(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return false;
        return model.Contains("embed", StringComparison.OrdinalIgnoreCase)
            || model.Contains("bge-", StringComparison.OrdinalIgnoreCase)
            || model.Contains("e5-", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsCloudReducedRefusal(string? provider, string? model)
    {
        if (IsLocalProvider(provider)) return false;
        if (string.Equals(provider?.Trim(), "Venice", StringComparison.OrdinalIgnoreCase))
            return true;
        return !string.IsNullOrWhiteSpace(model)
            && LocalModelBehaviors.Classify(model).ReducedRefusal;
    }

    /// <summary>
    /// Refusal priority tier (lower runs first):
    /// 0 = standard cloud/subscription models,
    /// 1 = cloud reduced-refusal models,
    /// 2 = local on-device abliterated models (final backstop),
    /// 3 = local on-device uncensored models,
    /// 4 = standard local models.
    /// </summary>
    public static int RefusalTier(string? provider, string? model)
    {
        if (!IsLocalProvider(provider))
            return IsCloudReducedRefusal(provider, model) ? 1 : 0;

        var behavior = string.IsNullOrWhiteSpace(model)
            ? LocalModelBehavior.Unknown
            : LocalModelBehaviors.Classify(model).Behavior;
        return behavior switch
        {
            LocalModelBehavior.Abliterated => 2,
            LocalModelBehavior.Uncensored => 3,
            _ => 4,
        };
    }

    /// <summary>
    /// Orders candidate routes stably by <see cref="RefusalTier"/> so standard models are tried first
    /// and local abliterated models act as the final refusal option.
    /// </summary>
    public static IReadOnlyList<T> OrderForRefusal<T>(
        IEnumerable<T> candidates,
        Func<T, string?> getProvider,
        Func<T, string?> getModel)
        => candidates
            .OrderBy(item => RefusalTier(getProvider(item), getModel(item)))
            .ToArray();

    /// <summary>
    /// Selects the highest-priority untried on-device reduced-refusal model (abliterated before uncensored),
    /// skipping embedding models. Returns null when no reduced-refusal local model is available.
    /// </summary>
    public static string? SelectBestLocalAbliteratedModel(
        IEnumerable<string> installedModels,
        Func<string, bool>? isAlreadyTried = null)
    {
        return installedModels
            .Where(model => !string.IsNullOrWhiteSpace(model)
                && !IsEmbeddingModelName(model)
                && (isAlreadyTried is null || !isAlreadyTried(model)))
            .Select(model => (Model: model.Trim(), Classification: LocalModelBehaviors.Classify(model)))
            .Where(entry => entry.Classification.ReducedRefusal)
            .OrderBy(entry => entry.Classification.Behavior == LocalModelBehavior.Abliterated ? 0 : 1)
            .Select(entry => entry.Model)
            .FirstOrDefault();
    }
}
