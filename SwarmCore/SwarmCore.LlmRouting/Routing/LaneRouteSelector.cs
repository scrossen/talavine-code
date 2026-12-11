using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.LlmRouting.Configuration;
using SwarmCore.LlmRouting.ProviderPacks;

namespace SwarmCore.LlmRouting.Routing;

/// <summary>
/// Pure, deterministic route selector for Model Scout v2. Collapses multi-advisor
/// voting, survival sets, and on-device proof gates into one single-pass decision.
/// </summary>
public sealed class LaneRouteSelector : ILaneRouteSelector
{
    public LaneRouteSelectionResult Select(
        LaneRouteSelectionRequest request,
        ModelCatalogDocument catalog,
        IReadOnlyList<LaneAvailableModel> inventory)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(inventory);

        if (request.Lane == LlmWorkLane.Embedding)
        {
            return new LaneRouteSelectionResult
            {
                FailureKind = LaneRouteFailureKind.Incompatible,
                FailureMessage = "Embedding requests use the pinned local embedding model rather than chat lane routing.",
            };
        }

        if (request.ExplicitOverride is { } explicitOverride
            && !string.IsNullOrWhiteSpace(explicitOverride.Provider)
            && !string.IsNullOrWhiteSpace(explicitOverride.Model))
        {
            return SelectExplicit(request, catalog, inventory, explicitOverride);
        }

