using System.Text.Json;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.Chat;

/// <summary>
/// Availability verdict surfaced beside a model entry in the shared chat model picker.
/// </summary>
public enum ChatModelAvailability
{
    Ready,
    Busy,
    Unavailable
}

/// <summary>
/// Filter tabs shown at the top of the shared chat model picker.
/// </summary>
public enum ChatModelPickerFilter
{
    All,
    Best,
    Pinned,
    Subscription,
    Local,
    Vision,
    Budget
}

public sealed record ChatModelProviderFacet(string Key, string Label, int Count);

/// <summary>
/// Immutable view-model for a single selectable chat model in the picker.
/// </summary>
public sealed record ChatModelPickerItem(
    string Key,
    string Label,
    string Provider,
    string Model,
    bool Vision,
    ChatModelAvailability Availability,
    string StatusLabel,
    string? StatusDetail,
    bool IsSubscription,
    bool IsLocal,
    bool IsFrontier,
    bool IsVerified,
    double? QualityScore,
    int? ContextTokens,
    string? RouteName = null,
    string? DisplayName = null,
    decimal? InputCostPerMTok = null,
    decimal? OutputCostPerMTok = null,
    string? Tier = null,
    string? ProviderKey = null,
    bool CanEnableProvider = false)
{
    public bool IsSelectable => Availability != ChatModelAvailability.Unavailable;
}

/// <summary>
/// Unavailable provider summary rendered in the collapsible footer of the picker.
/// </summary>
public sealed record ChatModelPickerUnavailableProvider(
    string Provider,
    string DisplayName,
    string Reason,
    DateTime? CooldownUntilUtc,
    bool CanEnable = false);

/// <summary>
/// Grouped section rendered inside the shared chat model picker.
/// </summary>
public sealed record ChatModelPickerSection(
    string Title,
    IReadOnlyList<ChatModelPickerItem> Items);

/// <summary>
/// Pure ranking, filtering, classification, sectioning, and pin-serialization rules
/// shared by every Swarm chat model picker.
/// </summary>
public static class ChatModelPickerModel
{
    public const string PinnedPreferenceKey = "chat.model_picker.pinned_models";

    private static readonly string[] FrontierTokens =
    [
        "opus",
        "sonnet",
        "neon",
        "gpt-5",
        "o3",
        "o4",
        "grok-4",
        "pro"
    ];

