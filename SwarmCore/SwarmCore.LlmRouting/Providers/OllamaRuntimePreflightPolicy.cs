using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.Providers;

/// <summary>
/// Snapshot of Ollama runtime settings, loaded models, and physical host
/// memory evaluated by <see cref="OllamaRuntimePreflightPolicy"/>.
/// </summary>
public sealed record OllamaRuntimePreflightSnapshot(
    string Model,
    long? RequestedModelBytes,
    bool RequestedModelAlreadyLoaded,
    long LoadedOtherModelsVramBytes,
    int? ServerContextLength,
    bool? FlashAttention,
    string? KvCacheType,
    int? NumParallel,
    int? MaxLoadedModels,
    int GpuVramGb,
    int TotalRamGb,
    int AvailableRamGb,
    bool IsAppleSilicon,
    DateTime? ObservedAtUtc = null);

/// <summary>
/// Generic, hardware-driven safety checks that keep misconfigured Ollama
/// defaults or oversized artifacts from exhausting VRAM/RAM and freezing the
/// user's machine.
/// </summary>
public static class OllamaRuntimePreflightPolicy
{
    private const int ColdLoadHeaderTimeoutSeconds = 120;
    private const long LargeColdLoadThresholdBytes = 4L * LocalModelMemoryEnvelope.BytesPerGiB;

    public static OllamaRuntimePreflightAssessment Evaluate(OllamaRuntimePreflightSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        const long bytesPerGiB = LocalModelMemoryEnvelope.BytesPerGiB;
        var warnings = new List<string>();
        int? safeInitialContextWindow = null;
        int? recommendedHeadersTimeoutSeconds = null;
        var isBlocked = false;
        string? blockReason = null;

        // 1. Cap an oversized Ollama daemon default context length per-request so
        // short prompts do not allocate a massive KV cache (e.g., 65K on 12 GB GPU).
        var safeDefaultCtx = ResolveSafeDefaultContextTokens(snapshot);
        if (safeDefaultCtx is int cap
            && snapshot.ServerContextLength is int daemonCtx
            && daemonCtx > cap)
        {
            safeInitialContextWindow = cap;
            warnings.Add(
                $"Ollama's default Context Length is {daemonCtx:N0} on this machine's hardware, which can exhaust GPU memory and freeze the system. Talavine is capping initial requests to {cap:N0} tokens; lower Context Length in Ollama Settings to {cap:N0} or less.");
        }

        // 2. Surface missing Flash Attention / KV quantization when VRAM is constrained
        // or the daemon context length is large.
        if (snapshot.FlashAttention == false
            && ((snapshot.GpuVramGb is > 0 and <= 16) || snapshot.ServerContextLength > 8192))
        {
            warnings.Add(
                "Ollama has Flash Attention disabled (OLLAMA_FLASH_ATTENTION=false). Enabling OLLAMA_FLASH_ATTENTION=1 and OLLAMA_KV_CACHE_TYPE=q8_0 in Ollama reduces KV cache memory usage.");
        }

        // 3. Hard-block only when physical total machine capacity cannot hold the
        // artifact without catastrophic pagefile swap thrashing. Never block on
        // momentary free RAM because OS page caches reclaim dynamically.
        if (!snapshot.RequestedModelAlreadyLoaded
            && snapshot.RequestedModelBytes is long modelBytes
            && modelBytes > 0
            && snapshot.TotalRamGb > 0)
        {
            var maxTotalBytes = (long)(snapshot.TotalRamGb * 0.85 * bytesPerGiB)
                + (snapshot.IsAppleSilicon ? 0L : (long)(Math.Max(0, snapshot.GpuVramGb) * 0.85 * bytesPerGiB));
            if (modelBytes > maxTotalBytes)
            {
                isBlocked = true;
                var gpuClause = snapshot.GpuVramGb > 0 && !snapshot.IsAppleSilicon
                    ? $" + {snapshot.GpuVramGb} GB GPU"
                    : string.Empty;
                blockReason =
                    $"Ollama model '{snapshot.Model}' ({modelBytes / (double)bytesPerGiB:F1} GB) exceeds this computer's usable memory ({snapshot.TotalRamGb} GB RAM{gpuClause}). Loading it in Ollama would cause severe swap thrashing and freeze the system. Choose a smaller model in Ollama or Talavine settings.";
            }
        }

        // 4. Warn when co-residency of another already-loaded model (e.g., embeddings)
        // plus the requested model exceeds usable discrete GPU VRAM.
        if (!isBlocked
            && !snapshot.RequestedModelAlreadyLoaded
            && snapshot.GpuVramGb > 0
            && !snapshot.IsAppleSilicon
            && snapshot.RequestedModelBytes is long reqBytes
            && reqBytes > 0
            && snapshot.LoadedOtherModelsVramBytes > 0)
        {
            var usableVramBytes = Math.Max(0L, (long)(snapshot.GpuVramGb * bytesPerGiB) - (long)(1.5 * bytesPerGiB));
            if (reqBytes + snapshot.LoadedOtherModelsVramBytes > usableVramBytes)
            {
                var usableVramGb = usableVramBytes / (double)bytesPerGiB;
                warnings.Add(
                    $"Ollama already has {snapshot.LoadedOtherModelsVramBytes / (double)bytesPerGiB:F1} GB loaded on your {snapshot.GpuVramGb} GB GPU; adding '{snapshot.Model}' ({reqBytes / (double)bytesPerGiB:F1} GB) exceeds ~{usableVramGb:F1} GB usable VRAM, so Ollama may evict and reload models between embeddings and chat.");
            }
        }

        // 5. Give cold loads of >= 4 GB models extra header timeout so clients do
        // not abort an in-progress llama-server load at 30s and retry-storm Ollama.
        if (!isBlocked
            && !snapshot.RequestedModelAlreadyLoaded
            && (snapshot.RequestedModelBytes is null || snapshot.RequestedModelBytes >= LargeColdLoadThresholdBytes))
        {
            recommendedHeadersTimeoutSeconds = ColdLoadHeaderTimeoutSeconds;
        }

        return new OllamaRuntimePreflightAssessment(
            IsBlocked: isBlocked,
            BlockReason: blockReason,
            SafeInitialContextWindowTokens: safeInitialContextWindow,
            RecommendedHeadersTimeoutSeconds: recommendedHeadersTimeoutSeconds,
            Warnings: warnings,
            ObservedAtUtc: snapshot.ObservedAtUtc ?? DateTime.UtcNow);
    }

    private static int? ResolveSafeDefaultContextTokens(OllamaRuntimePreflightSnapshot snapshot)
    {
        if (snapshot.GpuVramGb > 0 && !snapshot.IsAppleSilicon)
        {
            return snapshot.GpuVramGb switch
            {
                <= 8 => 4096,
                <= 16 => 8192,
                <= 24 => 16384,
                _ => 32768
            };
        }

        if (snapshot.TotalRamGb > 0)
        {
            return snapshot.TotalRamGb switch
            {
                <= 16 => 4096,
                <= 32 => 8192,
                <= 64 => 16384,
                _ => 32768
            };
        }

        return null;
    }
}
