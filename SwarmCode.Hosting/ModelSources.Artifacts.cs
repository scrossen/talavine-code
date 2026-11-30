using System.Security.Cryptography;
using System.Text;
using SwarmCore.Abstractions.Scheduling;
using SwarmCore.Abstractions.Storage;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCode.Hosting;

public sealed class ManagedOllamaPull : IDisposable
{
    internal ManagedOllamaPull(ManagedOllamaArtifact artifact, Guid generation, IDisposable gate) => (Artifact, Generation, _gate) = (artifact, generation, gate);
    private IDisposable? _gate;
    public ManagedOllamaArtifact Artifact { get; }
    public Guid OperationId => Artifact.OperationId;
    internal bool Held => Volatile.Read(ref _gate) is not null;
    internal Guid Generation { get; }
    public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Dispose();
}

public sealed partial class ModelSourcesStore
{
    public async Task<ManagedOllamaPull> BeginPullAsync(ModelSourcesDocument baseline, string endpoint, string model,
        OllamaSetupClient client, CancellationToken ct = default)
    {
        endpoint = OllamaSetupClient.ValidateEndpoint(endpoint);
        model = ManagedOllamaArtifact.ModelKey(OllamaSetupClient.NormalizeModel(model));
        var target = new ManagedOllamaArtifact(endpoint, model, Guid.NewGuid(), null, null, ManagedOllamaState.Pulling);
        var pullGate = ClaimTarget(target);
        try
        {
            RequireBaseline(Read(), baseline);
            var before = await ObserveAsync(client, target, ct).ConfigureAwait(false);
            // Drain alias clients that began before this endpoint was identified as Ollama.
            // Already identified clients use only the tag fence, including other active models.
            using var transition = await DispatchFenceAsync(endpoint, null, writer: true, ct).ConfigureAwait(false);
            using var fence = await DispatchFenceAsync(endpoint, model, writer: true, ct).ConfigureAwait(false);
            using var write = await LeaseAsync(ct).ConfigureAwait(false);
            var current = Read();
            RequireBaseline(current, baseline);
            var previous = Find(current, target);
            var source = current.Sources.SingleOrDefault(s => s.Kind == "Ollama");
            var connected = source?.Enabled != false && ManagedOllamaArtifact.EndpointKey(source?.Endpoint ?? OllamaSetupClient.DefaultEndpoint)
                == ManagedOllamaArtifact.EndpointKey(endpoint);
            target = target with { AdmittedDigest = previous is not null ? previous.AdmittedDigest
                : connected && before is { SupportsTools: true, IsOnDevice: true } ? before.Digest : null };
            await SaveArtifactAsync(current, target, ct).ConfigureAwait(false);
            return new(target, Read().Generation, pullGate);
        }
        catch { pullGate.Dispose(); throw; }
    }

    public async Task<ManagedOllamaArtifact> FinishPullAsync(ManagedOllamaPull pull, OllamaSetupClient client, CancellationToken ct = default)
    {
        if (!pull.Held) throw new InvalidOperationException("The download is no longer owned by this operation.");
        var installed = await ObserveAsync(client, pull.Artifact, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(installed?.Digest)) throw new InvalidOperationException("The server did not confirm the downloaded artifact.");
        using var lease = await LeaseAsync(ct).ConfigureAwait(false);
        var current = Read();
        if (!pull.Held || current.Generation != pull.Generation || Find(current, pull.Artifact) != pull.Artifact)
            throw new InvalidOperationException("The download changed. Refresh before continuing.");
        var completed = pull.Artifact with { State = ManagedOllamaState.Downloaded, InstalledDigest = installed.Digest };
        await SaveArtifactAsync(current, completed, ct).ConfigureAwait(false);
        return completed;
    }

    public async Task ActivateAsync(ModelSourcesDocument baseline, ManagedOllamaArtifact expected, OllamaSetupClient client, CancellationToken ct = default)
    {
        using var owner = ClaimTarget(expected);
        RequireBaseline(Read(), baseline);
        if (expected.State != ManagedOllamaState.Downloaded || Find(baseline, expected) != expected)
            throw new InvalidOperationException("Refresh the completed download before activating it.");
        var installed = await ObserveAsync(client, expected, ct).ConfigureAwait(false);
        if (installed is not { SupportsTools: true, IsOnDevice: true } || !expected.MatchesInstalled(expected.Endpoint, installed))
            throw new InvalidOperationException("The installed artifact or its capabilities changed. Refresh before activating it.");
        using var fence = await DispatchFenceAsync(expected.Endpoint, expected.Model, writer: true, ct).ConfigureAwait(false);
        using var write = await LeaseAsync(ct).ConfigureAwait(false);
        var current = Read();
        RequireBaseline(current, baseline);
        await SaveArtifactAsync(current, expected with { AdmittedDigest = installed.Digest, State = ManagedOllamaState.Active }, ct).ConfigureAwait(false);
    }

