using System.Security.Cryptography;
using SwarmCore.Coding.Tools;

namespace SwarmCore.Coding.Routing;

/// <summary>
/// Bounded, read-only evidence across one host invocation. A delta says that workspace bytes changed
/// during the call, not that every changed path belongs to it or may be committed or replayed.
/// </summary>
internal sealed class WorkspaceChangeSnapshot(string root, string? tree, string? policyHash,
    string attributePaths, string[] ignored, Dictionary<string, string?> before)
{
    private const int MaxPaths = 2048;
    private const int MaxEntries = 4096;
    private const long MaxFileBytes = 16 * 1024 * 1024;
    private const long MaxTotalBytes = 64 * 1024 * 1024;

    internal static async Task<WorkspaceChangeSnapshot?> CaptureAsync(string? workspace, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workspace)) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var root = Path.GetFullPath(workspace);
            if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return null;
            string? tree = null;
            string? config = null;
            var attributePaths = "";
            string[] ignored = [];
            if (HasRepository(root))
            {
                var head = await GitProcess.RunAsync(root, ["rev-parse", "--verify", "HEAD^{tree}"], TimeSpan.FromSeconds(10), budget.Token).ConfigureAwait(false);
                tree = head.ExitCode == 0 ? head.Stdout.Trim()
                    : head.ExitCode == 128 ? (await ReadGit(root, ["hash-object", "-t", "tree", "--stdin"], budget.Token).ConfigureAwait(false)).Trim()
                    : throw new IOException("The repository baseline is unavailable.");
                if (tree.Length is not (40 or 64) || tree.Any(c => !Uri.IsHexDigit(c))) return null;
                // Sparse/assume-unchanged entries do not establish a comparable working-file baseline.
                var entries = await ReadGit(root, ["ls-files", "-v", "-z", "--", "."], budget.Token).ConfigureAwait(false);
                var files = entries.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                if (files.Length > 100_000 || entries.Length > 4 * 1024 * 1024
                    || files.Any(e => !e.StartsWith("H ", StringComparison.Ordinal))) return null;
                attributePaths = string.Concat(files.Select(e => e[2..] + "\0"));
                config = await PolicyHash(root, attributePaths, budget.Token).ConfigureAwait(false);
                ignored = (await ReadGit(root, ["ls-files", "--others", "--ignored", "--exclude-standard", "--directory", "-z", "--", "."], budget.Token).ConfigureAwait(false))
                    .Split('\0', StringSplitOptions.RemoveEmptyEntries);
                if (ignored.Length > MaxPaths) return null;
            }
            var paths = await Paths(root, tree, budget.Token).ConfigureAwait(false);
            return new(root, tree, config, attributePaths, ignored, await Hashes(root, paths, budget.Token).ConfigureAwait(false));
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    internal async Task<bool> HasChangedAsync(CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var paths = await Paths(root, tree, budget.Token).ConfigureAwait(false);
            paths.UnionWith(before.Keys);
            if (paths.Count > MaxPaths) return false;
            var after = await Hashes(root, paths, budget.Token).ConfigureAwait(false);
            bool? stablePolicy = null;
            foreach (var (path, hash) in after)
            {
                if (before.TryGetValue(path, out var prior))
                {
                    if (prior != hash) return true;
                }
                // Index-only edits can report a candidate without changing a working file.
                else if (tree is null ? hash is not null
                    : (stablePolicy ??= policyHash == await PolicyHash(root, attributePaths, budget.Token).ConfigureAwait(false))
                        && await OriginalContentChanged(path, hash, budget.Token).ConfigureAwait(false)) return true;
            }
            return false;
        }
        // Optional diagnostics must never lose the original command's result, including on cancellation.
        catch (Exception) { return false; }
    }

    private async Task<bool> OriginalContentChanged(string path, string? hash, CancellationToken ct)
    {
        var entry = await ReadGit(root, ["ls-tree", "-z", tree!, "--", path], ct).ConfigureAwait(false);
        if (entry.Length == 0)
            // An ignored file can predate this call even though it was absent from the dirty set.
            return hash is not null && !ignored.Any(p => p.EndsWith('/')
                ? path.Length >= p.Length && NativeCommitSnapshot.PathComparer.Equals(path[..p.Length], p)
                : NativeCommitSnapshot.PathComparer.Equals(p, path));
        if (hash is null) return true;
        var header = entry.Split('\t', 2)[0].Split(' ');
        if (header.Length != 3 || header[1] != "blob") return false;
        // Content filters can make a clean index differ from physical bytes. Unknown/custom
        // transformations are deliberately not accepted as evidence for a formerly clean file.
        var attributes = (await ReadGit(root, ["check-attr", "-z", "filter", "--", path], ct).ConfigureAwait(false))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (attributes.Length != 3 || attributes[2] is not ("unspecified" or "unset")) return false;
        var current = (await ReadGit(root, ["hash-object", "--path=" + path, "--", path], ct).ConfigureAwait(false)).Trim();
        return !current.Equals(header[2], StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> PolicyHash(string root, string paths, CancellationToken ct)
    {
        // Config and attribute values stay in memory and are never logged, returned or persisted.
        var config = await ReadGit(root, ["config", "--null", "--list"], ct).ConfigureAwait(false);
        var attributes = await GitProcess.RunWithDriversAsync(root, ["check-attr", "--all", "-z", "--stdin"], [],
            TimeSpan.FromSeconds(10), ct, standardInput: paths).ConfigureAwait(false);
        if (attributes.ExitCode != 0) throw new IOException("Workspace attributes could not be compared.");
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(config + "\0" + attributes.Stdout)));
    }

    private static bool HasRepository(string root)
    {
        for (var current = new DirectoryInfo(root); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, ".git")) || Directory.Exists(Path.Combine(current.FullName, ".git"))) return true;
        return false;
    }

    private static async Task<HashSet<string>> Paths(string root, string? tree, CancellationToken ct)
    {
        var paths = new HashSet<string>(NativeCommitSnapshot.PathComparer);
        if (tree is not null)
        {
            foreach (var path in (await ReadGit(root,
                         ["diff", "--no-ext-diff", "--no-textconv", "--name-only", "--relative", "-z", tree, "--", "."], ct).ConfigureAwait(false))
                     .Split('\0', StringSplitOptions.RemoveEmptyEntries)) Add(path);
            foreach (var path in (await ReadGit(root, ["ls-files", "--others", "--exclude-standard", "-z", "--", "."], ct).ConfigureAwait(false))
                     .Split('\0', StringSplitOptions.RemoveEmptyEntries)) Add(path);
        }
        else Walk(root);
        return paths;

        void Add(string path)
        {
            var relative = NativeCommitSnapshot.RelativeFile(root, path) ?? throw new IOException("An evidence path is linked or outside the workspace.");
            paths.Add(relative);
            if (paths.Count > MaxPaths) throw new IOException("Workspace evidence exceeds its path budget.");
        }
        void Walk(string directory)
        {
            var pending = new Stack<string>();
            pending.Push(directory);
            var entries = 0;
            while (pending.TryPop(out var current))
            {
                ct.ThrowIfCancellationRequested();
                foreach (var entry in Directory.EnumerateFileSystemEntries(current))
                {
                    if (++entries > MaxEntries) throw new IOException("Workspace evidence exceeds its entry budget.");
                    if (Path.GetFileName(entry).Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                    if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked workspace evidence is unavailable.");
                    if (Directory.Exists(entry)) pending.Push(entry);
                    else Add(Path.GetRelativePath(root, entry));
                }
            }
        }
    }

    private static async Task<Dictionary<string, string?>> Hashes(string root, IEnumerable<string> paths, CancellationToken ct)
    {
        var result = new Dictionary<string, string?>(NativeCommitSnapshot.PathComparer);
        long bytes = 0;
        foreach (var path in paths)
        {
            if (NativeCommitSnapshot.RelativeFile(root, path) is null) throw new IOException("The evidence path changed.");
            var absolute = Path.Combine(root, path);
            if (!File.Exists(absolute))
            {
                if (Directory.Exists(absolute)) throw new IOException("A file became a directory.");
                result[path] = null;
                continue;
            }
            await using var file = new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
            if (file.Length > MaxFileBytes || bytes + file.Length > MaxTotalBytes) throw new IOException("Workspace evidence exceeds its byte budget.");
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long fileBytes = 0;
            int read;
            while ((read = await file.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
            {
                if ((fileBytes += read) > MaxFileBytes || (bytes += read) > MaxTotalBytes) throw new IOException("Workspace evidence exceeds its byte budget.");
                hasher.AppendData(buffer.AsSpan(0, read));
            }
            result[path] = Convert.ToHexString(hasher.GetHashAndReset());
        }
        return result;
    }

    private static async Task<string> ReadGit(string root, string[] args, CancellationToken ct)
    {
        var result = await GitProcess.RunAsync(root, args, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new IOException("Workspace evidence could not be read.");
        return result.Stdout;
    }
}

/// <summary>Concurrent bridge calls may not borrow one another's workspace evidence.</summary>
internal sealed class WorkspaceObservation : IDisposable
{
    private static readonly object Gate = new();
    private static readonly HashSet<WorkspaceObservation> Active = [];
    private readonly string _root;
    private bool _overlapped;
    private WorkspaceObservation(string root) => _root = root;

    internal static WorkspaceObservation? Begin(string? workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace)) return null;
        string root;
        try
        {
            var absolute = Path.GetFullPath(workspace);
            root = Path.GetPathRoot(absolute)!;
            foreach (var part in Path.GetRelativePath(root, absolute).Split(
                         [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == ".") continue;
                var directory = new DirectoryInfo(Path.Combine(root, part));
                root = (directory.Attributes & FileAttributes.ReparsePoint) == 0 ? directory.FullName
                    : directory.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? throw new IOException("Unresolved workspace alias.");
                if (!Directory.Exists(root)) return null;
            }
            root = Path.TrimEndingDirectorySeparator(root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException) { return null; }
        var observation = new WorkspaceObservation(root);
        lock (Gate)
        {
            foreach (var other in Active)
                if (Overlaps(root, other._root)) observation._overlapped = other._overlapped = true;
            Active.Add(observation);
        }
        return observation;
    }

    private static bool Overlaps(string left, string right)
    {
        // Case-insensitive comparison on macOS is conservative even on a case-sensitive volume.
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        static string Prefix(string path) => Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
        return left.Equals(right, comparison)
            || left.StartsWith(Prefix(right), comparison)
            || right.StartsWith(Prefix(left), comparison);
    }

    internal bool Complete()
    {
        lock (Gate) { Active.Remove(this); return !_overlapped; }
    }

    public void Dispose() { lock (Gate) Active.Remove(this); }
}
