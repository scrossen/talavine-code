using System.Security.Cryptography;
using System.Text.Json;
using SwarmCore.Abstractions.IO;
using SwarmCore.Agent.Git;
using SwarmCore.Coding.Tools;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Agents;

public sealed record TaskWorktreeSnapshotFile(string Path, char Staged, char Working, bool Untracked);
public sealed record TaskWorktreeSnapshotPreview(string CommonGitDirectory, TaskCheckout Source, string Fingerprint,
    IReadOnlyList<TaskWorktreeSnapshotFile> Files);
public sealed record TaskWorktreeSnapshotSelection(TaskWorktreeSnapshotPreview Preview, IReadOnlyList<string> IncludedUntracked);

/// <summary>Owns the exact working bytes and stage records approved for one new task checkout.</summary>
public sealed class TaskWorktreeSnapshot : IDisposable
{
    private const int MaxChangedFiles = 2_000;
    private const long MaxChangedBytes = 256L * 1024 * 1024;
    private const long MaxIndexBytes = 16L * 1024 * 1024;
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(25);
    private static readonly IReadOnlyDictionary<string, string> ReadOnlyGit = new Dictionary<string, string> { ["GIT_OPTIONAL_LOCKS"] = "0" };
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly ScratchLease _scratch;
    private readonly Frame _frame;
    private readonly HashSet<string> _untracked;
    private readonly TaskWorktreeChoices _source;

    private TaskWorktreeSnapshot(ScratchLease scratch, Frame frame, HashSet<string> untracked, TaskWorktreeChoices source)
        => (_scratch, _frame, _untracked, _source) = (scratch, frame, untracked, source);

    public static async Task<TaskWorktreeSnapshotPreview> PreviewAsync(TaskWorktreeChoices choices, TaskBranch branch,
        string scratchRoot, CancellationToken ct = default)
    {
        ManagedScratch.Sweep(scratchRoot);
        using var scratch = ManagedScratch.Create(scratchRoot, "task-preview");
        var frame = await ScanAsync(choices, branch, scratch.Path, blobs: null, ct).ConfigureAwait(false);
        return new(choices.CommonGitDirectory, choices.Destination, frame.Fingerprint, frame.Files.Select(file => file.Change).ToArray());
    }

    public static async Task<TaskWorktreeSnapshot> CaptureAsync(TaskWorktreeChoices choices, TaskBranch branch,
        TaskWorktreeSnapshotSelection selection, string scratchRoot, CancellationToken ct = default)
    {
        if (selection.Preview.Source != choices.Destination || selection.Preview.CommonGitDirectory != choices.CommonGitDirectory)
            throw StaleSource();
        var untracked = selection.IncludedUntracked.ToHashSet(StringComparer.Ordinal);
        if (untracked.Any(path => !selection.Preview.Files.Any(file => file.Untracked && file.Path == path)))
            throw new InvalidOperationException("Review the untracked files before including them in this task.");
        ManagedScratch.Sweep(scratchRoot);
        var scratch = ManagedScratch.Create(scratchRoot, "task-capture");
        try
        {
            var frame = await ScanAsync(choices, branch, scratch.Path, untracked, ct).ConfigureAwait(false);
            if (frame.Fingerprint != selection.Preview.Fingerprint
                || untracked.Any(path => !frame.Files.Any(file => file.Change.Untracked && file.Change.Path == path)))
                throw StaleSource();
            return new(scratch, frame, untracked, choices);
        }
        catch { scratch.Dispose(); throw; }
    }

    /// <summary>Rechecks the source just before Git creates the new checkout. The copied bytes are never reread from it during application.</summary>
    public async Task VerifySourceAsync(TaskWorktreeChoices choices, TaskBranch branch, CancellationToken ct = default)
    {
        var latest = await ScanAsync(choices, branch, _scratch.Path, blobs: null, ct).ConfigureAwait(false);
        if (latest.Fingerprint != _frame.Fingerprint) throw StaleSource();
    }

