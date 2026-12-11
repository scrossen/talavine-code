namespace SwarmCore.Abstractions.LlmRouting;

/// <summary>
/// Decision for whether <c>OllamaLlmProvider</c> should immediately pull a
/// missing local chat model on HTTP 404 or defer so Model Scout / router
/// self-healing can pick an already-installed or newer website-benchmarked model.
/// </summary>
public enum OllamaMissingModelAction
{
    PullRequestedModel,
    SkipAutoPullAndDeferToRouter
}

public sealed record OllamaMissingModelDecision(
    OllamaMissingModelAction Action,
    string? Reason = null)
{
    public static OllamaMissingModelDecision PullRequested { get; } =
        new(OllamaMissingModelAction.PullRequestedModel);
}

/// <summary>
/// Result of inspecting the local Ollama daemon, loaded models, and machine
/// memory capacity before submitting an inference or load request.
/// </summary>
public sealed record OllamaRuntimePreflightAssessment(
    bool IsBlocked,
    string? BlockReason,
    int? SafeInitialContextWindowTokens,
    int? RecommendedHeadersTimeoutSeconds,
    IReadOnlyList<string> Warnings,
    DateTime ObservedAtUtc)
{
    public static OllamaRuntimePreflightAssessment Healthy { get; } =
        new(false, null, null, null, Array.Empty<string>(), DateTime.MinValue);
}

/// <summary>
/// Host-supplied preflight check that inspects Ollama's live configuration and
/// machine memory headroom before inference work is submitted.
/// </summary>
public interface IOllamaRuntimePreflight
{
    Task<OllamaRuntimePreflightAssessment> AssessBeforeInferenceAsync(
        string endpoint,
        string model,
        CancellationToken ct = default);

    Task<OllamaMissingModelDecision> DecideMissingModelAutoPullAsync(
        string endpoint,
        string missingModel,
        CancellationToken ct = default)
        => Task.FromResult(OllamaMissingModelDecision.PullRequested);

    void InvalidateCache();
}

public sealed record OllamaEmbeddingPlacement(int GpuLayers, int CpuThreads);

/// <summary>Host-owned placement for an exact embedding artifact on a local daemon.</summary>
public interface IOllamaEmbeddingPlacementPolicy
{
    Task<OllamaEmbeddingPlacement?> ResolveAsync(string endpoint, string model, string artifactDigest,
        CancellationToken ct = default);
}