        return SelectAutomatic(request, catalog, inventory);
    }

    private static LaneRouteSelectionResult SelectExplicit(
        LaneRouteSelectionRequest request,
        ModelCatalogDocument catalog,
        IReadOnlyList<LaneAvailableModel> inventory,
        LlmLaneRouteOverride target)
    {
        var provider = target.Provider.Trim();
        var model = target.Model.Trim();
        var catalogEntry = catalog.Find(provider, model);

        var exact = inventory.FirstOrDefault(item =>
            string.Equals(item.Provider?.Trim(), provider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.Model?.Trim(), model, StringComparison.OrdinalIgnoreCase));
        var providerSample = exact ?? inventory.FirstOrDefault(item =>
            string.Equals(item.Provider?.Trim(), provider, StringComparison.OrdinalIgnoreCase));

        if (providerSample is null)
        {
            return new LaneRouteSelectionResult
            {
                FailureKind = LaneRouteFailureKind.ProviderDisabled,
                FailureMessage = $"{SubscriptionCliCatalog.FriendlyProviderName(provider)} is not available or is turned off.",
            };
        }

        if (!providerSample.IsEnabled)
        {
            return new LaneRouteSelectionResult
            {
                FailureKind = LaneRouteFailureKind.ProviderDisabled,
                FailureMessage = string.IsNullOrWhiteSpace(providerSample.ProviderBlockDetail)
                    ? $"{SubscriptionCliCatalog.FriendlyProviderName(provider)} is turned off."
                    : providerSample.ProviderBlockDetail,
            };
        }

        if (!providerSample.IsAuthenticated)
        {
            return new LaneRouteSelectionResult
            {
                FailureKind = LaneRouteFailureKind.AuthRequired,
                FailureMessage = string.IsNullOrWhiteSpace(providerSample.ProviderBlockDetail)
                    ? $"{SubscriptionCliCatalog.FriendlyProviderName(provider)} needs sign-in or an API key."
                    : providerSample.ProviderBlockDetail,
            };
        }

        if (catalogEntry is { Blocked: true })
        {
            return new LaneRouteSelectionResult
            {
                FailureKind = LaneRouteFailureKind.Incompatible,
                FailureMessage = string.IsNullOrWhiteSpace(catalogEntry.BlockReason)
                    ? $"{provider}/{model} is blocked by the website model catalog."
                    : catalogEntry.BlockReason,
            };
        }

        var routeKind = ResolveRouteKind(provider, exact?.RouteKind ?? providerSample.RouteKind, catalogEntry);
        var isLocal = exact?.IsLocal
                      ?? (providerSample.IsLocal || string.Equals(routeKind, ModelCatalogRouteKind.Local, StringComparison.OrdinalIgnoreCase));
        var isLanNode = exact?.IsLanNode
                        ?? (providerSample.IsLanNode || OllamaProviderFamily.IsLanNode(provider));

        if (isLocal && exact is null)
        {
            return new LaneRouteSelectionResult
            {
                FailureKind = LaneRouteFailureKind.NoReachableRoute,
                FailureMessage = $"{provider}/{model} is not currently installed or reachable.",
            };
        }

        if (isLocal && !isLanNode
            && catalogEntry is { RequiredMemoryGb: > 0 }
            && providerSample.AvailableMemoryGb is > 0
            && catalogEntry.RequiredMemoryGb > providerSample.AvailableMemoryGb.Value)
        {
            return new LaneRouteSelectionResult
            {
                FailureKind = LaneRouteFailureKind.Incompatible,
                FailureMessage = $"{provider}/{model} requires about {catalogEntry.RequiredMemoryGb} GB of memory ({providerSample.AvailableMemoryGb.Value:F0} GB available).",
            };
        }

        if (request.PrivacyClass == LlmPrivacyClass.LocalOnly && !isLocal)
        {
            return new LaneRouteSelectionResult
            {
                FailureKind = LaneRouteFailureKind.Incompatible,
                FailureMessage = $"{provider}/{model} is a cloud model and cannot be used for a LocalOnly request.",
            };
        }

        var supportsVision = MergeNullableCapability(exact?.SupportsVision, catalogEntry?.SupportsVision);
        if (request.RequiresVision && supportsVision == false)
        {
            return new LaneRouteSelectionResult
            {
                FailureKind = LaneRouteFailureKind.Incompatible,
                FailureMessage = $"{provider}/{model} does not support vision inputs.",
            };
        }

        var supportsTools = MergeNullableCapability(
            exact?.SupportsTools,
            catalogEntry?.SupportsTools,
            defaultIfCli: SubscriptionCliCatalog.IsSubscriptionCliProvider(provider) ? true : null);
        if (request.RequiresTools && supportsTools == false)
        {
            return new LaneRouteSelectionResult
            {
                FailureKind = LaneRouteFailureKind.Incompatible,
                FailureMessage = $"{provider}/{model} does not support tool calling.",
            };
        }

        var maxContext = ResolveMaxContext(exact?.MaxContextTokens, catalogEntry?.MaxContextTokens);
        if (request.MinimumContextTokens is > 0 && maxContext is > 0 && maxContext < request.MinimumContextTokens)
        {
            return new LaneRouteSelectionResult
            {
                FailureKind = LaneRouteFailureKind.Incompatible,
                FailureMessage = $"{provider}/{model} context window ({maxContext:N0} tokens) is smaller than required ({request.MinimumContextTokens.Value:N0}).",
            };
        }

        var tier = ResolveTier(provider, model, routeKind, catalogEntry);
        var candidate = new LaneRouteCandidate(
            provider,
            model,
            routeKind,
            tier,
            Reason: request.ExplicitOverrideIsUserChatPick
                ? "Explicit user chat pick"
                : $"Configured {FunctionLaneMap.DisplayName(request.Lane)} route",
            Settings: catalogEntry is { Settings.Count: > 0 } ? catalogEntry.Settings : null);

        var requiresFrontier = (request.RequireFrontier || request.Lane == LlmWorkLane.Deep) && !request.AllowDegradedOnce;
        if (requiresFrontier && !IsAdmittedFrontierForExplicitPick(provider, model, tier, request.ExplicitOverrideIsUserChatPick))
        {
            var suggestedUpgrade = FindSuggestedFrontierUpgrade(provider, catalog, inventory);
            return new LaneRouteSelectionResult
            {
                FailureKind = LaneRouteFailureKind.FrontierGateBlocked,
                FailureMessage = $"{SubscriptionCliCatalog.FriendlyProviderName(provider)} ({model}) does not meet the frontier requirement for {FunctionLaneMap.DisplayName(request.Lane)}.",
                BestAvailableFallback = candidate,
                SuggestedFrontierUpgrade = suggestedUpgrade,
            };
        }

        return new LaneRouteSelectionResult
        {
            Candidates = [candidate],
            AllowTransientFailover = false,
            FailureKind = LaneRouteFailureKind.None,
        };
    }

    private static LaneRouteSelectionResult SelectAutomatic(
        LaneRouteSelectionRequest request,
        ModelCatalogDocument catalog,
        IReadOnlyList<LaneAvailableModel> inventory)
    {
        var maxCandidates = Math.Max(1, request.MaxCandidates);
        var eligible = new List<EvaluatedCandidate>();
        var providersWithActiveLocalDefault = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in inventory)
        {
            if (string.IsNullOrWhiteSpace(item.Provider)
                || string.IsNullOrWhiteSpace(item.Model)
                || !item.IsEnabled
                || !item.IsAuthenticated
                || item.IsInCooldown)
            {
                continue;
            }

            var isLanNode = item.IsLanNode || OllamaProviderFamily.IsLanNode(item.Provider);
            if (!item.IsLocal || isLanNode || !item.IsActiveLocalDefault)
            {
                continue;
            }

            if (catalog.Find(item.Provider, item.Model) is { Blocked: true })
            {
                continue;
            }

            providersWithActiveLocalDefault.Add(item.Provider.Trim());
        }

        foreach (var item in inventory)
        {
            if (string.IsNullOrWhiteSpace(item.Provider) || string.IsNullOrWhiteSpace(item.Model))
            {
                continue;
            }

            if (!item.IsEnabled || !item.IsAuthenticated || item.IsInCooldown)
            {
                continue;
            }

            var catalogEntry = catalog.Find(item.Provider, item.Model);
            if (catalogEntry is { Blocked: true })
            {
                continue;
            }

            var routeKind = ResolveRouteKind(item.Provider, item.RouteKind, catalogEntry);
            var isLocal = item.IsLocal || string.Equals(routeKind, ModelCatalogRouteKind.Local, StringComparison.OrdinalIgnoreCase);
            var isLanNode = item.IsLanNode || OllamaProviderFamily.IsLanNode(item.Provider);
            if (isLocal
                && !isLanNode
                && !item.IsActiveLocalDefault
                && providersWithActiveLocalDefault.Contains(item.Provider.Trim()))
            {
                continue;
            }

            if (request.PrivacyClass == LlmPrivacyClass.LocalOnly && !isLocal)
            {
                continue;
            }

            var supportsVision = MergeNullableCapability(item.SupportsVision, catalogEntry?.SupportsVision);
            if (request.RequiresVision && supportsVision != true)
            {
                continue;
            }

            var supportsTools = MergeNullableCapability(
                item.SupportsTools,
                catalogEntry?.SupportsTools,
                defaultIfCli: SubscriptionCliCatalog.IsSubscriptionCliProvider(item.Provider) ? true : null);
            if (request.RequiresTools && supportsTools != true)
            {
                continue;
            }

            var maxContext = ResolveMaxContext(item.MaxContextTokens, catalogEntry?.MaxContextTokens);
            if (request.MinimumContextTokens is > 0 && maxContext is > 0 && maxContext < request.MinimumContextTokens)
            {
                continue;
            }

            if (isLocal && !isLanNode
                && catalogEntry is { RequiredMemoryGb: > 0 }
                && item.AvailableMemoryGb is > 0
                && catalogEntry.RequiredMemoryGb > item.AvailableMemoryGb.Value)
            {
                continue;
            }

            if (request.Lane == LlmWorkLane.Background && request.OnBatteryPower && isLocal && !isLanNode)
            {
                continue;
            }

            var tier = ResolveTier(item.Provider, item.Model, routeKind, catalogEntry);
            var weight = ResolveSubscriptionWeight(item.Provider, item.Model, catalogEntry);
            var priority = catalogEntry?.Priority ?? 0;

            eligible.Add(new EvaluatedCandidate(
                item,
                routeKind,
                isLocal,
                tier,
                weight,
                priority,
                catalogEntry?.Settings));
        }

        if (eligible.Count == 0)
        {
            return new LaneRouteSelectionResult
            {
                FailureKind = LaneRouteFailureKind.NoReachableRoute,
                FailureMessage = $"No enabled, reachable AI route satisfies {FunctionLaneMap.DisplayName(request.Lane)} right now.",
            };
        }

        var requireFrontier = (request.RequireFrontier || request.Lane == LlmWorkLane.Deep) && !request.AllowDegradedOnce;
        var rankedPool = requireFrontier
            ? eligible.Where(c => c.Tier == LlmModelTier.Frontier).ToList()
            : eligible;

        if (requireFrontier && rankedPool.Count == 0)
        {
            var bestFallback = RankForLane(request.Lane, eligible)
                .Select(c => ToLaneCandidate(c, request.Lane))
                .First();
            return new LaneRouteSelectionResult
            {
                FailureKind = LaneRouteFailureKind.FrontierGateBlocked,
                FailureMessage = $"No frontier AI model is available right now for {FunctionLaneMap.DisplayName(request.Lane)}.",
                BestAvailableFallback = bestFallback,
            };
        }

        var seenLocalProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = RankForLane(request.Lane, rankedPool)
            .DistinctBy(c => $"{c.Item.Provider.Trim()}\u001f{c.Item.Model.Trim()}", StringComparer.OrdinalIgnoreCase)
            .Where(c => !c.IsLocal
                        || c.Item.IsLanNode
                        || OllamaProviderFamily.IsLanNode(c.Item.Provider)
                        || seenLocalProviders.Add(c.Item.Provider.Trim()))
            .Take(maxCandidates)
            .Select(c => ToLaneCandidate(c, request.Lane))
            .ToList();

        return new LaneRouteSelectionResult
        {
            Candidates = ordered,
            AllowTransientFailover = true,
            FailureKind = LaneRouteFailureKind.None,
        };
    }

    private static IEnumerable<EvaluatedCandidate> RankForLane(
        LlmWorkLane lane,
        IEnumerable<EvaluatedCandidate> candidates)
        => lane switch
        {
            LlmWorkLane.Background => candidates
                .OrderBy(c => BackgroundBucket(c))
                .ThenBy(c => c.SubscriptionWeight)
                .ThenByDescending(c => c.Priority)
                .ThenBy(c => c.Item.InFlightCount)
                .ThenBy(c => c.Item.ObservedLatencyMs ?? double.MaxValue)
                .ThenBy(c => c.Item.Provider, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.Item.Model, StringComparer.OrdinalIgnoreCase),

            LlmWorkLane.Chat => candidates
                .OrderBy(c => ChatBucket(c))
                .ThenByDescending(c => IsSubscriptionDefaultAlias(c.Item.Provider, c.Item.Model))
                .ThenByDescending(c => c.Priority)
                .ThenBy(c => c.SubscriptionWeight)
                .ThenBy(c => c.Item.InFlightCount)
                .ThenBy(c => c.Item.ObservedLatencyMs ?? double.MaxValue)
                .ThenBy(c => c.Item.Provider, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.Item.Model, StringComparer.OrdinalIgnoreCase),

            LlmWorkLane.Deep => candidates
                .OrderBy(c => DeepBucket(c))
                .ThenByDescending(c => IsSubscriptionDefaultAlias(c.Item.Provider, c.Item.Model))
                .ThenByDescending(c => c.Tier)
                .ThenByDescending(c => c.Priority)
                .ThenBy(c => c.Item.InFlightCount)
                .ThenBy(c => c.Item.ObservedLatencyMs ?? double.MaxValue)
                .ThenBy(c => c.Item.Provider, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.Item.Model, StringComparer.OrdinalIgnoreCase),

            _ => candidates
                .OrderByDescending(c => c.Priority)
                .ThenBy(c => c.Item.InFlightCount)
                .ThenBy(c => c.Item.ObservedLatencyMs ?? double.MaxValue),
        };

    private static int BackgroundBucket(EvaluatedCandidate c)
    {
        if (c.IsLocal) return 0;
        if (IsSubscriptionCli(c.RouteKind))
        {
            if (c.Tier == LlmModelTier.Economy || c.SubscriptionWeight <= 1m) return 1;
            return c.SubscriptionWeight <= 10m ? 3 : 5;
        }
        return c.Tier == LlmModelTier.Economy ? 2 : 4;
    }

    private static int ChatBucket(EvaluatedCandidate c)
    {
        if (IsSubscriptionCli(c.RouteKind))
        {
            return c.SubscriptionWeight <= 15m ? 0 : 1;
        }
        return !c.IsLocal ? 2 : 3;
    }

    private static int DeepBucket(EvaluatedCandidate c)
    {
        if (IsSubscriptionCli(c.RouteKind)) return 0;
        return !c.IsLocal ? 1 : 2;
    }

    private static bool IsSubscriptionCli(string routeKind) =>
        string.Equals(routeKind, ModelCatalogRouteKind.SubscriptionCli, StringComparison.OrdinalIgnoreCase);

    private static bool IsAdmittedFrontierForExplicitPick(
        string provider,
        string model,
        LlmModelTier tier,
        bool isUserChatPick)
    {
        if (tier == LlmModelTier.Frontier)
        {
            return true;
        }

        // User-pinned subscription CLI `:default` aliases resolve to each CLI's frontier/auto tier.
        return isUserChatPick
               && tier != LlmModelTier.Economy
               && IsSubscriptionDefaultAlias(provider, model);
    }

    private static bool IsSubscriptionDefaultAlias(string provider, string model)
    {
        if (!SubscriptionCliCatalog.IsSubscriptionCliProvider(provider))
        {
            return false;
        }

        var baseModel = StripEffortSuffix(model);
        var defaultAlias = SubscriptionCliCatalog.DefaultModelForProvider(provider);
        return !string.IsNullOrWhiteSpace(defaultAlias)
               && string.Equals(baseModel, defaultAlias, StringComparison.OrdinalIgnoreCase);
    }

    private static string StripEffortSuffix(string model)
    {
        var trimmed = model.Trim();
        var at = trimmed.IndexOf('@');
        return at > 0 ? trimmed[..at].TrimEnd() : trimmed;
    }

    private static bool IsUnreviewedAlias(string model) =>
        model.StartsWith('~')
        || model.Contains(":free", StringComparison.OrdinalIgnoreCase)
        || model.Equals("openrouter/auto", StringComparison.OrdinalIgnoreCase);

    private static LaneRouteCandidate? FindSuggestedFrontierUpgrade(
        string provider,
        ModelCatalogDocument catalog,
        IReadOnlyList<LaneAvailableModel> inventory)
    {
        var catalogProvider = OllamaProviderFamily.CanonicalCatalogName(provider);
        var models = catalog.Models ?? [];

        var fromInventory = inventory
            .Where(i => i.IsEnabled && i.IsAuthenticated && !i.IsInCooldown
                        && string.Equals(i.Provider?.Trim(), provider, StringComparison.OrdinalIgnoreCase))
            .Select(i =>
            {
                var model = i.Model.Trim();
                var entry = catalog.Find(provider, model);
                if (entry is { Blocked: true }) return null;
                var rk = ResolveRouteKind(provider, i.RouteKind, entry);
                var tier = ResolveTier(provider, model, rk, entry);
                return tier == LlmModelTier.Frontier
                    ? new { Candidate = new LaneRouteCandidate(provider, model, rk, tier, "Available frontier model", entry is { Settings.Count: > 0 } ? entry.Settings : null), Priority = entry?.Priority ?? 0 }
                    : null;
            })
            .Where(x => x is not null)
            .OrderByDescending(x => x!.Priority)
            .FirstOrDefault();
        if (fromInventory is not null)
        {
            return fromInventory.Candidate;
        }

        if (ProviderPackCatalog.TryGet(catalogProvider, out var pack)
            && !string.IsNullOrWhiteSpace(pack?.ModelDefaults?.Frontier)
            && !IsUnreviewedAlias(pack.ModelDefaults.Frontier))
        {
            var frontierModel = pack.ModelDefaults.Frontier;
            var entry = catalog.Find(catalogProvider, frontierModel);
            if (entry is not { Blocked: true })
            {
                return new LaneRouteCandidate(
                    provider,
                    frontierModel,
                    ResolveRouteKind(provider, null, entry),
                    LlmModelTier.Frontier,
                    "Provider default frontier model",
                    entry is { Settings.Count: > 0 } ? entry.Settings : null);
            }
        }

        var fromCatalog = models
            .Where(m => string.Equals(m.Provider, catalogProvider, StringComparison.OrdinalIgnoreCase)
                        && !m.Blocked
                        && m.Tier == LlmModelTier.Frontier
                        && !IsUnreviewedAlias(m.Model))
            .OrderByDescending(m => m.Priority)
            .FirstOrDefault();
        return fromCatalog is null
            ? null
            : new LaneRouteCandidate(
                provider,
                fromCatalog.Model,
                fromCatalog.RouteKind,
                fromCatalog.Tier,
                "Catalog frontier model",
                fromCatalog.Settings is { Count: > 0 } ? fromCatalog.Settings : null);
    }

    private static string ResolveRouteKind(
        string provider,
        string? inventoryRouteKind,
        ModelCatalogEntry? catalogEntry)
    {
        if (catalogEntry is not null && ModelCatalogRouteKind.IsKnown(catalogEntry.RouteKind))
        {
            return catalogEntry.RouteKind;
        }
        if (ModelCatalogRouteKind.IsKnown(inventoryRouteKind))
        {
            return inventoryRouteKind!;
        }
        if (SubscriptionCliCatalog.IsSubscriptionCliProvider(provider))
        {
            return ModelCatalogRouteKind.SubscriptionCli;
        }
        return OllamaProviderFamily.IsOllamaFamily(provider)
            || provider.Equals("LMStudio", StringComparison.OrdinalIgnoreCase)
            || provider.Equals("LM Studio", StringComparison.OrdinalIgnoreCase)
            ? ModelCatalogRouteKind.Local
            : ModelCatalogRouteKind.DirectApi;
    }

    internal static LlmModelTier ResolveTier(
        string provider,
        string model,
        string routeKind,
        ModelCatalogEntry? catalogEntry)
    {
        if (catalogEntry is not null)
        {
            return catalogEntry.Tier;
        }

        if (ProviderPackCatalog.TryGet(provider, out var pack) && pack is not null)
        {
            if (!string.IsNullOrWhiteSpace(pack.ModelDefaults.Economy)
                && string.Equals(model, pack.ModelDefaults.Economy, StringComparison.OrdinalIgnoreCase))
            {
                return LlmModelTier.Economy;
            }
            if (!string.IsNullOrWhiteSpace(pack.ModelDefaults.Frontier)
                && string.Equals(model, pack.ModelDefaults.Frontier, StringComparison.OrdinalIgnoreCase))
            {
                return LlmModelTier.Frontier;
            }
        }

        if (SubscriptionCliCatalog.IsSubscriptionCliProvider(provider))
        {
            if (IsSubscriptionDefaultAlias(provider, model))
            {
                return LlmModelTier.Frontier;
            }

            if (model.Contains(":flash", StringComparison.OrdinalIgnoreCase)
                || model.Contains(":haiku", StringComparison.OrdinalIgnoreCase)
                || model.Contains("luna", StringComparison.OrdinalIgnoreCase)
                || model.Contains("-mini", StringComparison.OrdinalIgnoreCase)
                || model.Contains("-nano", StringComparison.OrdinalIgnoreCase))
            {
                return LlmModelTier.Economy;
            }

            if (model.Contains(":pro", StringComparison.OrdinalIgnoreCase)
                || model.Contains(":opus", StringComparison.OrdinalIgnoreCase)
                || model.Contains(":sonnet", StringComparison.OrdinalIgnoreCase)
                || model.Contains("fable", StringComparison.OrdinalIgnoreCase)
                || model.Contains("astra", StringComparison.OrdinalIgnoreCase)
                || model.Contains("sol", StringComparison.OrdinalIgnoreCase)
                || model.Contains("terra", StringComparison.OrdinalIgnoreCase))
            {
                return LlmModelTier.Frontier;
            }

            return LlmModelTier.Balanced;
        }

        if (!string.Equals(routeKind, ModelCatalogRouteKind.Local, StringComparison.OrdinalIgnoreCase))
        {
            if (model.Contains("mini", StringComparison.OrdinalIgnoreCase)
                || model.Contains("nano", StringComparison.OrdinalIgnoreCase)
                || model.Contains("flash", StringComparison.OrdinalIgnoreCase)
                || model.Contains("haiku", StringComparison.OrdinalIgnoreCase))
            {
                return LlmModelTier.Economy;
            }

            if (model.Contains("opus", StringComparison.OrdinalIgnoreCase)
                || model.StartsWith("gpt-5", StringComparison.OrdinalIgnoreCase)
                || model.Contains("/gpt-5", StringComparison.OrdinalIgnoreCase)
                || model.StartsWith("o3", StringComparison.OrdinalIgnoreCase)
                || model.StartsWith("o1", StringComparison.OrdinalIgnoreCase)
                || model.Contains("gemini-3", StringComparison.OrdinalIgnoreCase)
                || model.Contains("gemini-2.5-pro", StringComparison.OrdinalIgnoreCase)
                || model.Contains("grok-4", StringComparison.OrdinalIgnoreCase)
                || model.Contains("deepseek-r1", StringComparison.OrdinalIgnoreCase)
                || model.Contains("deepseek-reasoner", StringComparison.OrdinalIgnoreCase))
            {
                return LlmModelTier.Frontier;
            }
        }

        return LlmModelTier.Balanced;
    }

    private static decimal ResolveSubscriptionWeight(
        string provider,
        string model,
        ModelCatalogEntry? catalogEntry)
    {
        if (catalogEntry is { SubscriptionWeight: > 0 })
        {
            return catalogEntry.SubscriptionWeight;
        }
        return SubscriptionCliProviders.IsSubscriptionCliProvider(provider)
            ? ProviderPackCatalog.ResolveSubscriptionCapacityWeight(provider, model)
            : 0m;
    }

    private static bool? MergeNullableCapability(bool? primary, bool? secondary, bool? defaultIfCli = null)
    {
        if (primary == false || secondary == false) return false;
        if (primary == true || secondary == true) return true;
        return defaultIfCli;
    }

    private static int? ResolveMaxContext(int? runtimeContext, int? catalogContext)
    {
        var validRuntime = runtimeContext is > 0 ? runtimeContext : null;
        var validCatalog = catalogContext is > 0 ? catalogContext : null;
        if (validRuntime is not null && validCatalog is not null)
        {
            return Math.Min(validRuntime.Value, validCatalog.Value);
        }
        return validRuntime ?? validCatalog;
    }

    private static LaneRouteCandidate ToLaneCandidate(EvaluatedCandidate candidate, LlmWorkLane lane) =>
        new(
            candidate.Item.Provider.Trim(),
            candidate.Item.Model.Trim(),
            candidate.RouteKind,
            candidate.Tier,
            Reason: $"Automatic {FunctionLaneMap.DisplayName(lane)} choice",
            Settings: candidate.Settings is { Count: > 0 } ? candidate.Settings : null);

    private sealed record EvaluatedCandidate(
        LaneAvailableModel Item,
        string RouteKind,
        bool IsLocal,
        LlmModelTier Tier,
        decimal SubscriptionWeight,
        int Priority,
        IReadOnlyDictionary<string, System.Text.Json.JsonElement>? Settings);
}
