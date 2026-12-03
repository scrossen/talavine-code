using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.Context;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding;
using SwarmCore.Coding.Context;

namespace SwarmCode.Hosting;

/// <summary>
/// Working-context checkpoints as one JSON file per conversation and profile under
/// &lt;data&gt;/sessions/context/. Registering a checkpoint store (with the manager) is what
/// makes the engine persist tool receipts at every durable boundary instead of only at the
/// end of a turn, so a cancelled or crashed turn keeps the work it already did. The file holds
/// a generation envelope for compare-and-swap; a deleted checkpoint leaves a tombstone so a late
/// writer cannot resurrect it. The transcript beside it is plain JSON already, so the
/// projection is stored the same way.
/// </summary>
public sealed class FileWorkingContextCheckpointStore : IWorkingContextCheckpointStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new GuidSetConverter() } };
    private readonly string _directory;
    private readonly WorkingContextRetentionPolicy _policy;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    // The data directory is shared by the desktop app, the console and bridge processes: the in-process gate alone
    // would let two processes both observe generation N and both write N+1. Writes also hold this directory lock.
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly string _lockPath;
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    private sealed record Envelope(long Generation, string? Payload);

    public FileWorkingContextCheckpointStore(SwarmCodeDataPaths paths, WorkingContextRetentionPolicy? policy = null, TimeProvider? time = null, ILogger<FileWorkingContextCheckpointStore>? logger = null)
    {
        _directory = Path.Combine(paths.SessionsDirectory, "context");
        _policy = policy ?? new WorkingContextRetentionPolicy();
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger<FileWorkingContextCheckpointStore>.Instance;
        Directory.CreateDirectory(_directory);
        _lockPath = Path.Combine(_directory, ".lock");
    }

    public Task<WorkingContextLoadResult> LoadAsync(WorkingContextIdentity identity, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var envelope = Read(identity, out var corrupt);
            if (corrupt) return Task.FromResult(new WorkingContextLoadResult(WorkingContextLoadStatus.ReconstructionRequired, Reason: "checkpoint-envelope-corrupt"));
            if (envelope is null) return Task.FromResult(new WorkingContextLoadResult(WorkingContextLoadStatus.Missing));
            if (envelope.Payload is null) return Task.FromResult(new WorkingContextLoadResult(WorkingContextLoadStatus.Missing, Reason: "checkpoint-deleted", Generation: envelope.Generation));
            try
            {
                var value = JsonSerializer.Deserialize<WorkingContextCheckpoint>(envelope.Payload, Json);
                if (value is null || value.SchemaVersion != WorkingContextCheckpoint.CurrentSchemaVersion || value.Identity != identity || value.Generation != envelope.Generation)
                    return Task.FromResult(new WorkingContextLoadResult(WorkingContextLoadStatus.ReconstructionRequired, Reason: "checkpoint-identity-or-version-mismatch", Generation: envelope.Generation));
                if (!RetentionValid(value))
                    return Task.FromResult(new WorkingContextLoadResult(WorkingContextLoadStatus.ReconstructionRequired, Reason: "checkpoint-retention-changed-or-expired", Generation: envelope.Generation));
                return Task.FromResult(new WorkingContextLoadResult(WorkingContextLoadStatus.Available, value, Generation: envelope.Generation));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                _logger.LogWarning(ex, "Working-context checkpoint for {Conversation} is unreadable; it will be rebuilt.", identity.ConversationId);
                return Task.FromResult(new WorkingContextLoadResult(WorkingContextLoadStatus.ReconstructionRequired, Reason: "checkpoint-unreadable", Generation: envelope.Generation));
            }
        }
    }

    public async Task<bool> TrySaveAsync(WorkingContextCheckpoint checkpoint, long expectedGeneration, CancellationToken ct = default)
    {
        if (expectedGeneration == long.MaxValue) return false; // exhausted tombstone
        if (expectedGeneration < 0 || checkpoint.Generation != expectedGeneration + 1 || checkpoint.Identity.ProfileId == Guid.Empty
            || string.IsNullOrWhiteSpace(checkpoint.Identity.ConversationId) || checkpoint.SchemaVersion != WorkingContextCheckpoint.CurrentSchemaVersion)
            throw new ArgumentException("Invalid working-context generation or identity.");
        if (!RetentionValid(checkpoint))
        {
            _logger.LogDebug("Checkpoint for {Conversation} rejected: retention policy or timestamps invalid.", checkpoint.Identity.ConversationId);
            return false;
        }
        var payload = JsonSerializer.Serialize(checkpoint, Json);
        if (payload.Length > _policy.MaximumPayloadCharacters)
        {
            _logger.LogDebug("Checkpoint for {Conversation} rejected: {Length} characters exceeds the retention maximum.", checkpoint.Identity.ConversationId, payload.Length);
            return false;
        }

        return await WithWriteLockAsync(() =>
        {
            var current = Read(checkpoint.Identity, out var corrupt);
            if (corrupt) return false;
            if ((current?.Generation ?? 0) != expectedGeneration)
            {
                _logger.LogDebug("Checkpoint for {Conversation} lost the compare-and-swap: expected generation {Expected}, found {Found}.", checkpoint.Identity.ConversationId, expectedGeneration, current?.Generation ?? 0);
                return false;
            }
            Write(checkpoint.Identity, new Envelope(checkpoint.Generation, payload));
            return true;
        }, ct).ConfigureAwait(false);
    }

    public Task DeleteAsync(WorkingContextIdentity identity, CancellationToken ct = default)
        => WithWriteLockAsync(() =>
        {
            var current = Read(identity, out _);
            var generation = current?.Generation ?? 0;
            Write(identity, new Envelope(generation == long.MaxValue ? long.MaxValue : Math.Max(0, generation) + 1, null));
            return true;
        }, ct);

    /// <summary>Runs a read-compare-write under the in-process gates and the cross-process directory lock.</summary>
    private async Task<T> WithWriteLockAsync<T>(Func<T> write, CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var fileLock = await AcquireFileLockAsync(ct).ConfigureAwait(false);
            lock (_gate) return write();
        }
        finally { _writeGate.Release(); }
    }

    private async Task<FileStream> AcquireFileLockAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + LockTimeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < deadline) { await Task.Delay(25, ct).ConfigureAwait(false); }
            catch (IOException ex)
            {
                throw new TimeoutException("Another Talavine Code process is holding the working-context checkpoints. Close it or wait, then retry.", ex);
            }
        }
    }

    private bool RetentionValid(WorkingContextCheckpoint checkpoint)
    {
        var now = _time.GetUtcNow();
        return checkpoint.RetentionPolicyVersion == _policy.Version
            && checkpoint.CreatedAtUtc <= now && checkpoint.ExpiresAtUtc > now
            && checkpoint.ExpiresAtUtc > checkpoint.CreatedAtUtc
            && checkpoint.ExpiresAtUtc - checkpoint.CreatedAtUtc <= _policy.Lifetime;
    }

    internal string PathFor(WorkingContextIdentity identity)
    {
        var key = identity.ConversationId + "|" + identity.ProfileId.ToString("N") + "|" + (identity.MissionId?.ToString("N") ?? "chat");
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32].ToLowerInvariant();
        return Path.Combine(_directory, name + ".json");
    }

    private Envelope? Read(WorkingContextIdentity identity, out bool corrupt)
    {
        corrupt = false;
        var path = PathFor(identity);
        if (!File.Exists(path)) return null;
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(File.ReadAllText(path), Json);
            if (envelope is null || envelope.Generation < 1) { corrupt = true; return null; }
            return envelope;
        }
        catch (JsonException) { corrupt = true; return null; }
    }

    private void Write(WorkingContextIdentity identity, Envelope envelope)
    {
        var path = PathFor(identity);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(envelope, Json));
        File.Move(tmp, path, overwrite: true);
    }

    private sealed class GuidSetConverter : JsonConverter<IReadOnlySet<Guid>>
    {
        public override IReadOnlySet<Guid> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => (JsonSerializer.Deserialize<Guid[]>(ref reader, options) ?? []).ToHashSet();
        public override void Write(Utf8JsonWriter writer, IReadOnlySet<Guid> value, JsonSerializerOptions options)
            => JsonSerializer.Serialize(writer, value.Order().ToArray(), options);
    }
}

