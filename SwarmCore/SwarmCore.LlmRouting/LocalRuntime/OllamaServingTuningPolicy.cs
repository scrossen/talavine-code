using System.Globalization;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.LocalRuntime;

/// <summary>
/// Hardware and model-size inputs for computing memory-safe Ollama serving
/// parameters that enforce the two-model resident discipline (one active local
/// generative LLM plus one pinned embedding model).
/// </summary>
public sealed record OllamaServingHardwareBudget(
    double TotalRamGb,
    double? PrimaryGpuVramGb,
    bool IsUnifiedMemory,
    long ActiveModelSizeBytes,
    long EmbeddingModelSizeBytes = 0,
    int? ActiveModelTrainedContextTokens = null);

/// <summary>
/// Computed memory-safe Ollama serving configuration. Every value maps directly
/// to an official Ollama environment variable.
/// </summary>
public sealed record OllamaServingTuningPlan(
    int MaxLoadedModels,
    int NumParallel,
    int ContextLength,
    string KvCacheType,
    bool FlashAttention,
    string KeepAlive,
    double EffectiveMemoryBudgetGb,
    double EstimatedWeightsGb,
    double EstimatedKvCacheGb,
    string Rationale)
{
    public const string EnvMaxLoadedModels = "OLLAMA_MAX_LOADED_MODELS";
    public const string EnvNumParallel = "OLLAMA_NUM_PARALLEL";
    public const string EnvContextLength = "OLLAMA_CONTEXT_LENGTH";
    public const string EnvKvCacheType = "OLLAMA_KV_CACHE_TYPE";
    public const string EnvFlashAttention = "OLLAMA_FLASH_ATTENTION";
    public const string EnvKeepAlive = "OLLAMA_KEEP_ALIVE";

    public IReadOnlyDictionary<string, string> ToEnvironmentVariables() =>
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [EnvMaxLoadedModels] = MaxLoadedModels.ToString(CultureInfo.InvariantCulture),
            [EnvNumParallel] = NumParallel.ToString(CultureInfo.InvariantCulture),
            [EnvContextLength] = ContextLength.ToString(CultureInfo.InvariantCulture),
            [EnvKvCacheType] = KvCacheType,
            [EnvFlashAttention] = FlashAttention ? "true" : "false",
            [EnvKeepAlive] = KeepAlive,
        };

    public string Fingerprint =>
        $"v1|max={MaxLoadedModels}|np={NumParallel}|ctx={ContextLength}|kv={KvCacheType}|fa={(FlashAttention ? 1 : 0)}|ka={KeepAlive}";

    public string Summary =>
        $"max {MaxLoadedModels} models, {NumParallel} parallel slot{(NumParallel == 1 ? "" : "s")}, {ContextLength / 1024}k ctx, {KvCacheType} KV, keep-alive {KeepAlive}";
}

/// <summary>One installed Ollama model classified for safe cleanup.</summary>
public sealed record OllamaCleanupCandidate(
    string Name,
    string Digest,
    long SizeBytes,
    bool IsProtected,
    string? ProtectionReason);

/// <summary>
/// Cleanup plan separating protected resident models (the pinned embedding model
/// and the active local generative LLM) from unused models eligible for removal.
/// </summary>
public sealed record OllamaUnusedModelCleanupPlan(
    IReadOnlyList<OllamaCleanupCandidate> ProtectedModels,
    IReadOnlyList<OllamaCleanupCandidate> UnusedModels,
    long ReclaimableBytes);

/// <summary>
/// Pure, deterministic policy owned by SwarmCore that sizes Ollama's serving
/// configuration to fit one active local generative LLM plus one pinned
/// embedding model without memory-eviction thrashing, and guards unused-model
/// cleanup so the pinned embedding model and active LLM can never be removed.
/// </summary>
public static class OllamaServingTuningPolicy
{
    public const int TwoModelResidentCap = 2;
    public const string DefaultKvCacheType = "q8_0";
    public const string DefaultKeepAlive = "30m";

    private const double BytesPerGiB = 1024.0 * 1024.0 * 1024.0;
    private const double DefaultEmbeddingAllowanceGb = 1.5;
    private const double MinHeadroomGb = 6.0;
    private const double MaxHeadroomGb = 24.0;
    private static readonly int[] ContextTiers = [131072, 65536, 32768, 16384, 8192, 4096];