    /// <summary>
    /// Returns <see langword="false"/> for blank model ids and embedding-only models that cannot serve chat turns.
    /// </summary>
    public static bool IsChatSelectableModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return false;
        }

        return !ModelWorkloadFamilies.IsEmbeddingOnly(model);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="provider"/> represents a local runtime or LAN model server.
    /// </summary>
    public static bool IsLocalProvider(string? provider) =>
        !string.IsNullOrWhiteSpace(provider)
        && (string.Equals(provider, "Ollama", StringComparison.OrdinalIgnoreCase)
            || string.Equals(provider, "LMStudio", StringComparison.OrdinalIgnoreCase)
            || string.Equals(provider, "LlamaCpp", StringComparison.OrdinalIgnoreCase)
            || string.Equals(provider, "FoundryLocal", StringComparison.OrdinalIgnoreCase)
            || string.Equals(provider, "LanCompute", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="provider"/> routes through a subscription CLI or native coding CLI.
    /// </summary>
    public static bool IsSubscriptionProvider(string? provider) =>
        !string.IsNullOrWhiteSpace(provider)
        && (SubscriptionCliCatalog.IsSubscriptionCliProvider(provider)
            || provider.EndsWith("Native", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Identifies flagship / frontier models via pack defaults and model-family markers.
    /// </summary>
    public static bool IsFrontierModel(string provider, string model)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
        {
            return false;
        }

        if (SubscriptionCliCatalog.IsSubscriptionCliProvider(provider)
            && model.Trim().EndsWith(":default", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var normalizedCandidate = ModelDefaults.NormalizeModelId(provider, model);
        var packFrontier = ModelDefaults.Frontier(provider);
        if (!string.IsNullOrWhiteSpace(packFrontier))
        {
            var normalizedFrontier = ModelDefaults.NormalizeModelId(provider, packFrontier);
            if (string.Equals(normalizedCandidate, normalizedFrontier, StringComparison.OrdinalIgnoreCase)
                || string.Equals(model.Trim(), packFrontier.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var token in FrontierTokens)
        {
            if (normalizedCandidate.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Projects <see cref="ChatModelCandidate"/> entries into ranked <see cref="ChatModelPickerItem"/> rows.
    /// </summary>
    public static IReadOnlyList<ChatModelPickerItem> FromCandidates(
        IEnumerable<ChatModelCandidate> candidates,
        Func<ChatModelCandidate, string>? keySelector = null,
        IReadOnlySet<string>? pinnedKeys = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var items = new List<ChatModelPickerItem>();
        foreach (var candidate in candidates)
        {
            if (!IsChatSelectableModel(candidate.Model))
            {
                continue;
            }

            var key = keySelector?.Invoke(candidate) ?? $"{candidate.Provider}|{candidate.Model}";
            items.Add(new ChatModelPickerItem(
                Key: key,
                Label: $"{candidate.Provider} / {candidate.Model}",
                Provider: candidate.Provider,
                Model: candidate.Model,
                Vision: candidate.SupportsVision,
                Availability: ChatModelAvailability.Ready,
                StatusLabel: "Ready",
                StatusDetail: null,
                IsSubscription: IsSubscriptionProvider(candidate.Provider),
                IsLocal: IsLocalProvider(candidate.Provider),
                IsFrontier: IsFrontierModel(candidate.Provider, candidate.Model),
                IsVerified: candidate.IsRecommended,
                QualityScore: null,
                ContextTokens: candidate.ContextTokens,
                DisplayName: candidate.DisplayName,
                InputCostPerMTok: candidate.InputCostPerMTok,
                OutputCostPerMTok: candidate.OutputCostPerMTok,
                Tier: candidate.Tier,
                ProviderKey: candidate.Provider));
        }

        return Rank(items, pinnedKeys ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Ranks items by readiness, verification, frontier tier, measured benchmark score, subscription preference, provider, and label.
    /// </summary>
    public static IReadOnlyList<ChatModelPickerItem> Rank(
        IEnumerable<ChatModelPickerItem> items,
        IReadOnlySet<string> pinnedKeys)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(pinnedKeys);

        return items
            .OrderBy(item => AvailabilityRank(item.Availability))
            .ThenByDescending(item => item.IsVerified)
            .ThenByDescending(item => item.IsFrontier)
            .ThenByDescending(item => item.QualityScore ?? -1d)
            .ThenByDescending(item => item.IsSubscription)
            .ThenBy(item => item.Provider, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Selects top working models while capping repetition from any single provider.
    /// </summary>
    public static IReadOnlyList<ChatModelPickerItem> SelectBestWorking(
        IEnumerable<ChatModelPickerItem> items,
        int maxTotal = 5,
        int maxPerProvider = 2)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (maxTotal <= 0 || maxPerProvider <= 0)
        {
            return [];
        }

        var emptyPins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ranked = Rank(items.Where(item => item.IsSelectable), emptyPins);
        var perProviderCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var selected = new List<ChatModelPickerItem>(Math.Min(maxTotal, ranked.Count));

        foreach (var item in ranked)
        {
            var count = perProviderCounts.GetValueOrDefault(item.Provider);
            if (count >= maxPerProvider)
            {
                continue;
            }

            perProviderCounts[item.Provider] = count + 1;
            selected.Add(item);
            if (selected.Count >= maxTotal)
            {
                break;
            }
        }

        return selected;
    }

    /// <summary>
    /// Applies the active filter tab and free-text query across item fields.
    /// </summary>
    public static IReadOnlyList<ChatModelPickerItem> Filter(
        IEnumerable<ChatModelPickerItem> items,
        ChatModelPickerFilter filter,
        string? search,
        IReadOnlySet<string> pinnedKeys) =>
        Filter(items, filter, search, pinnedKeys, providerFilter: null);

    /// <summary>
    /// Applies the active filter tab, optional provider facet, and free-text query across item fields.
    /// </summary>
    public static IReadOnlyList<ChatModelPickerItem> Filter(
        IEnumerable<ChatModelPickerItem> items,
        ChatModelPickerFilter filter,
        string? search,
        IReadOnlySet<string> pinnedKeys,
        string? providerFilter)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(pinnedKeys);

        IEnumerable<ChatModelPickerItem> candidateSet = filter switch
        {
            ChatModelPickerFilter.Best => SelectBestWorking(items),
            ChatModelPickerFilter.Pinned => items.Where(item => pinnedKeys.Contains(item.Key)),
            ChatModelPickerFilter.Subscription => items.Where(item => item.IsSubscription),
            ChatModelPickerFilter.Local => items.Where(item => item.IsLocal),
            ChatModelPickerFilter.Vision => items.Where(item => item.Vision),
            ChatModelPickerFilter.Budget => items.Where(IsBudgetFriendly),
            _ => items
        };

        if (!string.IsNullOrWhiteSpace(providerFilter))
        {
            var target = providerFilter.Trim();
            candidateSet = candidateSet.Where(item =>
                string.Equals(EffectiveProviderKey(item), target, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.Provider, target, StringComparison.OrdinalIgnoreCase));
        }

        var query = search?.Trim();
        if (string.IsNullOrEmpty(query))
        {
            return candidateSet.ToList();
        }

        return candidateSet
            .Where(item => MatchesSearch(item, query))
            .ToList();
    }

    public static bool IsBudgetFriendly(ChatModelPickerItem item) =>
        item.IsSubscription
        || item.IsLocal
        || (item.InputCostPerMTok is <= 1.0m)
        || string.Equals(item.Tier, "economy", StringComparison.OrdinalIgnoreCase)
        || string.Equals(item.Tier, "fast", StringComparison.OrdinalIgnoreCase);

    public static string FriendlyProviderName(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return "Provider";
        var p = provider.Trim();
        if (p.Equals("Automatic", StringComparison.OrdinalIgnoreCase)) return "Auto";
        if (p.Equals("ClaudeCode", StringComparison.OrdinalIgnoreCase)
            || p.Equals("ClaudeCodeNative", StringComparison.OrdinalIgnoreCase)) return "Claude";
        if (p.Equals("CodexCli", StringComparison.OrdinalIgnoreCase)
            || p.Equals("CodexNative", StringComparison.OrdinalIgnoreCase)) return "ChatGPT";
        if (p.Equals("GeminiCli", StringComparison.OrdinalIgnoreCase)
            || p.Equals("GeminiNative", StringComparison.OrdinalIgnoreCase)) return "Gemini";
        if (p.Equals("GrokCli", StringComparison.OrdinalIgnoreCase)) return "Grok";
        if (p.Equals("LMStudio", StringComparison.OrdinalIgnoreCase)) return "LM Studio";
        if (p.Equals("HuggingFace", StringComparison.OrdinalIgnoreCase)) return "Hugging Face";
        if (p.Equals("LanCompute", StringComparison.OrdinalIgnoreCase)) return "LAN Compute";
        if (p.Equals("FoundryLocal", StringComparison.OrdinalIgnoreCase)) return "Foundry Local";
        return p;
    }

    public static string FriendlyModelName(ChatModelPickerItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.DisplayName))
        {
            return item.DisplayName.Trim();
        }

        return StripCliPrefix(item.Model);
    }

    public static string StripCliPrefix(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return "";
        var trimmed = model.Trim();
        foreach (var prefix in new[] { "claude-code:", "codex-cli:", "gemini-cli:", "grok-cli:" })
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && trimmed.Length > prefix.Length)
            {
                return trimmed[prefix.Length..];
            }
        }
        return trimmed;
    }

    public static string? FormatPriceSummary(ChatModelPickerItem item)
    {
        if (item.IsSubscription) return "Included";
        if (item.IsLocal) return "Free · Local";
        if (item.InputCostPerMTok is { } inCost && item.OutputCostPerMTok is { } outCost)
        {
            if (inCost == 0m && outCost == 0m) return "Free";
            return $"${FormatPerMTok(inCost)} / ${FormatPerMTok(outCost)}";
        }
        return null;
    }

    private static string FormatPerMTok(decimal cost) =>
        cost < 0.01m ? cost.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)
        : cost.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    public static IReadOnlyList<ChatModelProviderFacet> GetProviderFacets(IEnumerable<ChatModelPickerItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        return items
            .GroupBy(EffectiveProviderKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ChatModelProviderFacet(
                g.Key,
                FriendlyProviderName(g.First().Provider),
                g.Count()))
            .OrderByDescending(f => f.Count)
            .ThenBy(f => f.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string EffectiveProviderKey(ChatModelPickerItem item) =>
        !string.IsNullOrWhiteSpace(item.ProviderKey) ? item.ProviderKey : item.Provider;

    /// <summary>
    /// Groups filtered items into ordered sections (<c>Pinned</c>, <c>Best working</c>, <c>All working models</c>, or a single filtered section).
    /// </summary>
    public static IReadOnlyList<ChatModelPickerSection> BuildSections(
        IReadOnlyList<ChatModelPickerItem> allItems,
        IReadOnlyList<ChatModelPickerItem> filtered,
        ChatModelPickerFilter activeFilter,
        string? search,
        IReadOnlySet<string> pinnedKeys,
        string? providerFilter = null)
    {
        ArgumentNullException.ThrowIfNull(allItems);
        ArgumentNullException.ThrowIfNull(filtered);
        ArgumentNullException.ThrowIfNull(pinnedKeys);

        var sections = new List<ChatModelPickerSection>();
        if (filtered.Count == 0)
        {
            return sections;
        }

        if (activeFilter == ChatModelPickerFilter.All
            && string.IsNullOrWhiteSpace(search)
            && string.IsNullOrWhiteSpace(providerFilter))
        {
            var pinned = filtered.Where(item => pinnedKeys.Contains(item.Key)).ToList();
            if (pinned.Count > 0)
            {
                sections.Add(new ChatModelPickerSection("Pinned", pinned));
            }

            var bestWorking = SelectBestWorking(allItems);
            if (bestWorking.Count > 0)
            {
                sections.Add(new ChatModelPickerSection("Best working", bestWorking));
            }

            sections.Add(new ChatModelPickerSection("All working models", filtered));
            return sections;
        }

        var heading = !string.IsNullOrWhiteSpace(search)
            ? "Matches"
            : !string.IsNullOrWhiteSpace(providerFilter)
                ? $"{FriendlyProviderName(providerFilter)} models"
                : activeFilter switch
                {
                    ChatModelPickerFilter.Best => "Best working",
                    ChatModelPickerFilter.Pinned => "Pinned models",
                    ChatModelPickerFilter.Subscription => "Subscription models",
                    ChatModelPickerFilter.Local => "Local models",
                    ChatModelPickerFilter.Vision => "Vision-capable models",
                    ChatModelPickerFilter.Budget => "Free & low-cost models",
                    _ => "All working models"
                };
        sections.Add(new ChatModelPickerSection(heading, filtered));
        return sections;
    }

    /// <summary>
    /// Formats a context-window token count concisely for row metadata subtitles.
    /// </summary>
    public static string FormatTokens(int tokens)
    {
        if (tokens >= 1_000_000)
        {
            return $"{tokens / 1_000_000.0:F1}M tok";
        }

        if (tokens >= 1_000)
        {
            return $"{tokens / 1_000.0:F1}k tok";
        }

        return $"{tokens} tok";
    }

    /// <summary>
    /// Deserializes pinned model keys from persisted JSON, ignoring invalid payloads safely.
    /// </summary>
    public static HashSet<string> ParsePinnedKeys(string? raw)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return result;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<string[]>(raw);
            if (parsed is null)
            {
                return result;
            }

            foreach (var key in parsed)
            {
                var trimmed = key?.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    result.Add(trimmed);
                }
            }
        }
        catch (JsonException)
        {
            return result;
        }

        return result;
    }

    /// <summary>
    /// Serializes pinned model keys canonically for durable user-preference storage.
    /// </summary>
    public static string SerializePinnedKeys(IEnumerable<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);

        var normalized = keys
            .Where(static k => !string.IsNullOrWhiteSpace(k))
            .Select(static k => k.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static k => k, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return JsonSerializer.Serialize(normalized);
    }

    private static int AvailabilityRank(ChatModelAvailability availability) => availability switch
    {
        ChatModelAvailability.Ready => 0,
        ChatModelAvailability.Busy => 1,
        _ => 2
    };

    private static bool MatchesSearch(ChatModelPickerItem item, string query) =>
        item.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
        || item.Provider.Contains(query, StringComparison.OrdinalIgnoreCase)
        || FriendlyProviderName(item.Provider).Contains(query, StringComparison.OrdinalIgnoreCase)
        || item.Model.Contains(query, StringComparison.OrdinalIgnoreCase)
        || (item.DisplayName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || (item.Tier?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || (item.ProviderKey?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || item.Key.Contains(query, StringComparison.OrdinalIgnoreCase)
        || item.StatusLabel.Contains(query, StringComparison.OrdinalIgnoreCase);
}
