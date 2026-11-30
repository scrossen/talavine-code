using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.LocalRuntime;

public enum ManagedOllamaState { Pulling, Downloaded, Active }

public sealed record ManagedOllamaArtifact(string Endpoint, string Model, Guid OperationId,
    string? AdmittedDigest, string? InstalledDigest, ManagedOllamaState State)
{
    public bool Matches(string endpoint, string model) =>
        EndpointKey(Endpoint) == EndpointKey(endpoint) && ModelKey(Model) == ModelKey(model);

    public bool MatchesInstalled(string endpoint, OllamaInstalledModel installed) =>
        Matches(endpoint, installed.Name) && SameDigest(InstalledDigest, installed.Digest);

    public static bool Allows(IReadOnlyList<ManagedOllamaArtifact> records, string endpoint, OllamaInstalledModel installed) =>
        records.FirstOrDefault(row => row.Matches(endpoint, installed.Name)) is not { } row ||
        row.State != ManagedOllamaState.Pulling && SameDigest(row.AdmittedDigest, installed.Digest);

    public static bool SameDigest(string? left, string? right) =>
        EmbeddingModelIdentity.NormalizeDigest(left) is { } digest &&
        digest == EmbeddingModelIdentity.NormalizeDigest(right);

    public static string ModelKey(string model)
    {
        var value = model.Trim().ToLowerInvariant();
        if (value.StartsWith("registry.ollama.ai/", StringComparison.Ordinal)) value = value["registry.ollama.ai/".Length..];
        if (value.StartsWith("library/", StringComparison.Ordinal)) value = value["library/".Length..];
        return value.LastIndexOf(':') > value.LastIndexOf('/') ? value : value + ":latest";
    }

    public static string EndpointKey(string endpoint)
    {
        return new Uri(endpoint.TrimEnd('/') + "/").AbsoluteUri;
    }
}

public sealed record OllamaArtifactBinding(string Endpoint, string Model, string Digest)
{
    public bool Matches(string endpoint, string model) => ManagedOllamaArtifact.EndpointKey(Endpoint) == ManagedOllamaArtifact.EndpointKey(endpoint)
        && ManagedOllamaArtifact.ModelKey(Model) == ManagedOllamaArtifact.ModelKey(model);
}

/// <summary>The inventory admitted when this run started. A changed tag requires a fresh selection.</summary>
public static class OllamaArtifactSnapshot
{
    private static readonly AsyncLocal<IReadOnlyList<OllamaArtifactBinding>?> Current = new();
    public static string? Digest(string endpoint, string model) =>
        Current.Value?.FirstOrDefault(binding => binding.Matches(endpoint, model))?.Digest;

    public static OllamaArtifactBinding? ForModel(string model) =>
        Current.Value?.FirstOrDefault(binding => ManagedOllamaArtifact.ModelKey(binding.Model) == ManagedOllamaArtifact.ModelKey(model));

    public static IDisposable Enter(IReadOnlyList<OllamaArtifactBinding> bindings)
    {
        var previous = Current.Value;
        Current.Value = bindings;
        return new Restore(previous);
    }
    private sealed class Restore(IReadOnlyList<OllamaArtifactBinding>? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

/// <summary>Code's profile owns managed pulls. A lease fences the final artifact check and physical request against a new pull.</summary>
public interface IOllamaArtifactAdmission
{
    Task<OllamaArtifactDispatchLease> AdmitAsync(string endpoint, string model, string? snapshotDigest, CancellationToken ct);
    Task<OllamaArtifactDispatchLease> AdmitNativeAsync(string endpoint, string model, OllamaArtifactBinding? selected, CancellationToken ct) =>
        AdmitAsync(endpoint, model, selected?.Matches(endpoint, model) == true ? selected.Digest : null, ct);
    Task<OllamaArtifactDispatchLease> AdmitAsync(string endpoint, Func<Task<(string Model, string? Digest)>> readWireModel, CancellationToken ct);
}

public sealed class OllamaArtifactDispatchLease(IDisposable fence, string? requiredDigest) : IDisposable
{
    private IDisposable? _fence = fence;
    public string? RequiredDigest { get; } = requiredDigest;
    internal void Attach(HttpResponseMessage response)
    {
        var owned = Interlocked.Exchange(ref _fence, null) ?? throw new ObjectDisposedException(nameof(OllamaArtifactDispatchLease));
        try { response.Content = new OllamaLeasedContent(response.Content, owned); }
        catch { response.Dispose(); owned.Dispose(); throw; }
    }

    public void Dispose() => Interlocked.Exchange(ref _fence, null)?.Dispose();
}
