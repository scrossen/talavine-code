using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using SwarmCore.Coding.Memory;
using SwarmCore.Coding.Outcomes;

namespace SwarmCode.Hosting.Outcomes;

/// <summary>
/// Durable JSON store for <see cref="TraceOutcomeRecord"/> under <c>&lt;SWARMCODE_HOME&gt;/memory/trace-outcomes.json</c>.
/// Serialized by a per-path gate and cross-process <c>.lock</c> sidecar, with atomic replacement,
/// optimistic <c>Version</c> CAS on review updates, and bounded count/age pruning.
/// </summary>
public sealed class FileTraceOutcomeStore : ITraceOutcomeStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
        new(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly string _filePath;
    private readonly string _directory;
    private readonly SemaphoreSlim _gate;
    private readonly TraceOutcomeOptions _options;
    private readonly TimeProvider _time;

    public FileTraceOutcomeStore(string filePath, TraceOutcomeOptions? options = null, TimeProvider? time = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path is required.", nameof(filePath));
        _filePath = Path.GetFullPath(filePath);
        _directory = Path.GetDirectoryName(_filePath)!;
        _gate = Gates.GetOrAdd(_filePath, _ => new SemaphoreSlim(1, 1));
        _options = options ?? new TraceOutcomeOptions();
        _time = time ?? TimeProvider.System;
    }

    public FileTraceOutcomeStore(SwarmCodeDataPaths paths, TraceOutcomeOptions? options = null, TimeProvider? time = null)
        : this(Path.Combine(paths.MemoryDirectory, "trace-outcomes.json"), options, time)
    {
    }

    public async Task<TraceOutcomeRecord> AddAsync(TraceOutcomeRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Version != 0)
            throw new ArgumentException("A new record must have version 0.", nameof(record));

        var now = _time.GetUtcNow();
        var stored = record with
        {
            RepositoryRoot = NormalizeRoot(record.RepositoryRoot),
            RecordedUtc = record.RecordedUtc == default ? now : record.RecordedUtc,
            Version = 1,
        };

        await WithLockAsync(() =>
        {
            var records = ReadAllUnlocked();
            records.Add(stored);
            records = Prune(records, now);
            WriteAllUnlocked(records);
            return Task.FromResult(0);
        }, ct).ConfigureAwait(false);

        return stored;
    }

    public Task<IReadOnlyList<TraceOutcomeRecord>> ListUnreviewedAsync(string repositoryRoot, int take = 15, CancellationToken ct = default)
    {
        var root = NormalizeRoot(repositoryRoot);
        var now = _time.GetUtcNow();
        return WithLockAsync<IReadOnlyList<TraceOutcomeRecord>>(() =>
        {
            var records = Prune(ReadAllUnlocked(), now);
            IReadOnlyList<TraceOutcomeRecord> result = records
                .Where(r => !r.Reviewed && RepoMemoryProposals.SameRoot(r.RepositoryRoot, root))
                .OrderByDescending(r => r.RecordedUtc).ThenBy(r => r.Id)
                .Take(Math.Clamp(take, 1, 200))
                .ToList();
            return Task.FromResult(result);
        }, ct);
    }

    public Task<IReadOnlyList<TraceOutcomeRecord>> ListRecentAsync(string? repositoryRoot, int take = 50, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        return WithLockAsync<IReadOnlyList<TraceOutcomeRecord>>(() =>
        {
            var records = Prune(ReadAllUnlocked(), now);
            IReadOnlyList<TraceOutcomeRecord> result = records
                .Where(r => repositoryRoot is null || RepoMemoryProposals.SameRoot(r.RepositoryRoot, NormalizeRoot(repositoryRoot)))
                .OrderByDescending(r => r.RecordedUtc).ThenBy(r => r.Id)
                .Take(Math.Clamp(take, 1, 200))
                .ToList();
            return Task.FromResult(result);
        }, ct);
    }

    public Task<TraceOutcomeRecord?> MarkReviewedAsync(Guid id, long expectedVersion, Guid? proposalId, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        return WithLockAsync<TraceOutcomeRecord?>(() =>
        {
            var records = ReadAllUnlocked();
            var idx = records.FindIndex(r => r.Id == id);
            if (idx < 0 || records[idx].Version != expectedVersion)
                return Task.FromResult<TraceOutcomeRecord?>(null);

            var updated = records[idx] with
            {
                Reviewed = true,
                ProposalId = proposalId,
                ReviewedUtc = now,
                Version = records[idx].Version + 1,
            };
            records[idx] = updated;
            records = Prune(records, now);
            WriteAllUnlocked(records);
            return Task.FromResult<TraceOutcomeRecord?>(updated);
        }, ct);
    }

    private List<TraceOutcomeRecord> Prune(List<TraceOutcomeRecord> records, DateTimeOffset now)
    {
        IEnumerable<TraceOutcomeRecord> filtered = records;
        if (_options.MaxAge > TimeSpan.Zero)
        {
            var cutoff = now - _options.MaxAge;
            filtered = filtered.Where(r => r.RecordedUtc >= cutoff);
        }

        var cap = Math.Max(1, _options.MaxRecordsPerRepo);
        return filtered
            .GroupBy(r => r.RepositoryRoot, StringComparer.OrdinalIgnoreCase)
            .SelectMany(g => g.OrderByDescending(r => r.RecordedUtc).ThenBy(r => r.Id).Take(cap))
            .OrderByDescending(r => r.RecordedUtc).ThenBy(r => r.Id)
            .ToList();
    }

    private List<TraceOutcomeRecord> ReadAllUnlocked()
    {
        if (!File.Exists(_filePath)) return [];
        if ((File.GetAttributes(_filePath) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Refusing to read trace outcomes from a reparse point.");
        var bytes = File.ReadAllBytes(_filePath);
        if (bytes.Length == 0) return [];
        try
        {
            return JsonSerializer.Deserialize<List<TraceOutcomeRecord>>(bytes, Json) ?? [];
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Trace outcomes store JSON is corrupt and was preserved without overwriting.", ex);
        }
    }

    private void WriteAllUnlocked(List<TraceOutcomeRecord> records)
    {
        Directory.CreateDirectory(_directory);
        if ((File.GetAttributes(_directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Refusing to write trace outcomes inside a reparse point directory.");

        var tmp = _filePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(records, Json));
            for (var attempt = 0; ; attempt++)
            {
                try { File.Move(tmp, _filePath, overwrite: true); return; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 80)
                {
                    Thread.Sleep(25);
                }
            }
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task<T> WithLockAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_directory);
            var lockPath = _filePath + ".lock";
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            FileStream? fileLock = null;
            while (fileLock is null)
            {
                try
                {
                    fileLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException) when (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(40, ct).ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    throw new TimeoutException("Another Talavine Code process is holding the trace outcomes store.", ex);
                }
            }
            using (fileLock) return await action().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string NormalizeRoot(string root)
        => string.IsNullOrWhiteSpace(root)
            ? string.Empty
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
}