    public Task<OllamaArtifactDispatchLease> AdmitAsync(string endpoint, string model, string? snapshotDigest, CancellationToken ct) =>
        AdmitTagAsync(endpoint, model, snapshotDigest, null, ct);

    public Task<OllamaArtifactDispatchLease> AdmitNativeAsync(string endpoint, string model, OllamaArtifactBinding? selected, CancellationToken ct) =>
        AdmitTagAsync(endpoint, model, selected?.Matches(endpoint, model) == true ? selected.Digest : null, selected, ct);

    private async Task<OllamaArtifactDispatchLease> AdmitTagAsync(string endpoint, string model, string? snapshotDigest, OllamaArtifactBinding? selected, CancellationToken ct)
    {
        var fence = await DispatchFenceAsync(endpoint, model, writer: false, ct).ConfigureAwait(false);
        try
        {
            var rows = Read().ManagedArtifacts;
            if (selected is not null && !selected.Matches(endpoint, model) && rows.Any(a => a.Matches(selected.Endpoint, model)))
                throw new InvalidOperationException("The selected managed model belongs to a different Ollama endpoint. Select the intended artifact before inference.");
            var row = rows.SingleOrDefault(a => a.Matches(endpoint, model));
            if (row is not null && (row.State == ManagedOllamaState.Pulling || !ManagedOllamaArtifact.SameDigest(row.AdmittedDigest, snapshotDigest)))
                throw new InvalidOperationException("This model version is held. Finish the download, activate the exact installed version and select it for a fresh request.");
            return new(fence, row?.AdmittedDigest);
        }
        catch { fence.Dispose(); throw; }
    }

    public async Task<OllamaArtifactDispatchLease> AdmitAsync(string endpoint, Func<Task<(string Model, string? Digest)>> requested, CancellationToken ct)
    {
        // A previously unknown endpoint needs the first-pull fence too. Unmanaged cloud
        // requests keep their existing envelope and transport; only known Ollama parses a tag.
        if (!IsKnownEndpoint(Read(), endpoint))
        {
            var transition = await DispatchFenceAsync(endpoint, null, writer: false, ct).ConfigureAwait(false);
            try
            {
                if (!IsKnownEndpoint(Read(), endpoint)) return new(transition, null);
            }
            catch { transition.Dispose(); throw; }
            transition.Dispose();
        }
        var (model, digest) = await requested().ConfigureAwait(false);
        return await AdmitAsync(endpoint, model, digest, ct).ConfigureAwait(false);
    }

    private static bool IsKnownEndpoint(ModelSourcesDocument document, string endpoint)
    {
        var key = ManagedOllamaArtifact.EndpointKey(endpoint);
        return key == ManagedOllamaArtifact.EndpointKey(OllamaSetupClient.DefaultEndpoint)
            || document.Sources.Any(s => s.Kind == "Ollama" && ManagedOllamaArtifact.EndpointKey(s.Endpoint) == key)
            || document.ManagedArtifacts.Any(a => ManagedOllamaArtifact.EndpointKey(a.Endpoint) == key);
    }

    private IDisposable ClaimTarget(ManagedOllamaArtifact target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Key(target))));
        return ExclusiveFileLease.TryAcquire(path + "." + hash + ".pull-lock")
            ?? throw new InvalidOperationException("Another operation owns this model download. Wait for it to finish.");
    }

    private async Task<FileStream> DispatchFenceAsync(string endpoint, string? model, bool writer, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ManagedOllamaArtifact.EndpointKey(endpoint) + (model is null ? "" : "\n" + ManagedOllamaArtifact.ModelKey(model)))));
        var until = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new(path + "." + hash + ".dispatch-lock", FileMode.OpenOrCreate, writer ? FileAccess.ReadWrite : FileAccess.Read, writer ? FileShare.None : FileShare.Read); }
            catch (IOException ex) when (TransientFileLock.IsSharingViolation(ex) && DateTime.UtcNow < until)
            { await Task.Delay(25, ct).ConfigureAwait(false); }
        }
    }

    private Task SaveArtifactAsync(ModelSourcesDocument current, ManagedOllamaArtifact row, CancellationToken ct) =>
        WriteCurrentAsync(current, current with { ManagedArtifacts = current.ManagedArtifacts.Where(a => !a.Matches(row.Endpoint, row.Model)).Append(row).ToArray() }, ct);

    private static ManagedOllamaArtifact? Find(ModelSourcesDocument document, ManagedOllamaArtifact expected) =>
        document.ManagedArtifacts.SingleOrDefault(a => a.Matches(expected.Endpoint, expected.Model));

    private static async Task<OllamaInstalledModel?> ObserveAsync(OllamaSetupClient client, ManagedOllamaArtifact target, CancellationToken ct) =>
        (await client.InventoryAsync(target.Endpoint, ct).ConfigureAwait(false)).Models.SingleOrDefault(m => target.Matches(target.Endpoint, m.Name));
}
