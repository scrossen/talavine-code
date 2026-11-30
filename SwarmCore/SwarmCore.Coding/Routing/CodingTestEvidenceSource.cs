using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding.RepositorySearch;
using SwarmCore.Coding.Review;
using SwarmCore.Coding.Tools;

namespace SwarmCore.Coding.Routing;

internal readonly record struct CodingTestSourceRead(CodingTestSourceSnapshot? Snapshot, bool ObservedChange = false);

/// <summary>Reads actual checkout bytes, including unsaved-to-Git tracked and untracked changes.</summary>
public static class CodingTestEvidenceSource
{
    private sealed class SourceChangedException() : IOException("The checkout changed during source capture.");
    private const int MaxInventoryBytes = 8 * 1024 * 1024;
    private const int MaxFiles = 50_000;
    private const long MaxSourceBytes = 1024L * 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(25);

    public static async Task<IReadOnlyDictionary<Guid, CodingTestFreshness>> CheckFreshnessAsync(string repositoryRoot,
        IReadOnlyList<CodingTestEvidence> evidence, CancellationToken ct = default)
    {
        var current = evidence.Any(item => item.Source is not null && item.Source == item.SourceAfter)
            ? await TryCaptureAsync(repositoryRoot, ct).ConfigureAwait(false) : null;
        return evidence.DistinctBy(item => item.RunId).ToDictionary(item => item.RunId, item =>
            item.Status == CodingTestRunStatus.SourceChanged || item.Source is not null && item.SourceAfter is not null && item.Source != item.SourceAfter
                ? CodingTestFreshness.Stale
                : current is null || item.Source is null || item.SourceAfter is null ? CodingTestFreshness.Unavailable
                : item.Source == current ? CodingTestFreshness.Current : CodingTestFreshness.Stale);
    }

