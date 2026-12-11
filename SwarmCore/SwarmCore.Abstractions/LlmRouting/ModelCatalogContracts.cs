using System.Text.Json;

namespace SwarmCore.Abstractions.LlmRouting;

/// <summary>
/// Work lanes that collapse dozens of granular function routes into three
/// user-understandable jobs plus immutable vector embeddings.
/// </summary>
public enum LlmWorkLane
{
    /// <summary>Quiet inbox enrichment, triage, extraction, and periodic upkeep.</summary>
    Background = 0,

    /// <summary>Everyday interactive chat (Tala and general questions).</summary>
    Chat = 1,

    /// <summary>High-stakes Matters dossier analysis, complex planning, and coding.</summary>
    Deep = 2,

    /// <summary>Semantic indexing and search vectors governed strictly by <see cref="IEmbeddingModelPin"/>.</summary>
    Embedding = 3,
}

/// <summary>Broad capability tier published by the model catalog or inferred from provider facts.</summary>
public enum LlmModelTier
{
    Economy = 0,
    Balanced = 1,
    Frontier = 2,
}

/// <summary>Canonical execution channel kinds used in the website model catalog.</summary>
public static class ModelCatalogRouteKind
{
    public const string Local = "local";
    public const string SubscriptionCli = "subscription-cli";
    public const string DirectApi = "api";