    /// <summary>The caller retains this lease through the task catalog publication.</summary>
    public async Task<Publication> ApplyAsync(TaskWorktreeBinding target, CancellationToken ct = default)
    {
        if (target.Ownership != TaskWorktreeOwnership.Managed || target.CommonGitDirectory != _source.CommonGitDirectory
            || target.DestinationPath != _source.Destination.Path || target.Worktree.BaseCommit != _source.Destination.Commit
            || target.DestinationCommit != _source.Destination.Commit || target.DestinationRef != _source.Destination.Ref
            || PathComparer.Equals(target.Worktree.Path, _source.Destination.Path))
            throw new InvalidOperationException("This snapshot can only be applied to a new worktree from its reviewed source.");
        await TaskWorktrees.ValidateBindingAsync(target, ct).ConfigureAwait(false);
        var root = SandboxPathResolver.ResolvePhysicalPath(target.Worktree.Path);
        if (await GitWorktreeSafety.CleanupBlockerAsync(root, ct).ConfigureAwait(false) is not null)
            throw new InvalidOperationException("The new checkout changed before the snapshot was applied. Its files were kept.");
        var owner = target.SnapshotOwner ?? throw new InvalidOperationException("The new checkout has no durable snapshot owner.");
        var fence = await TaskSnapshotCheckoutFence.AcquireAsync(root, target.Worktree.BaseCommit, owner, ct).ConfigureAwait(false);
        try
        {
            await VerifyTargetIdentityAsync(root, target, fence, ct).ConfigureAwait(false);
            var baseIndex = ReadStage(await GitAsync(root, ["ls-files", "--stage", "-z"], ct).ConfigureAwait(false));
            await CheckTargetIgnoredAsync(root, ct).ConfigureAwait(false);

            var updates = baseIndex.Keys.Where(path => !_frame.Stage.ContainsKey(path))
                .Select(path => $"0 {new string('0', target.Worktree.BaseCommit.Length)}\t{path}\0")
                .Concat(_frame.Stage.Where(entry => !baseIndex.TryGetValue(entry.Key, out var original) || original != entry.Value)
                    .Select(entry => $"{entry.Value.Mode} {entry.Value.ObjectId}\t{entry.Key}\0"));
            var stageInput = string.Concat(updates);
            await ApplyFilesAsync(root, baseIndex, ct).ConfigureAwait(false);
            if (stageInput.Length != 0)
                await GitAsync(root, ["update-index", "-z", "--index-info"], ct, IndexEnvironment(fence.PrivateIndex), stageInput).ConfigureAwait(false);
            fence.PublishIndex();

            var publication = new Publication(fence, token => VerifyPublicationAsync(root, target, fence, token));
            await publication.VerifyAsync(ct).ConfigureAwait(false);
            return publication;
        }
        catch { fence.Dispose(); throw; }
    }

    public sealed class Publication : IDisposable
    {
        private readonly IDisposable _fence;
        private readonly Func<CancellationToken, Task> _verify;

        internal Publication(IDisposable fence, Func<CancellationToken, Task> verify) => (_fence, _verify) = (fence, verify);
        public Task VerifyAsync(CancellationToken ct = default) => _verify(ct);
        public void Dispose() => _fence.Dispose();
    }