    public static async Task<IReadOnlyList<CodingTestWatchTarget>> ReadWatchRootsAsync(string repositoryRoot, CancellationToken ct = default)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Timeout);
        try
        {
            var source = await ReadSourceAsync(repositoryRoot, budget.Token).ConfigureAwait(false);
            var roots = new[] { source.CheckoutRoot, source.GitDirectory, source.CommonGitDirectory };
            var files = await ReadIgnoreWatchFilesAsync(source.CheckoutRoot, budget.Token).ConfigureAwait(false);
            return roots.Select(root => new CodingTestWatchTarget(root, true))
                .Concat(files.Select(file => new CodingTestWatchTarget(file, false))).Distinct().ToArray();
        }
        catch (Exception ex) when (IsCaptureFailure(ex, ct)) { return []; }
    }

    internal static async Task<CodingTestSourceSnapshot?> TryCaptureAsync(string repositoryRoot, CancellationToken ct,
        Action<string>? observedFile = null, string? commandDirectory = null)
        => (await ReadCaptureAsync(repositoryRoot, ct, observedFile, commandDirectory).ConfigureAwait(false)).Snapshot;

    internal static async Task<CodingTestSourceRead> ReadCaptureAsync(string repositoryRoot, CancellationToken ct,
        Action<string>? observedFile = null, string? commandDirectory = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Timeout);
        try { return new(await Task.Run(() => CaptureAsync(repositoryRoot, budget.Token, observedFile, commandDirectory), budget.Token).ConfigureAwait(false)); }
        catch (SourceChangedException) { return new(null, ObservedChange: true); }
        catch (Exception ex) when (IsCaptureFailure(ex, ct)) { return default; }
    }

    private static bool IsCaptureFailure(Exception ex, CancellationToken ct) => ex is IOException or UnauthorizedAccessException
        or InvalidOperationException or ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception
        || ex is OperationCanceledException && !ct.IsCancellationRequested;

    private static Task<RepositoryIndexSource> ReadSourceAsync(string working, CancellationToken ct)
        => RepositoryGitInventory.ReadSourceAsync(new CodingWorkspace { RepositoryRoot = working }, ct);

    private static async Task<CodingTestSourceSnapshot?> CaptureAsync(string working, CancellationToken ct, Action<string>? observedFile, string? commandDirectory)
    {
        var source = await ReadSourceAsync(working, ct).ConfigureAwait(false);
        if (!await InSameCheckoutAsync(source, commandDirectory, ct).ConfigureAwait(false)) return null;
        var checkoutIdentity = CheckoutIdentity(source);
        var (tracked, untracked, ignore) = await ReadInventoryAsync(source.CheckoutRoot, ct).ConfigureAwait(false);
        var paths = new SortedDictionary<string, bool>(StringComparer.Ordinal);
        foreach (var entry in Rows(tracked))
        {
            var split = entry.IndexOf('\t');
            // Suspicious flags, staged conflicts, submodules and links need a scope beyond this reader.
            if (split < 10 || !entry.StartsWith("H 100", StringComparison.Ordinal) || !entry.AsSpan(0, split).EndsWith(" 0"))
                return null;
            if (!paths.TryAdd(entry[(split + 1)..], true)) return null;
        }
        foreach (var path in Rows(untracked)) if (!paths.TryAdd(path, false)) return null;
        if (paths.Count > MaxFiles) return null;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, "coding-test-source-v2");
        Append(hash, tracked);
        Append(hash, untracked);
        Append(hash, ignore.Argument);
        Append(hash, ignore.Digest);
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        var directories = new HashSet<string>(StringComparer.Ordinal) { source.CheckoutRoot };
        long bytes = 0;
        foreach (var (path, isTracked) in paths)
        {
            ct.ThrowIfCancellationRequested();
            if (!SafeRelative(path)) return null;
            Append(hash, path);
            var (digest, length) = await DigestAsync(source.CheckoutRoot, path, isTracked, directories, MaxSourceBytes - bytes, ct).ConfigureAwait(false);
            if (digest is null) return null;
            entries.Add(path, digest);
            Append(hash, digest);
            bytes += length;
            observedFile?.Invoke(path);
        }

        // Recheck actual bytes in reverse order. This narrows the edit window for files
        // read early in the first pass and detects writes even when length and mtime are restored.
        directories.Clear();
        directories.Add(source.CheckoutRoot);
        bytes = 0;
        foreach (var (path, isTracked) in paths.Reverse())
        {
            ct.ThrowIfCancellationRequested();
            var (digest, length) = await DigestAsync(source.CheckoutRoot, path, isTracked, directories, MaxSourceBytes - bytes, ct).ConfigureAwait(false);
            if (digest != entries[path]) throw new SourceChangedException();
            bytes += length;
        }

        // Catch changes to the worktree binding, inventory, index and ref while the bytes were being read.
        if (source != await ReadSourceAsync(working, ct).ConfigureAwait(false) || CheckoutIdentity(source) != checkoutIdentity
            || !await InSameCheckoutAsync(source, commandDirectory, ct).ConfigureAwait(false)
            || (tracked, untracked, ignore) != await ReadInventoryAsync(source.CheckoutRoot, ct).ConfigureAwait(false)) throw new SourceChangedException();
        return new(checkoutIdentity, source.Branch, source.Commit, Convert.ToHexString(hash.GetHashAndReset()));
    }

    internal static bool WithinWorkingFolder(string directory, string workingFolder)
    {
        for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
            if (string.Equals(current.FullName, workingFolder, StringComparison.Ordinal)) return true;
        return false;
    }

    private static async Task<bool> InSameCheckoutAsync(RepositoryIndexSource source, string? commandDirectory, CancellationToken ct)
    {
        if (commandDirectory is null || commandDirectory == source.WorkingRoot) return true;
        var command = await ReadSourceAsync(commandDirectory, ct).ConfigureAwait(false);
        return WithinWorkingFolder(command.WorkingRoot, source.WorkingRoot) && command.CheckoutRoot == source.CheckoutRoot
            && command.GitDirectory == source.GitDirectory && command.CommonGitDirectory == source.CommonGitDirectory;
    }

    private static string CheckoutIdentity(RepositoryIndexSource source)
    {
        var directories = new[] { source.CheckoutRoot, source.GitDirectory, source.CommonGitDirectory };
        var identities = directories.Select(path => WindowsFileIdentity.Get(path)?.ToString() ?? Directory.GetCreationTimeUtc(path).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return RepositoryGitInventory.Hash(string.Join('\0', identities.Prepend(source.Key)));
    }

    private static async Task<(string? Digest, long Length)> DigestAsync(string checkout, string path, bool tracked,
        HashSet<string> directories, long remaining, CancellationToken ct)
    {
        var full = Path.GetFullPath(path, checkout);
        if (!CheckParents(full, checkout, directories)) return default;
        var entry = new FileInfo(full);
        var attributes = entry.Attributes;
        if (attributes == (FileAttributes)(-1)) return tracked ? ("deleted", 0) : throw new SourceChangedException();
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return default;
        var lastWrite = entry.LastWriteTimeUtc;
        var length = entry.Length;
        if (length > remaining) return default;
        using var fileHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long readLength = 0;
        if (length > 0)
        {
            await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                while (await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false) is var read && read > 0)
                {
                    if (read > length - readLength) throw new SourceChangedException();
                    fileHash.AppendData(buffer.AsSpan(0, read));
                    readLength += read;
                }
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
        entry.Refresh();
        if (readLength != length || !entry.Exists || entry.Length != length || entry.LastWriteTimeUtc != lastWrite
            || (entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new SourceChangedException();
        var mode = OperatingSystem.IsWindows() ? "" : ":" + ((int)File.GetUnixFileMode(full)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return (Convert.ToHexString(fileHash.GetHashAndReset()) + mode, readLength);
    }

    private static IEnumerable<string> Rows(string value) => value.Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static bool SafeRelative(string path) => path.Length > 0 && !Path.IsPathRooted(path)
        && !path.Any(char.IsControl) && !path.Contains('\\') && !path.Contains(':')
        && path.Split('/').All(component => component is not ("" or "." or ".." or ".git"));

    private static bool CheckParents(string full, string root, HashSet<string> checkedDirectories)
    {
        var parent = Path.GetDirectoryName(full)!;
        if (checkedDirectories.Contains(parent)) return true;
        if (!parent.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !CheckParents(parent, root, checkedDirectories)) return false;
        var info = new DirectoryInfo(parent);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 && info.Attributes != (FileAttributes)(-1)) return false;
        checkedDirectories.Add(parent);
        return true;
    }

    private sealed record IgnoreInput(string Argument, string Digest);

    private static async Task<(string Tracked, string Untracked, IgnoreInput Ignore)> ReadInventoryAsync(string root, CancellationToken ct)
    {
        var ignore = await ReadIgnoreInputAsync(root, ct).ConfigureAwait(false);
        var tracked = await GitReviewProcess.RunAsync(root, ["ls-files", "--full-name", "--stage", "-v", "-z"], MaxInventoryBytes, ct).ConfigureAwait(false);
        var untracked = await GitReviewProcess.RunAsync(root, ["-c", ignore.Argument, "ls-files", "--full-name", "--others", "--exclude-standard", "-z"], MaxInventoryBytes, ct).ConfigureAwait(false);
        if (ignore != await ReadIgnoreInputAsync(root, ct).ConfigureAwait(false)) throw new SourceChangedException();
        return (GitReviewProcess.Utf8.GetString(tracked.Bytes), GitReviewProcess.Utf8.GetString(untracked.Bytes), ignore);
    }

    private static async Task<string> IgnoreArgumentAsync(string root, CancellationToken ct)
    {
        var config = await GitReviewProcess.RunAsync(root, GitIgnoreRules.ConfigQuery, GitReviewProcess.MetadataLimit, ct, allowDiff: true).ConfigureAwait(false);
        return GitIgnoreRules.Override(GitReviewProcess.Utf8.GetString(config.Bytes));
    }

    private static string? IgnorePath(string root, string argument)
    {
        var value = argument[(argument.IndexOf('=') + 1)..];
        return string.IsNullOrEmpty(value) ? null : Path.GetFullPath(value, root);
    }

    private static async Task<IgnoreInput> ReadIgnoreInputAsync(string root, CancellationToken ct)
    {
        var argument = await IgnoreArgumentAsync(root, ct).ConfigureAwait(false);
        if (IgnorePath(root, argument) is not { } path) return new(argument, "disabled");
        var info = new FileInfo(path);
        if (info.Attributes == (FileAttributes)(-1)) return new(argument, "missing");
        var physical = PhysicalPathIdentity.Resolve(path);
        info = new(physical);
        if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0
            || info.Length > MaxInventoryBytes) throw new InvalidOperationException("Git's ignore file could not be verified.");
        if (info.Length == 0) return new(argument, RepositoryGitInventory.Hash(physical));
        var length = info.Length;
        var lastWrite = info.LastWriteTimeUtc;
        await using var stream = new FileStream(physical, FileMode.Open, FileAccess.Read, FileShare.Read, 16 * 1024, FileOptions.Asynchronous);
        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        info.Refresh();
        if (!info.Exists || info.Length != length || info.LastWriteTimeUtc != lastWrite || stream.Length != length
            || PhysicalPathIdentity.Resolve(path) != physical) throw new SourceChangedException();
        return new(argument, RepositoryGitInventory.Hash(physical + "\0" + Convert.ToHexString(SHA256.HashData(bytes))));
    }

    private static async Task<IReadOnlyCollection<string>> ReadIgnoreWatchFilesAsync(string root, CancellationToken ct)
    {
        var targets = new HashSet<string>(StringComparer.Ordinal);
        var argument = await IgnoreArgumentAsync(root, ct).ConfigureAwait(false);
        if (IgnorePath(root, argument) is { } ignore) Add(ignore);
        var config = await GitReviewProcess.TextAsync(root, ["config", "--list", "--includes", "--show-origin", "-z", "--name-only"], ct).ConfigureAwait(false);
        var fields = config.Split('\0');
        for (var i = 0; i + 1 < fields.Length; i += 2)
            if (fields[i].StartsWith("file:", StringComparison.Ordinal)) Add(Path.GetFullPath(fields[i][5..], root));
        // An empty or absent include has no config entries and thus no origin in the listing above.
        // Git still reports the declaring include key, including currently inactive includeIf rules.
        var includes = await GitReviewProcess.RunAsync(root,
            ["config", "--includes", "--show-origin", "--path", "-z", "--get-regexp", @"^(include\.path|includeif\..*\.path)$"],
            GitReviewProcess.MetadataLimit, ct, allowDiff: true).ConfigureAwait(false);
        var entries = GitReviewProcess.Utf8.GetString(includes.Bytes).Split('\0');
        for (var i = 0; i + 1 < entries.Length; i += 2)
        {
            var split = entries[i + 1].IndexOf('\n');
            if (!entries[i].StartsWith("file:", StringComparison.Ordinal) || split < 0)
                throw new InvalidOperationException("Git config include paths could not be observed.");
            var owner = Path.GetFullPath(entries[i][5..], root);
            var path = entries[i + 1][(split + 1)..];
            if (string.IsNullOrEmpty(path) || path.Any(char.IsControl)) throw new InvalidOperationException("Git config include paths could not be observed.");
            Add(Path.GetFullPath(path, Path.GetDirectoryName(owner)!));
        }
        var home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrWhiteSpace(home)) home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (Path.IsPathFullyQualified(home)) Add(Path.Combine(home, ".gitconfig"));
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(configHome) && Path.IsPathFullyQualified(home)) configHome = Path.Combine(home, ".config");
        if (Path.IsPathFullyQualified(configHome)) Add(Path.Combine(configHome, "git", "config"));
        return targets;

        void Add(string path)
        {
            targets.Add(path);
            targets.Add(PhysicalPathIdentity.Resolve(path));
        }
    }

    private static void Append(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }
}