    public static OllamaEmbeddingPlacement? GetEmbeddingPlacement(long gpuBytes, long chatArtifactBytes,
        long embeddingArtifactBytes, int embeddingLayers, int hostRamBudgetGb, int processors)
    {
        if (gpuBytes <= 0 || chatArtifactBytes <= 0 || embeddingArtifactBytes <= 0 || embeddingLayers < 2
            || hostRamBudgetGb < Math.Ceiling(embeddingArtifactBytes / BytesPerGiB) + 4)
            return null;

        // Full placement needs room for the desktop and both runners' buffers.
        var fullPlacementBudget = gpuBytes - chatArtifactBytes - (1.5 + 0.7 + 0.65) * BytesPerGiB;
        if (fullPlacementBudget <= 0 || fullPlacementBudget >= embeddingArtifactBytes)
            return null;

        // A mixed placement also needs headroom while chat processes a long
        // prompt. Fitting both idle runners alone can leave the GPU paging.
        var weightsBudget = Math.Max(0, fullPlacementBudget - BytesPerGiB);

        // Round down to a small set of stable tiers, so modest hardware or
        // metadata differences cannot create a different runner every call.
        var layers = (int)(weightsBudget * embeddingLayers / embeddingArtifactBytes);
        layers = Math.Min(16, layers / 4 * 4);
        return layers > 0 && layers < embeddingLayers
            ? new OllamaEmbeddingPlacement(layers, Math.Clamp(processors / 2, 1, 8))
            : null;
    }

    public static OllamaServingTuningPlan ComputePlan(OllamaServingHardwareBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);

        var totalRamGb = Math.Max(8.0, budget.TotalRamGb);
        var osHeadroomGb = Math.Clamp(totalRamGb * 0.20, MinHeadroomGb, MaxHeadroomGb);
        var usableRamGb = Math.Max(4.0, totalRamGb - osHeadroomGb);

        // Discrete GPU machines are bounded by VRAM when VRAM is reported and
        // smaller than usable RAM; unified-memory Apple Silicon shares RAM.
        double effectiveBudgetGb;
        if (!budget.IsUnifiedMemory && budget.PrimaryGpuVramGb is > 0 and var vram)
        {
            var vramHeadroomGb = Math.Clamp(vram * 0.12, 1.5, 4.0);
            effectiveBudgetGb = Math.Min(usableRamGb, Math.Max(4.0, vram - vramHeadroomGb));
        }
        else
        {
            effectiveBudgetGb = usableRamGb;
        }

        var activeWeightsGb = budget.ActiveModelSizeBytes > 0
            ? budget.ActiveModelSizeBytes / BytesPerGiB
            : Math.Min(effectiveBudgetGb * 0.45, 20.0);
        var embeddingGb = budget.EmbeddingModelSizeBytes > 0
            ? Math.Max(0.5, (budget.EmbeddingModelSizeBytes / BytesPerGiB) + 0.5)
            : DefaultEmbeddingAllowanceGb;

        // Reserve space for active model weights + embedding model + runtime overhead.
        var weightsAndEmbeddingGb = activeWeightsGb + embeddingGb + 1.5;
        var availableKvGb = Math.Max(1.0, effectiveBudgetGb - weightsAndEmbeddingGb);

        // Conservative KV-cache estimate at q8_0 (~half of f16) scaled by model
        // weight footprint: roughly 0.0045 GiB per 1k context tokens per GiB of
        // active weights, floored so small/MoE models never under-budget.
        var kvGbPer1kTokensPerSlot = Math.Clamp(activeWeightsGb * 0.0045, 0.06, 0.24);
        var trainedCap = budget.ActiveModelTrainedContextTokens is > 0 and var trained
            ? Math.Min(trained, 131072)
            : 131072;

        // Prefer 2 parallel slots when the machine has generous memory (>= 48 GB
        // effective budget) and can still hold at least 32k context per slot;
        // otherwise use 1 parallel slot so context isn't starved or evicted.
        var preferredParallel = effectiveBudgetGb >= 48.0 ? 2 : 1;
        var chosenParallel = 1;
        var chosenContext = 8192;
        var chosenKvGb = EstimateKvGb(chosenParallel, chosenContext, kvGbPer1kTokensPerSlot);

        var matched = false;
        for (var parallel = preferredParallel; parallel >= 1 && !matched; parallel--)
        {
            var minAcceptableContext = parallel > 1 ? 32768 : 4096;
            foreach (var ctx in ContextTiers)
            {
                if (ctx > trainedCap || ctx < minAcceptableContext)
                    continue;
                var kvGb = EstimateKvGb(parallel, ctx, kvGbPer1kTokensPerSlot);
                if (kvGb <= availableKvGb)
                {
                    chosenParallel = parallel;
                    chosenContext = ctx;
                    chosenKvGb = kvGb;
                    matched = true;
                    break;
                }
            }
        }

