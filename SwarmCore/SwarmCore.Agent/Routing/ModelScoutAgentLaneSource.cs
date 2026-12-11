using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Runtime;
using SwarmCore.LlmRouting;
using SwarmCore.LlmRouting.Configuration;
using SwarmCore.LlmRouting.Routing;

namespace SwarmCore.Agent.Routing;

/// <summary>
/// Builds an ordered multi-lane route list for any <see cref="AgentTurnRequest"/> from:
/// 1) Explicit request override (if present),
/// 2) Active agent profile preference (if present),
/// 3) Model Scout's ranked eligible candidates for the turn's function/demand/capabilities,
/// 4) Healthy configured providers (with reduced-refusal channels such as Venice placed as decline fallbacks).
/// Disabled/health-disabled providers are marked with <see cref="AgentLane.DisabledReason"/> when not strict-pinned
/// so <see cref="MultiLaneAgentTurnRunner"/> can skip them visibly instead of blocking the turn.
/// </summary>
public sealed class ModelScoutAgentLaneSource(
    IServiceProvider services,
    IOptions<AgentLaneOptions>? options = null,
    ILogger<ModelScoutAgentLaneSource>? logger = null) : IAgentLaneSource
{
    public const string SelectedRouteLane = "selected";
    public const string ProfileRouteLane = "profile";
    public const string ScoutLanePrefix = "scout-";
    public const string FallbackLanePrefix = "fallback-";

    public async ValueTask<AgentLaneSet> GetLanesAsync(AgentTurnRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var opts = options?.Value ?? new AgentLaneOptions();
        var lanes = new List<AgentLane>();
        var seenRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var settingsProvider = services.GetService<ILlmSettingsProvider>();
        var providerRegistry = services.GetService<ILlmProviderRegistry>();
        var apiKeys = services.GetService<ILlmApiKeyProvider>();

        var providerSettingsByName = new Dictionary<string, LlmProviderSettings>(StringComparer.OrdinalIgnoreCase);
        if (settingsProvider is not null)
        {
            try
            {
                foreach (var row in await settingsProvider.GetAllProviderSettingsAsync().ConfigureAwait(false))
                    providerSettingsByName[row.ProviderName] = row;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogDebug(ex, "Could not enumerate provider settings for multi-lane routing.");
            }
        }

        async Task<string?> CheckProviderUnavailableReasonAsync(string providerName)
        {
            if (providerRegistry is not null && providerRegistry.GetProvider(providerName) is null)
                return $"provider '{providerName}' is not registered";

            LlmProviderSettings? row = null;
            if (!providerSettingsByName.TryGetValue(providerName, out row) && settingsProvider is not null)
            {
                try
                {
                    row = await settingsProvider.GetProviderSettingsAsync(providerName).ConfigureAwait(false);
                    if (row is not null) providerSettingsByName[providerName] = row;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogDebug(ex, "Could not read provider settings for {Provider}", providerName);
                }
            }

            if (row is null)
            {
                // If settingsProvider is present and has no row for this provider, it is not configured unless
                // an API key or subscription CLI was configured outside settings.
                if (settingsProvider is not null)
                    return $"provider '{providerName}' is not configured";
                return null;
            }

            if (!row.IsEnabled)
                return $"provider '{providerName}' is disabled";
            if (row.DisabledByHealthCheck)
                return string.IsNullOrWhiteSpace(row.HealthCheckDisabledReason)
                    ? $"provider '{providerName}' is disabled by its health check"
                    : $"provider '{providerName}' is disabled by its health check ({row.HealthCheckDisabledReason})";

            return null;
        }

        static bool IsReducedRefusalProvider(string providerName, string? modelName)
            => providerName.Equals("Venice", StringComparison.OrdinalIgnoreCase)
               || (!string.IsNullOrWhiteSpace(modelName)
                   && (modelName.Contains("uncensored", StringComparison.OrdinalIgnoreCase)
                       || modelName.Contains("abliterated", StringComparison.OrdinalIgnoreCase)));

        void TryAddLane(AgentLane lane)
        {
            var split = ModelReasoningSelection.Split(lane.Model);
            var canonicalKey = lane.Provider.Trim() + "/" + split.Model.Trim() +
                (string.IsNullOrWhiteSpace(lane.ReasoningEffort ?? split.Effort)
                    ? ""
                    : "@" + (lane.ReasoningEffort ?? split.Effort)!.Trim());
            if (!seenRoutes.Add(canonicalKey)) return;
            lanes.Add(lane);
        }

        // 1. Explicit request override
        var hasExplicitPair = !string.IsNullOrWhiteSpace(request.ProviderOverride)
                              && !string.IsNullOrWhiteSpace(request.ModelOverride);
        var strictRequestPin = request.DisableRouteFallback && hasExplicitPair;
        var explicitHealthyUserRoute = false;
        if (hasExplicitPair)
        {
            var p = request.ProviderOverride!.Trim();
            var m = request.ModelOverride!.Trim();
            var disabledReason = strictRequestPin ? null : await CheckProviderUnavailableReasonAsync(p).ConfigureAwait(false);
            var isPin = request.DisableRouteFallback || request.RouteOverrideProvenance == LlmOverrideProvenance.User;
            explicitHealthyUserRoute = isPin && disabledReason is null;
            TryAddLane(new AgentLane(SelectedRouteLane, p, m)
            {
                ReasoningEffort = request.ReasoningEffort,
                Description = "Selected model for this turn",
                Priority = -20,
                IsExplicitPin = isPin,
                RouteProvenance = request.RouteOverrideProvenance ?? LlmOverrideProvenance.User,
                DisabledReason = disabledReason,
                LocalInferenceRoute = request.LocalInferenceRoute,
                ReducedRefusal = IsReducedRefusalProvider(p, m),
                HealthKey = $"selected:{request.ConversationId}:{p}/{m}",
            });

            if (strictRequestPin)
            {
                return new AgentLaneSet
                {
                    Lanes = lanes,
                    DefaultLane = SelectedRouteLane,
                    HandOffOnRefusal = false,
                    MaxLanesPerRequest = 1,
                    UnavailableLaneCooldown = opts.UnavailableLaneCooldown,
                    HealthScope = request.ProfileIdOverride is { } strictPid
                        ? "profile:" + strictPid.ToString("D")
                        : "profile:default",
                };
            }
        }

        // 2. Active profile route
        Guid? resolvedProfileId = request.ProfileIdOverride;
        string routingFunction = FunctionTypes.AgentChat;
        if (services.GetService<IProfileResolver>() is { } profileResolver)
        {
            try
            {
                var resolved = await profileResolver.ResolveAsync(request.ConversationId, request.ProfileIdOverride, ct).ConfigureAwait(false);
                resolvedProfileId ??= resolved.Snapshot.Id;
                if (!string.IsNullOrWhiteSpace(resolved.Snapshot.RoutingFunctionType))
                    routingFunction = resolved.Snapshot.RoutingFunctionType;

                if (!string.IsNullOrWhiteSpace(resolved.Snapshot.Provider)
                    && !string.IsNullOrWhiteSpace(resolved.Snapshot.Model))
                {
                    var p = resolved.Snapshot.Provider.Trim();
                    var m = resolved.Snapshot.Model.Trim();
                    var disabledReason = await CheckProviderUnavailableReasonAsync(p).ConfigureAwait(false);
                    var isPinnedProfile = resolved.Snapshot.RouteProvenance is LlmOverrideProvenance.User
                                          or LlmOverrideProvenance.Profile;
                    TryAddLane(new AgentLane(ProfileRouteLane, p, m)
                    {
                        ReasoningEffort = request.ReasoningEffort ?? resolved.Snapshot.ReasoningEffort,
                        Description = $"Agent profile route ({resolved.Snapshot.Name})",
                        Priority = isPinnedProfile ? -10 : 30,
                        IsExplicitPin = resolved.Snapshot.RouteProvenance == LlmOverrideProvenance.Profile
                                        && disabledReason is null && request.DisableRouteFallback,
                        RouteProvenance = resolved.Snapshot.RouteProvenance,
                        DisabledReason = disabledReason,
                        ReducedRefusal = IsReducedRefusalProvider(p, m),
                        HealthKey = $"route:{p}/{m}",
                    });
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogDebug(ex, "Could not resolve agent profile for multi-lane routing in {Conversation}", request.ConversationId);
            }
        }

        // 3. Model Scout v2 lane selector (preferred), falling back to legacy IModelScout if v2 services aren't registered.
        var scoutCount = 0;
        var suppressProviderFallbackDiscovery = false;
        var laneSelector = services.GetService<ILaneRouteSelector>();
        var catalogProvider = services.GetService<IModelCatalogProvider>();
        var inventoryBuilder = services.GetService<ILaneInventorySnapshotBuilder>();

        if (!explicitHealthyUserRoute
            && laneSelector is not null
            && catalogProvider is not null
            && inventoryBuilder is not null)
        {
            var interactivity = request.RoutingInteractivity
                                ?? (request.UnattendedAgentTurn ? LlmInteractivity.Background : LlmInteractivity.UserWaiting);
            using var scoutTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (interactivity == LlmInteractivity.UserWaiting && opts.InteractiveScoutTimeout > TimeSpan.Zero)
            {
                scoutTimeoutCts.CancelAfter(opts.InteractiveScoutTimeout);
            }
            var scoutCt = scoutTimeoutCts.Token;

            try
            {
                var laneStore = services.GetService<ILlmLanePreferenceStore>();
                var laneSettings = laneStore is not null
                    ? await laneStore.GetAsync(scoutCt).ConfigureAwait(false)
                    : new LlmLaneSettingsSnapshot();
                var isFrontierRequired = request.RoutingDemand?.Complexity == LlmTaskComplexity.HighStakes
                                         || request.RoutingDemand?.Surface == LlmWorkSurface.EvidenceWorkspace;
                var lane = FunctionLaneMap.Resolve(routingFunction, request.RoutingDemand, isFrontierRequired);
                var laneOverride = laneSettings.GetOverride(lane);

                if (!laneSettings.AutomaticModeEnabled && laneOverride is null)
                {
                    suppressProviderFallbackDiscovery = true;
                }
                else
                {
                    var inventory = await inventoryBuilder.BuildAsync(scoutCt).ConfigureAwait(false);
                    var requiresVision = request.EffectiveImages.Count > 0
                                         && (request.ImageDescriptions is null || request.ImageDescriptions.Count == 0);
                    var v2Result = laneSelector.Select(
                        new LaneRouteSelectionRequest
                        {
                            Lane = lane,
                            ExplicitOverride = laneOverride,
                            ExplicitOverrideIsUserChatPick = laneOverride is not null,
                            RequireFrontier = isFrontierRequired || lane == LlmWorkLane.Deep,
                            AllowDegradedOnce = false,
                            RequiresTools = !request.HostToolsWithheld,
                            RequiresVision = requiresVision,
                            MaxCandidates = Math.Max(2, opts.MaxScoutLanes),
                        },
                        catalogProvider.Current,
                        inventory);

                    if (v2Result.FailureKind is LaneRouteFailureKind.FrontierGateBlocked
                        or LaneRouteFailureKind.ProviderDisabled)
                    {
                        suppressProviderFallbackDiscovery = true;
                    }

                    if (v2Result.IsSuccess)
                    {
                        foreach (var candidate in v2Result.Candidates)
                        {
                            var p = candidate.Provider;
                            var m = candidate.Model;
                            var disabledReason = await CheckProviderUnavailableReasonAsync(p).ConfigureAwait(false);
                            var isVenice = p.Equals("Venice", StringComparison.OrdinalIgnoreCase);
                            scoutCount++;
                            TryAddLane(new AgentLane(ScoutLanePrefix + scoutCount, p, m)
                            {
                                Description = $"Model Scout v2 ({FunctionLaneMap.DisplayName(lane)} #{scoutCount})",
                                Priority = isVenice ? 90 + scoutCount : 10 + scoutCount,
                                PreferOnDecline = isVenice || IsReducedRefusalProvider(p, m),
                                ReducedRefusal = IsReducedRefusalProvider(p, m),
                                DisabledReason = disabledReason,
                                HealthKey = $"route:{p}/{m}",
                            });
                            if (scoutCount >= Math.Max(1, opts.MaxScoutLanes)) break;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && scoutTimeoutCts.IsCancellationRequested)
            {
                logger?.LogWarning(
                    "Model Scout v2 lane selection timed out after {TimeoutSeconds:0.##}s for {Conversation}; falling back to healthy configured providers.",
                    opts.InteractiveScoutTimeout.TotalSeconds,
                    request.ConversationId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogDebug(ex, "Model Scout v2 could not select lanes for {Conversation}; falling back to healthy configured providers.", request.ConversationId);
            }
        }
        else if (!explicitHealthyUserRoute && services.GetService<IModelScout>() is { } scout)
        {
            var scoutAllowed = true;
            if (services.GetService<IModelScoutRoutingGate>() is { } gate)
            {
                try { scoutAllowed = await gate.IsAutomaticSelectionEnabledAsync(ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { scoutAllowed = true; }
            }

            if (scoutAllowed)
            {
                var interactivity = request.RoutingInteractivity
                                    ?? (request.UnattendedAgentTurn ? LlmInteractivity.Background : LlmInteractivity.UserWaiting);
                using var scoutTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (interactivity == LlmInteractivity.UserWaiting && opts.InteractiveScoutTimeout > TimeSpan.Zero)
                {
                    scoutTimeoutCts.CancelAfter(opts.InteractiveScoutTimeout);
                }
                var scoutCt = scoutTimeoutCts.Token;

                try
                {
                    var requiresVision = request.EffectiveImages.Count > 0
                                         && (request.ImageDescriptions is null || request.ImageDescriptions.Count == 0);
                    var decision = await scout.RecommendAsync(new ModelScoutRecommendationRequest
                    {
                        ModelRequest = request.ModelRequest?.Snapshot(),
                        FunctionType = routingFunction,
                        Interactivity = interactivity,
                        Tier = interactivity == LlmInteractivity.UserWaiting
                            ? ModelScoutTier.Frontier
                            : ModelScoutTier.Balanced,
                        PreferredModelConnection = ModelScoutConnectionPreference.SubscriptionFirst,
                        Demand = request.RoutingDemand,
                        RequiresToolUse = !request.HostToolsWithheld,
                        RequiresVision = requiresVision,
                        EstimatedInputTokens = Math.Max(1_000, (request.UserMessage?.Length ?? 0) / 3),
                        EstimatedOutputTokens = 2_000,
                        AuditSessionId = request.ConversationId,
                        PersistAudit = true,
                    }, scoutCt).ConfigureAwait(false);

                    var ranked = decision.Selected is { IsEligible: true } selected
                        ? new[] { selected }.Concat(decision.Candidates.Where(c => c.IsEligible && !ReferenceEquals(c, selected)))
                        : decision.Candidates.Where(c => c.IsEligible);

                    foreach (var candidate in ranked)
                    {
                        var p = candidate.Candidate.Provider;
                        var m = candidate.Candidate.Model;
                        var disabledReason = await CheckProviderUnavailableReasonAsync(p).ConfigureAwait(false);
                        var isVenice = p.Equals("Venice", StringComparison.OrdinalIgnoreCase);
                        scoutCount++;
                        TryAddLane(new AgentLane(ScoutLanePrefix + scoutCount, p, m)
                        {
                            Description = $"Model Scout #{scoutCount}",
                            Priority = isVenice ? 90 + scoutCount : 10 + scoutCount,
                            PreferOnDecline = isVenice || IsReducedRefusalProvider(p, m),
                            ReducedRefusal = IsReducedRefusalProvider(p, m),
                            DisabledReason = disabledReason,
                            HealthKey = $"route:{p}/{m}",
                        });
                        if (scoutCount >= Math.Max(1, opts.MaxScoutLanes)) break;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && scoutTimeoutCts.IsCancellationRequested)
                {
                    logger?.LogWarning(
                        "Model Scout lane ranking timed out after {TimeoutSeconds:0.##}s for {Conversation}; falling back to healthy configured providers.",
                        opts.InteractiveScoutTimeout.TotalSeconds,
                        request.ConversationId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogDebug(ex, "Model Scout could not rank lanes for {Conversation}; falling back to healthy configured providers.", request.ConversationId);
                }
            }
        }

        // 4. Healthy configured provider fallbacks (also guarantees Venice decline fallback is wired if configured)
        if (!suppressProviderFallbackDiscovery && opts.EnableProviderFallbackDiscovery && settingsProvider is not null)
        {
            try
            {
                var allRows = await settingsProvider.GetAllProviderSettingsAsync().ConfigureAwait(false);
                var isInteractiveChat = !request.UnattendedAgentTurn
                                        && request.RoutingInteractivity != LlmInteractivity.Background;
                var orderedRows = isInteractiveChat
                    ? allRows
                        .OrderBy(r => SubscriptionCliCatalog.IsSubscriptionCliProvider(r.ProviderName)
                            ? 0
                            : (LlmProviderLocalityPolicy.IsLocalProviderName(r.ProviderName) ? 2 : 1))
                        .ThenBy(r => r.Priority)
                        .ThenBy(r => r.ProviderName, StringComparer.OrdinalIgnoreCase)
                    : allRows
                        .OrderBy(r => r.Priority)
                        .ThenBy(r => r.ProviderName, StringComparer.OrdinalIgnoreCase);

                var fallbackIdx = 0;
                foreach (var row in orderedRows)
                {
                    if (!row.IsEnabled || row.DisabledByHealthCheck) continue;
                    var p = row.ProviderName;
                    if (providerRegistry is not null && providerRegistry.GetProvider(p) is null) continue;

                    // Verify credentials for non-local, non-CLI providers
                    var isCli = SubscriptionCliCatalog.IsSubscriptionCliProvider(p);
                    var isLocal = LlmProviderLocalityPolicy.IsLocalProviderName(p)
                                  || OllamaProviderFamily.IsOllamaFamily(p);
                    if (!isCli && !isLocal && apiKeys is not null)
                    {
                        var hasKey = await apiKeys.HasApiKeyAsync(p).ConfigureAwait(false);
                        if (!hasKey) continue;
                    }

                    var model = !string.IsNullOrWhiteSpace(row.DefaultModel)
                        ? row.DefaultModel.Trim()
                        : isInteractiveChat && !isLocal
                            ? ModelDefaults.Frontier(p) ?? SubscriptionCliCatalog.DefaultModelForProvider(p) ?? ModelDefaults.ForProvider(p)
                            : SubscriptionCliCatalog.DefaultModelForProvider(p) ?? ModelDefaults.ForProvider(p);
                    if (string.IsNullOrWhiteSpace(model)) continue;

                    fallbackIdx++;
                    var isVenice = p.Equals("Venice", StringComparison.OrdinalIgnoreCase);
                    TryAddLane(new AgentLane(FallbackLanePrefix + fallbackIdx, p, model)
                    {
                        Description = isVenice ? "Venice API (reduced-refusal fallback)" : $"Configured fallback ({p})",
                        Priority = isVenice ? 120 + fallbackIdx : 50 + fallbackIdx,
                        PreferOnDecline = isVenice || IsReducedRefusalProvider(p, model),
                        ReducedRefusal = IsReducedRefusalProvider(p, model),
                        HealthKey = $"route:{p}/{model}",
                    });
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogDebug(ex, "Could not append fallback provider lanes for {Conversation}.", request.ConversationId);
            }
        }

        return new AgentLaneSet
        {
            Lanes = lanes.OrderBy(l => l.Priority).ToList(),
            DefaultLane = lanes.OrderBy(l => l.Priority).FirstOrDefault(l => l.DisabledReason is null)?.Name
                          ?? lanes.OrderBy(l => l.Priority).FirstOrDefault()?.Name,
            HandOffOnRefusal = opts.HandOffOnRefusal,
            MaxLanesPerRequest = Math.Max(1, opts.MaxLanesPerRequest),
            UnavailableLaneCooldown = opts.UnavailableLaneCooldown,
            HealthScope = resolvedProfileId is { } id ? "profile:" + id.ToString("D") : "profile:default",
        };
    }
}
