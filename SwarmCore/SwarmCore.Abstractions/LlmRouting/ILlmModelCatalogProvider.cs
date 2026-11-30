namespace SwarmCore.Abstractions.LlmRouting;

/// <summary>A discovered catalog, never a compiled list of model names. Catalog membership does not prove inference access.</summary>
public sealed record LlmModelCatalog(IReadOnlyList<string> Models, string Source)
{
    /// <summary>Safe explanation when discovery could not supply a current catalog.
    /// Configured or cached choices can still be used.</summary>
    public string? UnavailableReason { get; init; }
    public IReadOnlyList<LlmCatalogModel> Details { get; init; } = [];
    /// <summary>Exact model effort choices advertised by the provider. Absence is unknown.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ReasoningEfforts { get; init; }
        = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Provider-advertised metadata; neither quality qualification nor proof a model will accept a task.</summary>
public sealed record LlmCatalogModel(string Id, int? ContextTokens, bool SupportsTools,
    decimal? InputPricePerMillionUsd, decimal? OutputPricePerMillionUsd, bool? EndpointModerated)
{
    /// <summary>Explicit provider-advertised input modalities. Absence remains unknown.</summary>
    public IReadOnlyList<string>? InputModalities { get; init; }
    /// <summary>Provider-advertised levels supported by this adapter. Null means unknown; empty means none.</summary>
    public IReadOnlyList<string>? ReasoningEfforts { get; init; }
}

public sealed record LlmPreparedVisionModel(string Provider, string RequestedModel, string ResolvedModel,
    string Source, DateTime ObservedAtUtc, string? ConfigurationSha256 = null);

/// <summary>Provider-owned read-only preparation of native/default model capability. Never grants model quality or spend authority.</summary>
public interface ILlmVisionModelPreparer
{
    Task<LlmPreparedVisionModel> PrepareVisionModelAsync(string model, CancellationToken cancellationToken = default);
}

public interface ILlmModelCatalogProvider
{
    /// <summary>Discover models without starting inference. Cancellation requests that discovery stop.
    /// The returned task completes after all work using the provider scope, including transport
    /// and process cleanup, has finished.</summary>
    Task<LlmModelCatalog> GetModelCatalogAsync(CancellationToken cancellationToken = default);
}