        if (!matched)
        {
            chosenParallel = 1;
            chosenContext = Math.Min(trainedCap, 8192);
            chosenKvGb = EstimateKvGb(chosenParallel, chosenContext, kvGbPer1kTokensPerSlot);
        }

        var rationale =
            $"Sized for {effectiveBudgetGb:0.0} GiB usable memory ({activeWeightsGb:0.1} GiB active LLM + {embeddingGb:0.1} GiB embedding, ~{chosenKvGb:0.1} GiB q8_0 KV across {chosenParallel} slot{(chosenParallel == 1 ? "" : "s")} at {chosenContext / 1024}k ctx).";

        return new OllamaServingTuningPlan(
            MaxLoadedModels: TwoModelResidentCap,
            NumParallel: chosenParallel,
            ContextLength: chosenContext,
            KvCacheType: DefaultKvCacheType,
            FlashAttention: true,
            KeepAlive: DefaultKeepAlive,
            EffectiveMemoryBudgetGb: Math.Round(effectiveBudgetGb, 1),
            EstimatedWeightsGb: Math.Round(activeWeightsGb + embeddingGb, 1),
            EstimatedKvCacheGb: Math.Round(chosenKvGb, 1),
            Rationale: rationale);
    }

    public static OllamaUnusedModelCleanupPlan PlanUnusedModelCleanup(
        IEnumerable<OllamaInstalledModel> installedModels,
        string? activeLocalModel,
        string? pinnedEmbeddingModel,
        string? pinnedEmbeddingDigest = null)
    {
        ArgumentNullException.ThrowIfNull(installedModels);

        var normalizedPinnedDigest = NormalizeDigestHex(pinnedEmbeddingDigest);

        var protectedModels = new List<OllamaCleanupCandidate>();
        var unusedModels = new List<OllamaCleanupCandidate>();

        foreach (var model in installedModels.OrderByDescending(m => m.SizeBytes).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
        {
            var reasons = new List<string>(2);

            if (IsPinnedEmbeddingModel(model, pinnedEmbeddingModel, normalizedPinnedDigest))
                reasons.Add("Pinned embedding model (required by the semantic search database)");

            if (!string.IsNullOrWhiteSpace(activeLocalModel)
                && SameOllamaModel(model.Name, activeLocalModel))
                reasons.Add("Active local LLM");

            if (reasons.Count > 0)
            {
                protectedModels.Add(new OllamaCleanupCandidate(
                    model.Name,
                    model.Digest,
                    model.SizeBytes,
                    IsProtected: true,
                    ProtectionReason: string.Join("; ", reasons)));
            }
            else
            {
                unusedModels.Add(new OllamaCleanupCandidate(
                    model.Name,
                    model.Digest,
                    model.SizeBytes,
                    IsProtected: false,
                    ProtectionReason: null));
            }
        }

        return new OllamaUnusedModelCleanupPlan(
            ProtectedModels: protectedModels,
            UnusedModels: unusedModels,
            ReclaimableBytes: unusedModels.Sum(m => Math.Max(0L, m.SizeBytes)));
    }

    public static bool IsPinnedEmbeddingModel(
        OllamaInstalledModel model,
        string? pinnedEmbeddingModel,
        string? normalizedPinnedDigest = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!string.IsNullOrWhiteSpace(pinnedEmbeddingModel)
            && SameOllamaModel(model.Name, pinnedEmbeddingModel))
            return true;

        if (!string.IsNullOrWhiteSpace(normalizedPinnedDigest)
            && !string.IsNullOrWhiteSpace(model.Digest)
            && string.Equals(NormalizeDigestHex(model.Digest), NormalizeDigestHex(normalizedPinnedDigest), StringComparison.Ordinal))
            return true;

        return false;
    }

    private static string? NormalizeDigestHex(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
            return null;
        var trimmed = digest.Trim().ToLowerInvariant();
        return trimmed.StartsWith("sha256:", StringComparison.Ordinal)
            ? trimmed["sha256:".Length..]
            : trimmed;
    }

    private static bool SameOllamaModel(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;
        return string.Equals(
            ManagedOllamaArtifact.ModelKey(left),
            ManagedOllamaArtifact.ModelKey(right),
            StringComparison.OrdinalIgnoreCase);
    }

    private static double EstimateKvGb(int parallelSlots, int contextLength, double kvGbPer1kTokensPerSlot)
        => parallelSlots * (contextLength / 1024.0) * kvGbPer1kTokensPerSlot;
}