    private async Task ApplyFilesAsync(string root, IReadOnlyDictionary<string, IndexEntry> baseIndex, CancellationToken ct)
    {
        var changes = _frame.Files.Where(file => file.Change.Staged != '.' || !file.Change.Untracked || _untracked.Contains(file.Change.Path)).ToArray();
        var baseline = new Dictionary<string, FileStamp>(StringComparer.Ordinal);
        foreach (var file in changes)
        {
            var relative = file.Change.Path;
            var path = CheckedPath(root, relative);
            if (!File.Exists(path)) continue;
            if (!baseIndex.ContainsKey(relative)) throw ChangedTarget(relative);
            baseline.Add(relative, await StampAsync(path, null, MaxChangedBytes, ct).ConfigureAwait(false));
        }
        if ((await ReadTargetStatusAsync(root, baseIndex, ct).ConfigureAwait(false)).Length != 0)
            throw new InvalidOperationException("The new checkout changed before the snapshot was applied. Its files were kept.");

        foreach (var file in changes.Where(file => file.Blob is null))
        {
            ct.ThrowIfCancellationRequested();
            var relative = file.Change.Path;
            var path = CheckedPath(root, relative);
            if (baseline.TryGetValue(relative, out var before))
            {
                await RequireFileStampAsync(path, before, relative, ct).ConfigureAwait(false);
                File.Delete(path);
            }
            else if (File.Exists(path)) throw ChangedTarget(relative);
        }
        foreach (var file in changes.Where(file => file.Blob is not null))
        {
            var relative = file.Change.Path;
            var path = CheckedPath(root, relative);
            if (Directory.Exists(path)) RemoveVerifiedEmptyDirectories(root, relative, baseIndex.Keys);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var source = File.OpenRead(file.Blob!);
            if (baseline.TryGetValue(relative, out var before))
            {
                await using var output = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 64 * 1024, useAsync: true);
                if (await StampAsync(path, null, MaxChangedBytes, ct).ConfigureAwait(false) != before) throw ChangedTarget(relative);
                output.SetLength(0);
                await source.CopyToAsync(output, ct).ConfigureAwait(false);
            }
            else
            {
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
                await source.CopyToAsync(output, ct).ConfigureAwait(false);
            }
            if (!OperatingSystem.IsWindows() && file.Stamp?.Mode is { } mode) File.SetUnixFileMode(path, (UnixFileMode)mode);
        }
    }

    private static void RemoveVerifiedEmptyDirectories(string root, string relative, IEnumerable<string> baselinePaths)
    {
        var prefix = relative + "/";
        var directories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in baselinePaths.Where(path => path.StartsWith(prefix, StringComparison.Ordinal)))
        {
            for (var left = child.LastIndexOf('/'); left >= relative.Length; left = child.LastIndexOf('/', left - 1))
                directories.Add(child[..left]);
        }
        if (!directories.Contains(relative)) throw ChangedTarget(relative);
        foreach (var directory in directories.OrderByDescending(path => path.Length))
        {
            var path = CheckedPath(root, directory);
            if (!Directory.Exists(path)) continue;
            if (Directory.EnumerateFileSystemEntries(path).Any()) throw ChangedTarget(directory);
            Directory.Delete(path, recursive: false);
        }
    }

    private static async Task RequireFileStampAsync(string path, FileStamp expected, string relative, CancellationToken ct)
    {
        if (!File.Exists(path) || await StampAsync(path, null, MaxChangedBytes, ct).ConfigureAwait(false) != expected)
            throw ChangedTarget(relative);
    }

    private static InvalidOperationException ChangedTarget(string path)
        => new($"The new checkout changed at {path}. Its files were kept.");

    private async Task VerifyPublicationAsync(string root, TaskWorktreeBinding target, TaskSnapshotCheckoutFence fence, CancellationToken ct)
    {
        await VerifyTargetIdentityAsync(root, target, fence, ct).ConfigureAwait(false);

        var verifiedIndex = await GitAsync(root, ["ls-files", "--stage", "-z"], ct).ConfigureAwait(false);
        if (verifiedIndex != _frame.StageRecords)
            throw new InvalidOperationException("The new checkout's staged files did not match the snapshot. Its files were kept.");
        var expected = _frame.Files.Select(file => file.Change with { Untracked = file.Change.Untracked && _untracked.Contains(file.Change.Path) })
            .Where(file => file.Staged != '.' || file.Working != '.' || file.Untracked);
        var status = await ReadTargetStatusAsync(root, _frame.Stage, ct).ConfigureAwait(false);
        if (!ReadStatus(status).SequenceEqual(expected))
            throw new InvalidOperationException("The new checkout contains changes outside the reviewed snapshot. Its files were kept.");
        await CheckTargetIgnoredAsync(root, ct).ConfigureAwait(false);
        foreach (var file in _frame.Files)
        {
            var path = CheckedPath(root, file.Change.Path);
            var exists = File.Exists(path);
            if (file.Blob is null ? exists : !exists || await StampAsync(path, null, MaxChangedBytes, ct).ConfigureAwait(false) != file.Stamp)
                throw new InvalidOperationException($"The new checkout's file {file.Change.Path} did not match the snapshot. Its files were kept.");
        }
        await VerifyTargetIdentityAsync(root, target, fence, ct).ConfigureAwait(false);
    }

    private static async Task VerifyTargetIdentityAsync(string root, TaskWorktreeBinding target, TaskSnapshotCheckoutFence fence, CancellationToken ct)
    {
        fence.CheckOwnership();
        await TaskWorktrees.ValidateBindingAsync(target, ct).ConfigureAwait(false);
        if ((await GitAsync(root, ["rev-parse", "--verify", "HEAD"], ct).ConfigureAwait(false)).Trim() != target.Worktree.BaseCommit)
            throw new InvalidOperationException("The new checkout moved from its reviewed starting commit. Its files were kept.");
    }

    private async Task<string> ReadTargetStatusAsync(string root, IReadOnlyDictionary<string, IndexEntry> stage, CancellationToken ct)
    {
        var environment = await SeedScanIndexAsync(root, _scratch.Path, stage, ct).ConfigureAwait(false);
        return await GitAsync(root, await StatusArgumentsAsync(root, ct).ConfigureAwait(false), ct, environment).ConfigureAwait(false);
    }

    private static async Task CheckTargetIgnoredAsync(string root, CancellationToken ct)
    {
        var args = new[] { "-c", "core.excludesFile=" + await ExcludesFileAsync(root, ct).ConfigureAwait(false),
            "ls-files", "--others", "--ignored", "--exclude-standard", "--directory", "-z" };
        if ((await GitAsync(root, args, ct).ConfigureAwait(false)).Length != 0)
            throw new InvalidOperationException("Unexpected ignored files appeared in the new checkout. Its files were kept.");
    }

    private static async Task<Frame> ScanAsync(TaskWorktreeChoices choices, TaskBranch branch, string scratchRoot,
        HashSet<string>? blobs, CancellationToken ct)
    {
        await TaskWorktrees.CheckSnapshotBaseAsync(choices, branch, ct).ConfigureAwait(false);
        var root = SandboxPathResolver.ResolvePhysicalPath(choices.Destination.Path);
        if (await GitWorktreeSafety.HasActiveOperationAsync(root, ct).ConfigureAwait(false))
            throw new InvalidOperationException("Finish the Git operation in the source checkout before including its changes.");
        await CheckIndexConfigurationAsync(root, ct).ConfigureAwait(false);
        var index = Path.GetFullPath((await GitAsync(root, ["rev-parse", "--git-path", "index"], ct).ConfigureAwait(false)).Trim(), root);
        var originalIndex = await IndexFingerprintAsync(index, ct).ConfigureAwait(false);

        var stageRecords = await GitAsync(root, ["ls-files", "--stage", "-z"], ct).ConfigureAwait(false);
        var stage = ReadStage(stageRecords);
        var baseline = await GitAsync(root, ["ls-tree", "-r", "--full-tree", "-z", branch.Commit], ct).ConfigureAwait(false);
        if (stage.Values.Any(entry => entry.Mode == "160000") || baseline.Split('\0').Any(entry => entry.StartsWith("160000 ", StringComparison.Ordinal)))
            throw new InvalidOperationException("This checkout uses Git submodules. Start the task from committed files.");
        var flags = await GitAsync(root, ["ls-files", "-v", "-z"], ct).ConfigureAwait(false);
        if (flags.Split('\0').Any(flag => flag.Length > 0 && (flag[0] == 'S' || char.IsLower(flag[0]))))
            throw new InvalidOperationException("The source index uses skip-worktree or assume-unchanged flags. Start from committed files or clear those flags in Git.");

        var statusArgs = await StatusArgumentsAsync(root, ct).ConfigureAwait(false);
        _ = ReadStatus(await GitAsync(root, statusArgs, ct).ConfigureAwait(false)); // Validate intent-to-add and conflicts on the original index.
        // Seed an index with zeroed stat data. Git must check the actual tracked content even if an external editor
        // rewrites bytes without changing the source file's timestamp or length.
        var scanEnvironment = await SeedScanIndexAsync(root, scratchRoot, stage, ct).ConfigureAwait(false);
        var status = await ReadSnapshotStatusAsync(root, scratchRoot, statusArgs, scanEnvironment, ct).ConfigureAwait(false);
        var changes = ReadStatus(status);
        if (changes.Count > MaxChangedFiles)
            throw new InvalidOperationException($"The source has more than {MaxChangedFiles:N0} changed files. Start from committed files instead.");
        if (changes.Count != 0)
        {
            var baselinePaths = baseline.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(row => row[(row.IndexOf('\t') + 1)..]);
            await CheckCaseAliasesAsync(root, baselinePaths.Concat(stage.Keys).Concat(changes.Select(file => file.Path)), ct).ConfigureAwait(false);
        }

        long bytes = 0;
        var files = new List<SnapshotFile>();
        foreach (var change in changes)
        {
            ct.ThrowIfCancellationRequested();
            var path = CheckedPath(root, change.Path);
            if (!change.Untracked && (change.Working == 'D' || change.Staged == 'D' && change.Working == '.'))
            {
                // A tracking deletion can leave a working directory of independently selected files at the same name.
                if (change.Working == 'D' && File.Exists(path)) throw StaleSource();
                files.Add(new(change, null, null));
                continue;
            }
            if (Directory.Exists(path) || !File.Exists(path)) throw StaleSource();
            if (new FileInfo(path).Length > MaxChangedBytes - bytes)
                throw new InvalidOperationException("The changed files exceed the 256 MB snapshot limit. Start from committed files instead.");
            var blob = blobs is not null && (!change.Untracked || blobs.Contains(change.Path))
                ? Path.Combine(scratchRoot, Guid.NewGuid().ToString("N") + ".file") : null;
            var stamp = await StampAsync(path, blob, MaxChangedBytes - bytes, ct).ConfigureAwait(false);
            bytes += stamp.Length;
            if (bytes > MaxChangedBytes) throw new InvalidOperationException("The changed files exceed the 256 MB snapshot limit.");
            files.Add(new(change, stamp, blob));
        }
        if (originalIndex != await IndexFingerprintAsync(index, ct).ConfigureAwait(false)
            || status != await ReadSnapshotStatusAsync(root, scratchRoot, statusArgs, scanEnvironment, ct).ConfigureAwait(false))
            throw StaleSource();
        await TaskWorktrees.CheckSnapshotBaseAsync(choices, branch, ct).ConfigureAwait(false);
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            choices.CommonGitDirectory, choices.Destination, Index = originalIndex, Stage = stageRecords,
            Files = files.Select(file => new { file.Change, file.Stamp }),
        })));
        return new(fingerprint, stageRecords, stage, files);
    }

    private static async Task<IReadOnlyDictionary<string, string>> SeedScanIndexAsync(string root, string scratchRoot,
        IReadOnlyDictionary<string, IndexEntry> stage, CancellationToken ct)
    {
        var environment = IndexEnvironment(Path.Combine(scratchRoot, Guid.NewGuid().ToString("N") + ".index"));
        await GitAsync(root, ["read-tree", "--empty"], ct, environment).ConfigureAwait(false);
        if (stage.Count > 0)
        {
            var input = string.Concat(stage.Select(entry => $"{entry.Value.Mode} {entry.Value.ObjectId}\t{entry.Key}\0"));
            await GitAsync(root, ["update-index", "-z", "--index-info"], ct, environment, input).ConfigureAwait(false);
        }
        return environment;
    }

    private static IReadOnlyDictionary<string, string> IndexEnvironment(string index)
        => new Dictionary<string, string>(ReadOnlyGit) { ["GIT_INDEX_FILE"] = index };

    private static async Task<string[]> StatusArgumentsAsync(string root, CancellationToken ct)
    {
        // Restore only the ignore pattern file for this read-only inventory so globally ignored untracked files
        // cannot become selectable when the general Git hardening blanks core.excludesFile.
        var excludes = await ExcludesFileAsync(root, ct).ConfigureAwait(false);
        return ["-c", "core.excludesFile=" + excludes, "status", "--porcelain=v2", "-z", "--no-renames", "--untracked-files=all", "--ignore-submodules=all"];
    }

    private static async Task CheckCaseAliasesAsync(string root, IEnumerable<string> paths, CancellationToken ct)
    {
        var (exit, value, error) = await GitProcess.RunAsync(root, ["config", "--bool", "--get", "core.ignorecase"], GitTimeout, ct).ConfigureAwait(false);
        if (exit is not (0 or 1)) throw new InvalidOperationException(GitProcess.ErrorText(exit, value, error));
        if (!OperatingSystem.IsWindows() && value.Trim() != "true") return;
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            for (var length = path.Length; length > 0; length = path.LastIndexOf('/', length - 1))
            {
                var name = path[..length];
                if (names.TryGetValue(name, out var prior) && prior != name)
                    throw new InvalidOperationException($"The paths {prior} and {name} differ only by case. Commit the case-only rename before including current changes.");
                names[name] = name;
            }
        }
    }

    private static async Task<string> ReadSnapshotStatusAsync(string root, string scratchRoot, string[] args,
        IReadOnlyDictionary<string, string> environment, CancellationToken ct)
    {
        var status = await GitAsync(root, args, ct, environment).ConfigureAwait(false);
        var scratchParent = SandboxPathResolver.ResolvePhysicalPath(Path.GetDirectoryName(scratchRoot)!);
        if (!SwarmCore.Coding.Ide.EditorPathPolicy.IsUnder(scratchParent, root) || PathComparer.Equals(scratchParent, root)) return status;
        var prefix = "? " + Path.GetRelativePath(root, scratchParent).Replace(Path.DirectorySeparatorChar, '/') + "/";
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Join('\0', status.Split('\0').Where(row => !row.StartsWith(prefix, comparison)));
    }

    private static async Task<string> ExcludesFileAsync(string root, CancellationToken ct)
    {
        var configured = await GitAsync(root, ["config", "--includes", "--show-scope", "--path", "-z", "--get-all", "core.excludesFile"], ct).ConfigureAwait(false);
        var fields = configured.Split('\0');
        for (var index = fields.Length - 3; index >= 0; index -= 2)
            if (fields[index] != "command") return fields[index + 1];

        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(config))
        {
            var home = Environment.GetEnvironmentVariable("HOME");
            if (string.IsNullOrWhiteSpace(home)) home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home)) return "";
            config = Path.Combine(home, ".config");
        }
        return Path.Combine(config, "git", "ignore");
    }

    private static IReadOnlyDictionary<string, IndexEntry> ReadStage(string listing)
    {
        var stage = new Dictionary<string, IndexEntry>(StringComparer.Ordinal);
        foreach (var row in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = row.IndexOf('\t');
            var fields = tab < 0 ? Array.Empty<string>() : row[..tab].Split(' ');
            if (fields.Length != 3 || fields[2] != "0")
                throw new InvalidOperationException("Resolve the source index conflicts before including current changes.");
            if (!stage.TryAdd(row[(tab + 1)..], new(fields[0], fields[1])))
                throw new InvalidOperationException("The source index contains paths that this filesystem cannot keep distinct.");
        }
        return stage;
    }

    private static IReadOnlyList<TaskWorktreeSnapshotFile> ReadStatus(string status)
    {
        var files = new Dictionary<string, TaskWorktreeSnapshotFile>(StringComparer.Ordinal);
        foreach (var row in status.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (row.StartsWith("? ", StringComparison.Ordinal))
            {
                var path = row[2..];
                files[path] = files.TryGetValue(path, out var existing) ? existing with { Untracked = true } : new(path, '.', '.', true);
                continue;
            }
            if (row.StartsWith("u ", StringComparison.Ordinal)) throw new InvalidOperationException("Resolve the source index conflicts before including current changes.");
            var fields = row.Split(' ', 9);
            if (fields.Length != 9 || fields[0] != "1" || fields[1].Length != 2)
                throw new InvalidOperationException("Git returned an unsupported checkout status. Start from committed files instead.");
            if (fields[1] == ".A")
                throw new InvalidOperationException("The source index contains intent-to-add entries. Finish staging or remove those entries in Git.");
            if (fields[2] != "N..." || fields.Skip(3).Take(3).Any(mode => mode is not ("000000" or "100644" or "100755")))
                throw new InvalidOperationException("Changed symbolic links, submodules and special file types cannot be copied into a task snapshot.");
            var pathName = fields[8];
            var untracked = files.TryGetValue(pathName, out var file) && file.Untracked;
            files[pathName] = new(pathName, fields[1][0], fields[1][1], untracked);
        }
        return files.Values.OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
    }

    private static string CheckedPath(string root, string path)
    {
        if (path.Contains('\\') || path.Split('/').Any(part => part is "" or "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"The path {path} cannot be copied safely.");
        var full = Path.GetFullPath(path, root);
        if (!SwarmCore.Coding.Ide.EditorPathPolicy.IsUnder(full, root) || !PathComparer.Equals(full, SandboxPathResolver.ResolvePhysicalPath(full)))
            throw new InvalidOperationException($"The path {path} uses a symbolic link or leaves the checkout. It cannot be copied safely.");
        for (var directory = Path.GetDirectoryName(full); directory is not null && !PathComparer.Equals(directory, root); directory = Path.GetDirectoryName(directory))
            if (File.Exists(Path.Combine(directory, ".git")) || Directory.Exists(Path.Combine(directory, ".git")))
                throw new InvalidOperationException($"The path {path} belongs to a nested Git checkout. Start from committed files instead.");
        return full;
    }

    private static async Task<FileStamp> StampAsync(string path, string? copy, long limit, CancellationToken ct)
    {
        var mode = OperatingSystem.IsWindows() ? (int?)null : (int)(File.GetUnixFileMode(path) & (UnixFileMode)0x1ff);
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var destination = copy is null ? null : new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
        var buffer = new byte[64 * 1024];
        long total = 0;
        int count;
        while ((count = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            total += count;
            if (total > limit) throw new InvalidOperationException("The changed files exceed the snapshot size limit.");
            hash.AppendData(buffer, 0, count);
            if (destination is not null) await destination.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
        }
        return new(Convert.ToHexString(hash.GetHashAndReset()), total, mode);
    }

    private static async Task<string?> IndexFingerprintAsync(string path, CancellationToken ct)
    {
        if (File.Exists(path + ".lock")) throw new InvalidOperationException("Git is updating the source index. Try again when that operation finishes.");
        var index = new FileInfo(path);
        if (!index.Exists) return null;
        if (index.Length > MaxIndexBytes || index.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("The source index is too large or uses a filesystem link. Start from committed files instead.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    private static async Task CheckIndexConfigurationAsync(string root, CancellationToken ct)
    {
        foreach (var setting in new[] { "core.sparseCheckout", "index.sparse", "core.splitIndex", "extensions.worktreeConfig" })
        {
            var (exit, value, error) = await GitProcess.RunAsync(root, ["config", "--bool", "--get", setting], GitTimeout, ct).ConfigureAwait(false);
            if (exit is not (0 or 1)) throw new InvalidOperationException(GitProcess.ErrorText(exit, value, error));
            if (value.Trim() == "true") throw new InvalidOperationException($"The source uses {setting}. Start the task from committed files instead.");
        }
        if ((await GitAsync(root, ["rev-parse", "--shared-index-path"], ct).ConfigureAwait(false)).Trim().Length != 0)
            throw new InvalidOperationException("The source has a split index. Start the task from committed files instead.");
    }

    private static async Task<string> GitAsync(string root, string[] args, CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null, string? input = null)
    {
        IReadOnlyList<string> drivers = [];
        if (GitInvocation.RunsRepositoryDrivers(args))
        {
            var (failure, overrides) = await GitProcess.QueryDriversAsync(root, GitTimeout, ct).ConfigureAwait(false);
            if (failure is { } failed) throw new InvalidOperationException(GitProcess.ErrorText(failed.ExitCode, failed.Stdout, failed.Stderr));
            drivers = overrides;
        }
        // The host-owned scratch index and its lock may exceed the Windows path limit.
        var arguments = OperatingSystem.IsWindows() ? ["-c", "core.longpaths=true", .. args] : args;
        var (exit, output, error) = await GitProcess.RunWithDriversAsync(root, arguments, drivers, GitTimeout, ct, environment ?? ReadOnlyGit, input).ConfigureAwait(false);
        if (exit != 0) throw new InvalidOperationException(GitProcess.ErrorText(exit, output, error));
        return output;
    }

    private static InvalidOperationException StaleSource() => new("The source changed since the preview. Preview the current changes again.");
    public void Dispose() => _scratch.Dispose();

    private sealed record Frame(string Fingerprint, string StageRecords, IReadOnlyDictionary<string, IndexEntry> Stage, IReadOnlyList<SnapshotFile> Files);
    private sealed record IndexEntry(string Mode, string ObjectId);
    private sealed record FileStamp(string Hash, long Length, int? Mode);
    private sealed record SnapshotFile(TaskWorktreeSnapshotFile Change, FileStamp? Stamp, string? Blob);
}