/// <summary>
/// Source validation for a coding workspace. Account-scoped context packs and observed
/// mission states cannot be revalidated in a coding workspace and are rejected; coding
/// workspace context packs (<c>coding-turn</c>) are revalidated against live disk existence
/// and SHA-256 hashes via <see cref="CodingContextSourceRevalidationService"/>.
/// </summary>
public sealed class CodingWorkingContextSourceValidator(
    IOptions<CodingOptions>? codingOptions = null,
    ILogger<CodingWorkingContextSourceValidator>? logger = null) : IWorkingContextSourceValidator
{
    private readonly ILogger _logger = logger ?? NullLogger<CodingWorkingContextSourceValidator>.Instance;
    private readonly long _maxFileBytes = codingOptions?.Value.ContextEngine.MaxMarkdownFileBytes
        ?? new CodingContextEngineOptions().MaxMarkdownFileBytes;

    /// <summary>
    /// First turn without a checkpoint: the durable transcript IS the provenance in a coding workspace
    /// (the user's own repository, shell, and messages), so it is handed back whole. Returning the default
    /// empty result would make the engine start the provider transcript from the current message alone.
    /// </summary>
    public Task<WorkingContextLegacyResult> RevalidateLegacyAsync(WorkingContextIdentity identity, WorkingContextAuthority authority,
        IReadOnlyList<SwarmCore.Abstractions.LlmRouting.ChatMessage> transcript, CancellationToken ct = default)
        => Task.FromResult(new WorkingContextLegacyResult(transcript, [], SourceProofComplete: true));

    public async Task<WorkingContextValidationResult> ValidateAsync(WorkingContextCheckpoint checkpoint, WorkingContextAuthority currentAuthority, CancellationToken ct = default)
    {
        if (!checkpoint.SourceProofComplete)
            return Reject(checkpoint, "checkpoint-source-proof-incomplete");
        if (checkpoint.Authority.Digest != currentAuthority.Digest || checkpoint.Authority.SteeringRevision != currentAuthority.SteeringRevision)
            return Reject(checkpoint, "checkpoint-authority-changed");
        if (checkpoint.ObservedStates.Count > 0)
            return Reject(checkpoint, "checkpoint-source-revalidation-unavailable");

        if (checkpoint.SourcePacks.Count > 0)
        {
            var revalidator = new CodingContextSourceRevalidationService(_maxFileBytes);
            var hasInvalidatedPack = false;
            var invalidatedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var pack in checkpoint.SourcePacks)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsCodingWorkspacePack(pack))
                    return Reject(checkpoint, "checkpoint-source-revalidation-unavailable");
                if (pack.HasBlockingAuditFailure)
                    return Reject(checkpoint, "checkpoint-source-audit-missing");

                var validated = await revalidator.RevalidateAsync(pack, ct).ConfigureAwait(false);
                if (!string.Equals(validated.Coverage.SourceValidation, "validated", StringComparison.Ordinal)
                    || validated.Sources.Count != pack.Sources.Count)
                {
                    hasInvalidatedPack = true;
                    var validIds = validated.Sources
                        .Select(static s => s.Id)
                        .ToHashSet(StringComparer.Ordinal);
                    foreach (var source in pack.Sources)
                    {
                        if (validIds.Contains(source.Id))
                            continue;
                        var identifier = !string.IsNullOrWhiteSpace(source.RecordId)
                            ? source.RecordId
                            : !string.IsNullOrWhiteSpace(source.Title)
                                ? source.Title
                                : source.Id;
                        if (!string.IsNullOrWhiteSpace(identifier))
                            invalidatedSet.Add(identifier);
                    }
                }
            }

            if (hasInvalidatedPack)
            {
                var invalidated = invalidatedSet
                    .OrderBy(static s => s, StringComparer.Ordinal)
                    .ToArray();
                return Reject(checkpoint, "checkpoint-source-changed-or-unavailable", allowTurnOnlyCompaction: true, invalidatedSources: invalidated);
            }
        }

        return new WorkingContextValidationResult(true);
    }

    private static bool IsCodingWorkspacePack(ContextPack pack)
        => string.Equals(pack.Purpose, "coding-turn", StringComparison.OrdinalIgnoreCase)
           && pack.Sources.All(s => s.Kind is "markdown" or "skill" or "chat" or "workspace-file");

    private WorkingContextValidationResult Reject(
        WorkingContextCheckpoint checkpoint,
        string reason,
        bool allowTurnOnlyCompaction = false,
        IReadOnlyList<string>? invalidatedSources = null)
    {
        _logger.LogDebug("Working-context checkpoint for {Conversation} not accepted: {Reason}.", checkpoint.Identity.ConversationId, reason);
        return new WorkingContextValidationResult(false, reason, allowTurnOnlyCompaction, invalidatedSources);
    }
}
