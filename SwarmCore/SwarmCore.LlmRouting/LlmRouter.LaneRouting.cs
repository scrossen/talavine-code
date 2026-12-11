using System.Text.Json;
using Microsoft.Extensions.Logging;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.LlmRouting.Configuration;
using SwarmCore.LlmRouting.Services;

namespace SwarmCore.LlmRouting;

public partial class LlmRouter
{
    public const string LaneFailureKindExceptionDataKey = "talavine.lane_failure_kind";
    public const string LaneFailureProviderExceptionDataKey = "talavine.lane_provider";
    public const string LaneFailureModelExceptionDataKey = "talavine.lane_model";

    private bool CanUseLaneRouter(string functionType, LlmRouterOptions? options) =>
        _laneRouteSelector is not null
        && _modelCatalogProvider is not null
        && _laneInventoryBuilder is not null
        && !string.Equals(functionType, FunctionTypes.TextEmbedding, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(functionType, FunctionTypes.ImageEmbedding, StringComparison.OrdinalIgnoreCase)
        && options?.ModelRequest is null
        && !IsScoutResearchRequest(options);

    private async Task<LlmModelSelection> SelectViaLaneRouterAsync(
        string functionType,
        LlmCallContext context,
        bool requiresVision,
        LlmRouterOptions? options)
    {
        var ct = options?.RequestCancellationToken ?? CancellationToken.None;
        ct.ThrowIfCancellationRequested();

        var gateState = _laneFrontierGate?.Evaluate(options?.SessionId, options?.TurnId)
                        ?? new LaneFrontierGateState(false, false);
        var isFrontierGated = gateState.IsFrontierRequired
                              || options?.RequiredTier == ModelScoutTier.Frontier
                              || options?.TaskDemand?.Complexity == LlmTaskComplexity.HighStakes;

        var lane = FunctionLaneMap.Resolve(functionType, options?.TaskDemand, isFrontierGated);
        var laneSettings = _lanePreferenceStore is not null
            ? await _lanePreferenceStore.GetAsync(ct).ConfigureAwait(false)
            : new LlmLaneSettingsSnapshot();

        var hasExplicitProvider = !string.IsNullOrWhiteSpace(options?.OverrideProvider);
        var hasExplicitModel = !string.IsNullOrWhiteSpace(options?.OverrideModel);
        string? providerConstraint = null;
        LlmLaneRouteOverride? explicitOverride = null;
        var explicitIsUserChatPick = false;
        var isConfiguredLaneOverride = false;

        if (hasExplicitProvider && hasExplicitModel)
        {
            explicitOverride = new LlmLaneRouteOverride(
                ResolveRegisteredProviderName(options!.OverrideProvider!.Trim()),
                options.OverrideModel!.Trim());
            explicitIsUserChatPick = options.OverrideProvenance is LlmOverrideProvenance.User
                or LlmOverrideProvenance.Profile;
        }
        else if (hasExplicitProvider && !hasExplicitModel)
        {
            providerConstraint = ResolveRegisteredProviderName(options!.OverrideProvider!.Trim());
        }
        else if (laneSettings.GetOverride(lane) is { } configuredLaneOverride)
        {
            explicitOverride = new LlmLaneRouteOverride(
                ResolveRegisteredProviderName(configuredLaneOverride.Provider),
                configuredLaneOverride.Model);
            explicitIsUserChatPick = true;
            isConfiguredLaneOverride = true;
        }
        else if (!laneSettings.AutomaticModeEnabled)
        {
            var blockedMessage =
                $"Automatic AI model selection is turned off and no model is chosen for {FunctionLaneMap.DisplayName(lane)}.";
            var emptyResult = new LaneRouteSelectionResult
            {
                FailureKind = LaneRouteFailureKind.ProviderDisabled,
                FailureMessage = blockedMessage,
            };
            if (isFrontierGated && _laneFrontierGate is not null)
            {
                throw _laneFrontierGate.BuildBlockedException(
                    options?.SessionId,
                    functionType,
                    emptyResult,
                    []);
            }
            var blocked = new LlmRouteSelectionBlockedException(blockedMessage);
            blocked.Data[LaneFailureKindExceptionDataKey] = LaneRouteFailureKind.ProviderDisabled.ToString();
            throw blocked;
        }

        var inventory = await _laneInventoryBuilder!.BuildAsync(ct).ConfigureAwait(false);
        var catalog = _modelCatalogProvider!.Current;
        if (explicitOverride is not null
            && !isConfiguredLaneOverride
            && options?.OverrideProvenance is not (LlmOverrideProvenance.User
                or LlmOverrideProvenance.Calibration
                or LlmOverrideProvenance.Benchmark))
        {
            var overrideProvider = explicitOverride.Provider;
            var activeLocalDefault = inventory.FirstOrDefault(item =>
                item.IsEnabled
                && item.IsAuthenticated
                && !item.IsInCooldown
                && item.IsLocal
                && !item.IsLanNode
                && !OllamaProviderFamily.IsLanNode(item.Provider)
                && item.IsActiveLocalDefault
                && catalog.Find(item.Provider, item.Model) is not { Blocked: true }
                && string.Equals(
                    ResolveRegisteredProviderName(item.Provider),
                    overrideProvider,
                    StringComparison.OrdinalIgnoreCase));
            if (activeLocalDefault is not null)
            {
                var matches = OllamaProviderFamily.IsOllamaFamily(overrideProvider)
                    ? OllamaProviderFamily.ModelTagEquals(explicitOverride.Model, activeLocalDefault.Model)
                    : string.Equals(explicitOverride.Model.Trim(), activeLocalDefault.Model.Trim(), StringComparison.OrdinalIgnoreCase);
                if (!matches)
                {
                    _logger.LogInformation(
                        "Converged non-user local override {Provider}/{Requested} to active local default {Active}",
                        overrideProvider,
                        explicitOverride.Model,
                        activeLocalDefault.Model);
                    explicitOverride = new LlmLaneRouteOverride(overrideProvider, activeLocalDefault.Model);
                }
            }
        }
        if (!string.IsNullOrWhiteSpace(providerConstraint))
        {
            inventory = inventory
                .Where(item => string.Equals(
                    ResolveRegisteredProviderName(item.Provider),
                    providerConstraint,
                    StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var onBattery = _systemActivity?.Current().Power == PowerSource.Battery;
        var request = new LaneRouteSelectionRequest
        {
            Lane = lane,
            ExplicitOverride = explicitOverride,
            ExplicitOverrideIsUserChatPick = explicitIsUserChatPick,
            PrivacyClass = context.PrivacyClass,
            RequiresTools = options?.RequiresToolUse == true,
            RequiresVision = requiresVision,
            MinimumContextTokens = options?.MinimumContextTokens,
            RequireFrontier = isFrontierGated,
            AllowDegradedOnce = gateState.AllowDegradedOnce,
            OnBatteryPower = onBattery,
            MaxCandidates = 4,
        };

        var result = _laneRouteSelector!.Select(request, catalog, inventory);
        if (!result.IsSuccess)
        {
            throw CreateLaneSelectionBlockedException(
                functionType,
                options?.SessionId,
                explicitOverride,
                isFrontierGated,
                result,
                inventory);
        }

        var primary = result.Candidates[0];
        var primaryProvider = ResolveRegisteredProviderName(primary.Provider);
        var primaryEntry = catalog.Find(primaryProvider, primary.Model);
        var primaryInventory = inventory.FirstOrDefault(item =>
            string.Equals(ResolveRegisteredProviderName(item.Provider), primaryProvider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.Model, primary.Model, StringComparison.OrdinalIgnoreCase));

        LaneRouteCandidate? fallback = result.AllowTransientFailover
                                       && options?.DisableFallback != true
                                       && result.Candidates.Count > 1
            ? result.Candidates[1]
            : null;
        var fallbackProvider = fallback is not null
            ? ResolveRegisteredProviderName(fallback.Provider)
            : null;
        var fallbackEntry = fallback is not null && fallbackProvider is not null
            ? catalog.Find(fallbackProvider, fallback.Model)
            : null;

        var executionSettings = BuildLaneExecutionSettings(primary.Settings);
        var isPinned = !result.AllowTransientFailover
                       || explicitOverride is not null
                       || (providerConstraint is not null && fallback is null);
        var correlationId = Guid.NewGuid().ToString("N");

        var selection = new LlmModelSelection
        {
            Provider = primaryProvider,
            Model = primary.Model,
            FallbackProvider = fallbackProvider,
            FallbackModel = fallback?.Model,
            IsDefault = explicitOverride is null,
            IsUserPinned = isPinned,
            Reason = primary.Reason,
            ExecutionSettings = executionSettings,
            AllowPreferenceMaterialization = false,
            Context = context,
            AuditCorrelationId = correlationId,
            SupportsToolUse = primaryEntry?.SupportsTools ?? primaryInventory?.SupportsTools ?? true,
            SupportsStructuredOutput = true,
            MaxContextTokens = primaryEntry?.MaxContextTokens ?? primaryInventory?.MaxContextTokens,
            CapabilityEvidenceSource = $"website-catalog:{catalog.CatalogVersion}",
            CapabilityScore = ScoreForTier(primary.Tier),
            CapabilityEvidenceKind = ModelScoutCapabilityEvidenceKind.CatalogPrior,
            RequiredTier = isFrontierGated ? ModelScoutTier.Frontier : ToModelScoutTier(primary.Tier),
            BlockWeakerPolicyFallback = isFrontierGated && !gateState.AllowDegradedOnce,
            FallbackSupportsToolUse = fallbackEntry?.SupportsTools ?? (fallback is not null ? true : null),
            FallbackMaxContextTokens = fallbackEntry?.MaxContextTokens,
            FallbackCapabilityScore = fallback is not null ? ScoreForTier(fallback.Tier) : null,
            SelectedByLaneRouter = true,
        };

        ModelScoutExecutionAdmission.AdmitExactConstraint(
            functionType,
            selection,
            explicitOverride is not null ? "exact-user" : "manual");

        if (isFrontierGated)
        {
            _laneFrontierGate?.ClearUnavailable(options?.SessionId);
        }

        _logger.LogDebug(
            "LaneRouter selected {Provider}/{Model} (tier={Tier}, lane={Lane}, failover={Failover}, catalog={CatalogVersion}) for {FunctionType}",
            selection.Provider,
            selection.Model,
            primary.Tier,
            lane,
            selection.FallbackProvider is not null ? $"{selection.FallbackProvider}/{selection.FallbackModel}" : "none",
            catalog.CatalogVersion,
            functionType);

        return selection;
    }

    private LlmRouteSelectionBlockedException CreateLaneSelectionBlockedException(
        string functionType,
        string? sessionId,
        LlmLaneRouteOverride? explicitOverride,
        bool isFrontierGated,
        LaneRouteSelectionResult result,
        IReadOnlyList<LaneAvailableModel> inventory)
    {
        LlmRouteSelectionBlockedException exception;
        if ((isFrontierGated || result.FailureKind == LaneRouteFailureKind.FrontierGateBlocked)
            && _laneFrontierGate is not null)
        {
            exception = _laneFrontierGate.BuildBlockedException(sessionId, functionType, result, inventory);
        }
        else
        {
            exception = new LlmRouteSelectionBlockedException(
                string.IsNullOrWhiteSpace(result.FailureMessage)
                    ? $"No AI route is available for {FunctionLaneMap.DisplayName(FunctionLaneMap.Resolve(functionType))}."
                    : result.FailureMessage);
        }

        exception.Data[LaneFailureKindExceptionDataKey] = result.FailureKind.ToString();
        if (explicitOverride is not null)
        {
            exception.Data[LaneFailureProviderExceptionDataKey] = explicitOverride.Provider;
            exception.Data[LaneFailureModelExceptionDataKey] = explicitOverride.Model;
        }
        return exception;
    }

    private static Dictionary<string, object>? BuildLaneExecutionSettings(
        IReadOnlyDictionary<string, JsonElement>? settings)
    {
        if (settings is null || settings.Count == 0)
        {
            return null;
        }

        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in settings)
        {
            if (ConvertCatalogJsonValue(value) is { } converted)
            {
                result[key] = converted;
            }
        }
        return result.Count > 0 ? result : null;
    }

    private static object? ConvertCatalogJsonValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when element.TryGetInt64(out var i) => i,
        JsonValueKind.Number when element.TryGetDecimal(out var d) => d,
        JsonValueKind.Number => element.GetDouble(),
        JsonValueKind.String => element.GetString(),
        _ => null,
    };

    private static decimal ScoreForTier(LlmModelTier tier) => tier switch
    {
        LlmModelTier.Frontier => 95m,
        LlmModelTier.Balanced => 80m,
        _ => 65m,
    };

    private static ModelScoutTier ToModelScoutTier(LlmModelTier tier) => tier switch
    {
        LlmModelTier.Frontier => ModelScoutTier.Frontier,
        LlmModelTier.Balanced => ModelScoutTier.Balanced,
        _ => ModelScoutTier.Economy,
    };
}