    public static bool IsKnown(string? routeKind) =>
        string.Equals(routeKind, Local, StringComparison.OrdinalIgnoreCase)
        || string.Equals(routeKind, SubscriptionCli, StringComparison.OrdinalIgnoreCase)
        || string.Equals(routeKind, DirectApi, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Recommended default local artifacts for specialized local jobs.</summary>
public sealed record ModelCatalogLocalDefaults(
    string Embedding = "nomic-embed-text",
    string Vision = "gemma4:12b-mlx");

/// <summary>Single model recommendation or block entry published by the website catalog.</summary>
public sealed record ModelCatalogEntry
{
    public string Provider { get; init; } = "";
    public string Model { get; init; } = "";
    public string RouteKind { get; init; } = "";
    public LlmModelTier Tier { get; init; } = LlmModelTier.Balanced;
    public int Priority { get; init; }
    public int RequiredMemoryGb { get; init; }
    public bool RecommendedLocalPull { get; init; }
    public decimal SubscriptionWeight { get; init; }
    public bool? SupportsTools { get; init; }
    public bool? SupportsVision { get; init; }
    public int? MaxContextTokens { get; init; }
    public bool Blocked { get; init; }
    public string? BlockReason { get; init; }
    public IReadOnlyDictionary<string, JsonElement> Settings { get; init; } =
        new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Website-published (with bundled offline fallback) model catalog document.</summary>
public sealed record ModelCatalogDocument
{
    public int SchemaVersion { get; init; } = 2;
    public string CatalogVersion { get; init; } = "";
    public string CatalogSha256 { get; init; } = "";
    public DateTime PublishedAtUtc { get; init; }
    public ModelCatalogLocalDefaults LocalDefaults { get; init; } = new();
    public IReadOnlyList<ModelCatalogEntry> Models { get; init; } = [];

    /// <summary>Returns the matching catalog entry for an exact provider and model, if listed.</summary>
    public ModelCatalogEntry? Find(string? provider, string? model)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        var normalizedProvider = OllamaProviderFamily.CanonicalCatalogName(provider.Trim());
        var normalizedModel = model.Trim();
        var models = Models ?? [];
        for (var i = 0; i < models.Count; i++)
        {
            var entry = models[i];
            if (string.Equals(entry.Provider, normalizedProvider, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.Model, normalizedModel, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        // Fall back to base model ID when CLI model carries an effort suffix (e.g. codex-cli:default@high).
        var effortIndex = normalizedModel.IndexOf('@');
        if (effortIndex > 0)
        {
            var baseModel = normalizedModel[..effortIndex].TrimEnd();
            for (var i = 0; i < models.Count; i++)
            {
                var entry = models[i];
                if (string.Equals(entry.Provider, normalizedProvider, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(entry.Model, baseModel, StringComparison.OrdinalIgnoreCase))
                {
                    return entry;
                }
            }
        }

        return null;
    }
}

/// <summary>Supplies the cached or bundled website model catalog without blocking foreground chat.</summary>
public interface IModelCatalogProvider
{
    /// <summary>Current validated catalog (immediately available at startup from bundle or cache).</summary>
    ModelCatalogDocument Current { get; }

    /// <summary>UTC timestamp of the last successful HTTP refresh in this process, if any.</summary>
    DateTime? LastRefreshedUtc { get; }

    /// <summary>Fetches and validates the latest catalog from the website, retaining <see cref="Current"/> on failure.</summary>
    Task<ModelCatalogDocument> RefreshAsync(CancellationToken ct = default);
}

/// <summary>User-configured provider/model override for a single work lane.</summary>
public sealed record LlmLaneRouteOverride(string Provider, string Model);

/// <summary>User routing configuration across automatic mode and the three editable lanes.</summary>
public sealed record LlmLaneSettingsSnapshot(
    bool AutomaticModeEnabled = true,
    LlmLaneRouteOverride? Background = null,
    LlmLaneRouteOverride? Chat = null,
    LlmLaneRouteOverride? Deep = null,
    string? Revision = null)
{
    public LlmLaneRouteOverride? GetOverride(LlmWorkLane lane) => lane switch
    {
        LlmWorkLane.Background => Background,
        LlmWorkLane.Chat => Chat,
        LlmWorkLane.Deep => Deep,
        _ => null,
    };

    public LlmLaneSettingsSnapshot WithOverride(LlmWorkLane lane, LlmLaneRouteOverride? route) => lane switch
    {
        LlmWorkLane.Background => this with { Background = Normalize(route) },
        LlmWorkLane.Chat => this with { Chat = Normalize(route) },
        LlmWorkLane.Deep => this with { Deep = Normalize(route) },
        _ => this,
    };

    private static LlmLaneRouteOverride? Normalize(LlmLaneRouteOverride? route) =>
        route is null || string.IsNullOrWhiteSpace(route.Provider) || string.IsNullOrWhiteSpace(route.Model)
            ? null
            : new LlmLaneRouteOverride(route.Provider.Trim(), route.Model.Trim());
}

/// <summary>Profile-scoped persistence for the simplified automatic/3-lane routing settings.</summary>
public interface ILlmLanePreferenceStore
{
    event EventHandler? Changed { add { } remove { } }
    Task<LlmLaneSettingsSnapshot> GetAsync(CancellationToken ct = default);
    Task SaveAsync(LlmLaneSettingsSnapshot snapshot, CancellationToken ct = default);
    Task<LlmLaneSettingsSnapshot> UpdateAsync(
        Func<LlmLaneSettingsSnapshot, LlmLaneSettingsSnapshot> mutator,
        CancellationToken ct = default);
}

/// <summary>Unified failure classification distinguishing transient failover from user action required.</summary>
public enum LaneRouteFailureKind
{
    None = 0,
    Transient = 1,
    ProviderDisabled = 2,
    AuthRequired = 3,
    Incompatible = 4,
    FrontierGateBlocked = 5,
    NoReachableRoute = 6,
}

public static class LaneRouteFailureKindExtensions
{
    /// <summary>True when retries and silent failover must stop and let the user decide.</summary>
    public static bool IsUserActionRequired(this LaneRouteFailureKind kind) => kind is
        LaneRouteFailureKind.ProviderDisabled
        or LaneRouteFailureKind.AuthRequired
        or LaneRouteFailureKind.Incompatible
        or LaneRouteFailureKind.FrontierGateBlocked
        or LaneRouteFailureKind.NoReachableRoute;
}

/// <summary>Live runtime snapshot of a single provider/model route supplied to <see cref="ILaneRouteSelector"/>.</summary>
public sealed record LaneAvailableModel
{
    public required string Provider { get; init; }
    public required string Model { get; init; }
    public string RouteKind { get; init; } = "";
    public bool IsEnabled { get; init; }
    public bool IsAuthenticated { get; init; }
    public bool IsInCooldown { get; init; }
    public bool IsLocal { get; init; }
    public bool IsLanNode { get; init; }
    public bool IsActiveLocalDefault { get; init; }
    public bool? SupportsTools { get; init; }
    public bool? SupportsVision { get; init; }
    public int? MaxContextTokens { get; init; }
    public double? ObservedLatencyMs { get; init; }
    public int InFlightCount { get; init; }
    public int? AvailableMemoryGb { get; init; }
    public string? ProviderBlockDetail { get; init; }
}

/// <summary>Ranked executable candidate selected for a turn or job.</summary>
public sealed record LaneRouteCandidate(
    string Provider,
    string Model,
    string RouteKind,
    LlmModelTier Tier,
    string Reason,
    IReadOnlyDictionary<string, JsonElement>? Settings = null);

/// <summary>Single request envelope evaluated by <see cref="ILaneRouteSelector"/>.</summary>
public sealed record LaneRouteSelectionRequest
{
    public required LlmWorkLane Lane { get; init; }
    public LlmLaneRouteOverride? ExplicitOverride { get; init; }
    public bool ExplicitOverrideIsUserChatPick { get; init; }
    public LlmPrivacyClass PrivacyClass { get; init; } = LlmPrivacyClass.Unspecified;
    public bool RequiresTools { get; init; }
    public bool RequiresVision { get; init; }
    public int? MinimumContextTokens { get; init; }
    public bool RequireFrontier { get; init; }
    public bool AllowDegradedOnce { get; init; }
    public bool OnBatteryPower { get; init; }
    public int MaxCandidates { get; init; } = 3;
}

/// <summary>Deterministic routing outcome: either ordered candidates or an explicit block reason.</summary>
public sealed record LaneRouteSelectionResult
{
    public IReadOnlyList<LaneRouteCandidate> Candidates { get; init; } = [];
    public bool AllowTransientFailover { get; init; }
    public LaneRouteFailureKind FailureKind { get; init; } = LaneRouteFailureKind.None;
    public string? FailureMessage { get; init; }
    public LaneRouteCandidate? BestAvailableFallback { get; init; }
    public LaneRouteCandidate? SuggestedFrontierUpgrade { get; init; }

    public bool IsSuccess => Candidates.Count > 0 && FailureKind == LaneRouteFailureKind.None;
}

/// <summary>Pure deterministic lane selector replacing multi-advisor and benchmark proof arbitration.</summary>
public interface ILaneRouteSelector
{
    LaneRouteSelectionResult Select(
        LaneRouteSelectionRequest request,
        ModelCatalogDocument catalog,
        IReadOnlyList<LaneAvailableModel> inventory);
}

/// <summary>Assembles a non-blocking runtime inventory snapshot for <see cref="ILaneRouteSelector"/>.</summary>
public interface ILaneInventorySnapshotBuilder
{
    Task<IReadOnlyList<LaneAvailableModel>> BuildAsync(CancellationToken ct = default);
}

/// <summary>Conversation-scoped frontier-quality requirement state.</summary>
public sealed record LaneFrontierGateState(
    bool IsFrontierRequired,
    bool AllowDegradedOnce,
    string ScopeLabel = "this workspace");

/// <summary>Queries and records host frontier-quality gate state without coupling SwarmCore to host UI types.</summary>
public interface ILaneFrontierGateQuery
{
    LaneFrontierGateState Evaluate(string? sessionId, string? turnId);

    void ClearUnavailable(string? sessionId) { }

    LlmRouteSelectionBlockedException BuildBlockedException(
        string? sessionId,
        string functionType,
        LaneRouteSelectionResult result,
        IReadOnlyList<LaneAvailableModel> inventory) =>
        new(string.IsNullOrWhiteSpace(result.FailureMessage)
            ? "No frontier AI model is available right now."
            : result.FailureMessage);
}
