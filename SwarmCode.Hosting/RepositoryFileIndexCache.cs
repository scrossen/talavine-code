using System.Text.Json;
using SwarmCore.Abstractions.IO;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Abstractions.Scheduling;
using SwarmCore.Coding.RepositorySearch;

namespace SwarmCode.Hosting;

/// <summary>Profile-local disposable metadata, atomically replaced under a cross-process revision check.</summary>
public sealed class RepositoryFileIndexCache(SwarmCodeDataPaths paths) : IRepositoryFileIndexCache
{
    private const int MaxCacheFileBytes = 40 * 1024 * 1024;
    private const int RetainedIndexes = 12;
    private const string Suffix = ".file-index.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 12 };

    public string Root { get; } = Path.Combine(PhysicalPathIdentity.Resolve(paths.RootDirectory), "repository-file-index");

    public async Task<RepositoryIndexSnapshot?> ReadAsync(string key, CancellationToken ct)
    {
        var path = CachePath(key);
        if (!Directory.Exists(Root)) return null;
        using var lease = await AcquireAsync(ct).ConfigureAwait(false);
        return Read(path, key);
    }

    public async Task<bool> TryCommitAsync(RepositoryIndexSnapshot snapshot, string? expectedRevision, CancellationToken ct)
    {
        var key = snapshot.Source.Key;
        var path = CachePath(key);
        if (!IsValid(snapshot, key)) throw new InvalidDataException("The repository index could not be saved.");
        Directory.CreateDirectory(Root);
        using var lease = await AcquireAsync(ct).ConfigureAwait(false);
        if (Read(path, key)?.Revision != expectedRevision) return false;
        ct.ThrowIfCancellationRequested();
        AtomicJsonFile.Write(path, snapshot, Json);
        TryPrune(path);
        return true;
    }

    private string CachePath(string key)
    {
        if (!HashIsValid(key)) throw new ArgumentException("Invalid repository index identity.", nameof(key));
        return Path.Combine(Root, key + Suffix);
    }

    private static RepositoryIndexSnapshot? Read(string path, string key)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length > MaxCacheFileBytes) return null;
            var snapshot = AtomicJsonFile.Read<RepositoryIndexSnapshot>(path, Json);
            return snapshot is not null && IsValid(snapshot, key) ? snapshot : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static bool IsValid(RepositoryIndexSnapshot snapshot, string key)
        => snapshot.Schema == RepositoryFileIndex.Schema && Guid.TryParseExact(snapshot.Revision, "N", out _)
            && snapshot.Source is not null && snapshot.Source.Key == key && HashIsValid(snapshot.InventoryHash)
            && snapshot.Files is not null && snapshot.Files.Count <= RepositoryFileIndex.MaxIndexedFiles
            && snapshot.Files.All(file => file is not null && file.RelativePath is { Length: > 0 and <= 512 }
                && HashIsValid(file.Sha256) && file.Length is >= 0 and <= RepositoryFileIndex.MaxFileBytes)
            && snapshot.Files.Select(file => file.RelativePath).Distinct(StringComparer.Ordinal).Count() == snapshot.Files.Count
            && snapshot.Exclusions is not null && snapshot.Exclusions.Count <= Enum.GetValues<RepositoryFileExclusion>().Length
            && snapshot.Exclusions.All(item => item is not null && Enum.IsDefined(item.Reason) && item.Count >= 0
                && item.Examples is not null && item.Examples.Count <= 8 && item.Examples.All(example => example is { Length: <= 4096 }));

    private static bool HashIsValid(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private async Task<FileStream> AcquireAsync(CancellationToken ct)
    {
        var root = new DirectoryInfo(Root);
        if (root.LinkTarget is not null || root.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("The local file index folder uses a filesystem link.");
        var lockPath = Path.Combine(Root, "write.lease");
        if (new FileInfo(lockPath).LinkTarget is not null) throw new InvalidOperationException("The local file index lease uses a filesystem link.");
        var until = DateTimeOffset.UtcNow.AddSeconds(2);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (ExclusiveFileLease.TryOpen(lockPath) is { } lease) return lease;
            if (DateTimeOffset.UtcNow >= until) throw new TimeoutException("Another window is updating the file index. Try again.");
            await Task.Delay(30, ct).ConfigureAwait(false);
        }
    }

    private void TryPrune(string current)
    {
        bool Protect(string path) => path == current;
        try
        {
            ManagedScratch.PruneFiles(Root, "*" + Suffix, 0, TimeSpan.FromDays(30), Protect);
            ManagedScratch.PruneFiles(Root, "*" + Suffix, RetainedIndexes, TimeSpan.Zero, Protect);
            ManagedScratch.PruneFiles(Root, "*" + Suffix + ".tmp-*", 0, TimeSpan.FromDays(1));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
