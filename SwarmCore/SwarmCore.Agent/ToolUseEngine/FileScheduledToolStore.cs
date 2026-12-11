using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace SwarmCore.Agent.ToolUseEngine;

/// <summary>
/// Profile-private, atomic file journal. Hosts supply their existing profile data directory.
/// Records are partitioned into one sub-directory per host turn, so reconciling a turn opens only
/// that turn's files; <see cref="PruneAsync"/> bounds how long finished turns are kept.
/// A cross-process exclusive handle protects each operation; replace publishes terminal receipts
/// before model continuation. Arguments stay in the private journal, never diagnostics.
/// A record this host cannot read (for example one protected on another machine) is preserved
/// and skipped by bulk reads; it never makes the rest of the journal unreadable.
/// </summary>
public sealed class FileScheduledToolStore(string directory, IToolJournalProtector protector,
    string? executionLockDirectory = null, ILogger? logger = null, bool userInitiated = false) : IScheduledToolStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    // Unreadable records are reported once per process, not on every read.
    private static readonly ConcurrentDictionary<string, byte> ReportedUnreadable = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object HostGatesLock = new();
    private static readonly Dictionary<string, HostGate> HostGates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private sealed class HostGate
    {
        internal readonly SemaphoreSlim Semaphore = new(1, 1);
        internal int References;
    }
    private const int TurnDirectoryNameLength = 32;
    private readonly string _root = Path.GetFullPath(directory);
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string RecordName(string operation) => Hash(operation) + ".json";
    // Records written before turn partitioning live directly under the root until migrated.
    private string LegacyPathFor(string operation) => Path.Combine(_root, RecordName(operation));
    private string TurnDirectory(ToolScheduleIdentity identity)
        => Path.Combine(_root, Hash(JsonSerializer.Serialize(new[] { identity.Profile, identity.Conversation, identity.Turn }))[..TurnDirectoryNameLength]);
    private string PathFor(ToolScheduleIdentity identity, string operation) => Path.Combine(TurnDirectory(identity), RecordName(operation));

    public async Task<IAsyncDisposable> AcquireProfileLeaseAsync(string profile, CancellationToken ct)
    {
        // One cross-process batch owns the host's tools. Its reviewed siblings may overlap;
        // unrelated batches wait, including different profiles that could name the same tab/repo.
        // Queue local waiters before polling the OS lock. Otherwise a hot worker
        // repeatedly reacquires the file while an older request backs off for a
        // full second, starving interactive reads and control requests.
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(executionLockDirectory ?? _root));
        HostGate gate;
        lock (HostGatesLock)
        {
            if (!HostGates.TryGetValue(key, out gate!)) HostGates[key] = gate = new();
            gate.References++;
        }
        var acquired = false;
        HostTicket? ticket = null;
        try
        {
            // Publish before taking the local gate so a user request can move
            // ahead of queued maintenance in this process as well as others.
            ticket = HostTicket.Create(key, userInitiated);
            await ticket.WaitForTurnAsync(ct);
            await gate.Semaphore.WaitAsync(ct);
            acquired = true;
            var file = await LockAsync("host-tool-batch", ct, executionLockDirectory);
            return new HostLease(file, ticket, key, gate);
        }
        catch
        {
            try { if (ticket is not null) await ticket.DisposeAsync(); }
            finally
            {
                if (acquired) gate.Semaphore.Release();
                ForgetHostGate(key, gate);
            }
            throw;
        }
    }

    // The in-process semaphore cannot order waiters in other desktop/worker
    // processes. An exclusively held ticket publishes each request's place.
    // The OS releases its handle on a crash, letting the next waiter remove it.
    private sealed class HostTicket(string path, FileStream file) : IAsyncDisposable
    {
        private FileStream? _file = file;

        internal static HostTicket Create(string root, bool userInitiated)
        {
            var queue = Path.Combine(root, "host-batch-queue");
            Directory.CreateDirectory(queue);
            var path = Path.Combine(queue, $"{(userInitiated ? 0 : 1)}-{Stopwatch.GetTimestamp():X16}-{Guid.NewGuid():N}.ticket");
            return new(path, new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None));
        }

        internal async Task WaitForTurnAsync(CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var first = true;
                foreach (var candidate in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.ticket")
                    .Where(IsTicket)
                    .OrderBy(OrderKey, StringComparer.Ordinal))
                {
                    if (candidate == path) break;
                    try
                    {
                        // Never retire a live request, regardless of its age.
                        using (new FileStream(candidate, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                        File.Delete(candidate);
                    }
                    catch (IOException)
                    {
                        if (!File.Exists(candidate)) continue;
                        first = false;
                        break;
                    }
                }
                if (first) return;
                await Task.Delay(25, ct);
            }
        }

        private static bool IsTicket(string candidate)
        {
            var name = Path.GetFileNameWithoutExtension(candidate);
            var prefix = name.Length == 51 ? 2 : 0;
            return (name.Length == 49 || name.Length == 51 && name[0] is '0' or '1' && name[1] == '-')
                && name[prefix + 16] == '-'
                && name.Substring(prefix, 16).All(char.IsAsciiHexDigit)
                && Guid.TryParseExact(name.AsSpan(prefix + 17), "N", out _);
        }

        private static string OrderKey(string candidate)
        {
            var name = Path.GetFileNameWithoutExtension(candidate);
            return name.Length == 49 ? "1-" + name : name;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _file, null) is not { } owned) return;
            try { await owned.DisposeAsync(); }
            finally { File.Delete(path); }
        }
    }

    private static void ForgetHostGate(string key, HostGate gate)
    {
        lock (HostGatesLock)
        {
            if (--gate.References != 0) return;
            HostGates.Remove(key);
            gate.Semaphore.Dispose();
        }
    }

    private sealed class HostLease(FileStream file, HostTicket ticket, string key, HostGate gate) : IAsyncDisposable
    {
        private FileStream? _file = file;
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _file, null) is not { } owned) return;
            try { await owned.DisposeAsync(); }
            finally
            {
                try { await ticket.DisposeAsync(); }
                finally
                {
                    gate.Semaphore.Release();
                    ForgetHostGate(key, gate);
                }
            }
        }
    }

    public async Task<ScheduledToolRecord> RegisterAsync(ScheduledToolRecord record, JsonObject arguments, CancellationToken ct)
    {
        var turn = TurnDirectory(record.Identity);
        await using var gate = await LockAsync(record.OperationId, ct, turn);
        var existing = await ReadRecordAsync(record.Identity, record.OperationId, ct);
        if (existing is not null)
        {
            if (existing.Identity != record.Identity || existing.CallId != record.CallId || existing.ToolId != record.ToolId
                || existing.ArgumentsReference != record.ArgumentsReference)
                throw new InvalidDataException("A tool operation identity was redelivered with different content.");
            return existing;
        }
        if (Hash(arguments.ToJsonString()) != record.ArgumentsReference)
            throw new InvalidDataException("Tool argument reference mismatch.");
        await WriteAtomicAsync(Path.Combine(turn, record.ArgumentsReference + ".arguments"), protector.Protect(arguments.ToJsonString()), ct);
        await WriteAtomicAsync(PathFor(record.Identity, record.OperationId), protector.Protect(JsonSerializer.Serialize(record, Json)), ct);
        return record;
    }

    public async Task<bool> UpdateAsync(ScheduledToolRecord record, long expectedVersion, CancellationToken ct)
    {
        await using var gate = await LockAsync(record.OperationId, ct, TurnDirectory(record.Identity));
        var prior = await ReadRecordAsync(record.Identity, record.OperationId, ct);
        if (prior is null || prior.Version != expectedVersion) return false;
        var allowed = prior.State switch
        {
            ScheduledToolState.Queued => record.State is ScheduledToolState.Running or ScheduledToolState.Failed or ScheduledToolState.Cancelled,
            ScheduledToolState.Running => record.State is ScheduledToolState.Completed or ScheduledToolState.Failed or ScheduledToolState.Cancelled or ScheduledToolState.Uncertain,
            ScheduledToolState.Uncertain => record.State is ScheduledToolState.Uncertain or ScheduledToolState.Completed or ScheduledToolState.Failed,
            _ => false
        };
        if (!allowed) throw new InvalidOperationException("Invalid scheduled tool lifecycle transition.");
        if (prior.Identity != record.Identity || prior.ArgumentsReference != record.ArgumentsReference
            || prior.ToolId != record.ToolId || prior.CallId != record.CallId)
            throw new InvalidDataException("A journal transition cannot change operation identity.");
        if (!ValidHash(record.ArgumentsReference)) throw new InvalidDataException("Invalid tool argument reference.");
        await WriteAtomicAsync(PathFor(record.Identity, record.OperationId), protector.Protect(JsonSerializer.Serialize(record with { Version = expectedVersion + 1 }, Json)), ct);
        return true;
    }

    public async Task<IReadOnlyList<ScheduledToolRecord>> ReadTurnAsync(ToolScheduleIdentity identity, CancellationToken ct)
    {
        var records = new List<ScheduledToolRecord>();
        var unreadableRecords = 0;
        var unreadableDirectories = 0;
        string? firstErrorType = null;
        await AccumulateReadableAsync(TurnDirectory(identity), records, ct);
        await AccumulateReadableAsync(_root, records, ct);
        ReportUnreadableSummary(unreadableRecords, unreadableDirectories, firstErrorType);
        return records.Where(record => record.Identity == identity).ToArray();

        async Task AccumulateReadableAsync(string dir, List<ScheduledToolRecord> target, CancellationToken token)
        {
            var (count, errorType) = await ReadReadableAsync(dir, target, token);
            if (count <= 0) return;
            unreadableRecords += count;
            unreadableDirectories++;
            firstErrorType ??= errorType;
        }
    }

    /// <summary>Every readable record; unreadable ones are preserved, reported once, and skipped.</summary>
    public async Task<IReadOnlyList<ScheduledToolRecord>> ReadAllAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_root)) return [];
        var records = new List<ScheduledToolRecord>();
        var unreadableRecords = 0;
        var unreadableDirectories = 0;
        string? firstErrorType = null;
        foreach (var turn in Directory.EnumerateDirectories(_root).Where(IsTurnDirectory))
            await AccumulateReadableAsync(turn, ct);
        await AccumulateReadableAsync(_root, ct);
        ReportUnreadableSummary(unreadableRecords, unreadableDirectories, firstErrorType);
        return records;

        async Task AccumulateReadableAsync(string dir, CancellationToken token)
        {
            var (count, errorType) = await ReadReadableAsync(dir, records, token);
            if (count <= 0) return;
            unreadableRecords += count;
            unreadableDirectories++;
            firstErrorType ??= errorType;
        }
    }

    /// <summary>
    /// Retention sweep, run by the host (for example at start-up) under the host tool lease so no
    /// scheduler writes concurrently. Moves records written before turn partitioning into their
    /// turn directory, then deletes each turn directory whose records all finished
    /// (completed, failed or cancelled) before <paramref name="finishedBefore"/>. Pending, uncertain,
    /// recent and unreadable records are preserved. Returns the number of turns removed.
    /// </summary>
    public async Task<int> PruneAsync(DateTimeOffset finishedBefore, CancellationToken ct)
    {
        if (!Directory.Exists(_root)) return 0;
        var hasLegacy = Directory.EnumerateFiles(_root, "*.json").Any()
            || Directory.EnumerateFiles(_root, "*.arguments").Any();
        var candidateTurns = Directory.EnumerateDirectories(_root)
            .Where(dir => IsTurnDirectory(dir) && Directory.GetLastWriteTimeUtc(dir) < finishedBefore.UtcDateTime)
            .ToArray();
        if (!hasLegacy && candidateTurns.Length == 0) return 0;

        await using var lease = await AcquireProfileLeaseAsync("", ct);
        var (unreadableRecords, unreadableDirectories, firstErrorType) = await MigrateLegacyRecordsAsync(ct);
        var removed = 0;
        foreach (var turn in Directory.EnumerateDirectories(_root).Where(IsTurnDirectory).ToArray())
        {
            ct.ThrowIfCancellationRequested();
            // Every record write renames into the directory, so a recent directory time means a
            // recent record; only older directories are opened.
            if (Directory.GetLastWriteTimeUtc(turn) >= finishedBefore.UtcDateTime) continue;
            var finished = true;
            var turnUnreadable = 0;
            foreach (var path in Directory.EnumerateFiles(turn, "*.json"))
            {
                var (record, errorType) = await TryReadQuietAsync(path, ct);
                if (record is null)
                {
                    turnUnreadable++;
                    firstErrorType ??= errorType;
                    finished = false;
                    break;
                }
                if (record.UpdatedAtUtc >= finishedBefore || record.State is not
                        (ScheduledToolState.Completed or ScheduledToolState.Failed or ScheduledToolState.Cancelled))
                {
                    finished = false;
                    break;
                }
            }
            if (turnUnreadable > 0)
            {
                unreadableRecords += turnUnreadable;
                unreadableDirectories++;
            }
            if (!finished) continue;
            try
            {
                Directory.Delete(turn, recursive: true);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A reader still has a file open; the next sweep retries.
            }
        }
        ReportUnreadableSummary(unreadableRecords, unreadableDirectories, firstErrorType);
        return removed;
    }

    private async Task<ScheduledToolRecord?> ReadRecordAsync(ToolScheduleIdentity identity, string operationId, CancellationToken ct)
    {
        var path = PathFor(identity, operationId);
        if (!File.Exists(path))
        {
            var legacy = LegacyPathFor(operationId);
            if (!File.Exists(legacy)) return null;
            var legacyRecord = await ReadFileAsync(legacy, ct);
            if (legacyRecord.OperationId != operationId) throw new InvalidDataException("Invalid tool journal identity/version.");
            MoveLegacyRecord(legacy, legacyRecord);
            return legacyRecord;
        }
        var record = await ReadFileAsync(path, ct);
        if (record.OperationId != operationId) throw new InvalidDataException("Invalid tool journal identity/version.");
        return record;
    }

    private async Task<ScheduledToolRecord> ReadFileAsync(string path, CancellationToken ct)
        => DeserializeRecord(protector.Unprotect(await File.ReadAllTextAsync(path, ct)));

    private static ScheduledToolRecord DeserializeRecord(string clear)
    {
        var record = JsonSerializer.Deserialize<ScheduledToolRecord>(clear, Json)
            ?? throw new InvalidDataException("Empty tool journal record.");
        if (record.SchemaVersion != 1 || !ValidHash(record.ArgumentsReference))
            throw new InvalidDataException("Unsupported tool journal version/reference.");
        return record;
    }

    private async Task<(ScheduledToolRecord? Record, string? ErrorType)> TryReadQuietAsync(string path, CancellationToken ct)
    {
        try
        {
            var raw = await File.ReadAllTextAsync(path, ct);
            if (!protector.TryUnprotect(raw, out var clear) || string.IsNullOrEmpty(clear))
                return (null, nameof(InvalidDataException));
            return (DeserializeRecord(clear), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, ex.GetType().Name);
        }
    }

    private void ReportUnreadableSummary(int recordCount, int directoryCount, string? errorType)
    {
        if (recordCount <= 0) return;
        if (ReportedUnreadable.TryAdd(_root, 0))
            logger?.LogWarning(
                "Skipped {Count} unreadable tool journal record(s) across {DirectoryCount} directory/directories in {Journal} ({ErrorType}); durable records were preserved.",
                recordCount, directoryCount, Path.GetFileName(_root), errorType ?? "Exception");
    }

    private async Task<(int UnreadableCount, string? FirstErrorType)> ReadReadableAsync(
        string directory, List<ScheduledToolRecord> records, CancellationToken ct)
    {
        if (!Directory.Exists(directory)) return (0, null);
        var unreadableCount = 0;
        string? firstErrorType = null;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            var (record, errorType) = await TryReadQuietAsync(path, ct);
            if (record is not null) records.Add(record);
            else
            {
                unreadableCount++;
                firstErrorType ??= errorType;
            }
        }
        return (unreadableCount, firstErrorType);
    }

    private async Task<(int UnreadableCount, int DirectoryCount, string? FirstErrorType)> MigrateLegacyRecordsAsync(CancellationToken ct)
    {
        var unreadableCount = 0;
        string? firstErrorType = null;
        foreach (var legacy in Directory.EnumerateFiles(_root, "*.json").ToArray())
        {
            ct.ThrowIfCancellationRequested();
            var (record, errorType) = await TryReadQuietAsync(legacy, ct);
            if (record is not null) MoveLegacyRecord(legacy, record);
            else
            {
                unreadableCount++;
                firstErrorType ??= errorType;
            }
        }
        // Shared argument files may still belong to a record this host cannot read.
        if (unreadableCount > 0) return (unreadableCount, 1, firstErrorType);
        foreach (var arguments in Directory.EnumerateFiles(_root, "*.arguments").ToArray())
            File.Delete(arguments);
        return (0, 0, null);
    }

    private void MoveLegacyRecord(string legacyPath, ScheduledToolRecord record)
    {
        var turn = TurnDirectory(record.Identity);
        Directory.CreateDirectory(turn);
        var arguments = record.ArgumentsReference + ".arguments";
        var legacyArguments = Path.Combine(_root, arguments);
        // Arguments are content-addressed, so overwriting repairs an interrupted earlier copy.
        if (File.Exists(legacyArguments)) File.Copy(legacyArguments, Path.Combine(turn, arguments), overwrite: true);
        var target = Path.Combine(turn, Path.GetFileName(legacyPath));
        if (File.Exists(target)) File.Delete(legacyPath);
        else File.Move(legacyPath, target);
        // The old per-operation lock beside the record is only taken under the host tool lease.
        var legacyLock = Path.ChangeExtension(legacyPath, ".lock");
        if (File.Exists(legacyLock)) File.Delete(legacyLock);
    }

    private static bool IsTurnDirectory(string path)
    {
        var name = Path.GetFileName(path);
        return name.Length == TurnDirectoryNameLength && name.All(char.IsAsciiHexDigit);
    }

    private static bool ValidHash(string hash) => hash.Length == 64 && hash.All(c => char.IsAsciiHexDigit(c));

    private async Task<FileStream> LockAsync(string operation, CancellationToken ct, string? lockDirectory = null)
    {
        var root = lockDirectory is null ? _root : Path.GetFullPath(lockDirectory);
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, Hash(operation) + ".lock");
        var delay = 25;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException)
            {
                await Task.Delay(delay, ct);
                delay = Math.Min(delay * 2, 1000);
            }
        }
    }

    private static async Task WriteAtomicAsync(string path, string content, CancellationToken ct)
    {
        var scratch = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(content), ct);
                stream.Flush(flushToDisk: true);
            }
            File.Move(scratch, path, overwrite: true);
        }
        finally { if (File.Exists(scratch)) File.Delete(scratch); }
    }
}
