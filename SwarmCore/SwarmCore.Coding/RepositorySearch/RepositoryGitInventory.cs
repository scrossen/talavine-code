using System.Security.Cryptography;
using System.Text;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Agent.Git;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Tools;

namespace SwarmCore.Coding.RepositorySearch;

internal static class RepositoryGitInventory
{
    private const int MaxOutput = 3 * 1024 * 1024;

    internal sealed record Inventory(string Hash, IReadOnlyDictionary<string, RepositoryFileExclusion?> Entries)
    {
        public bool Includes(string path) => Entries.TryGetValue(path, out var exclusion) && exclusion is null;
    }

    public static async Task<RepositoryIndexSource> ReadSourceAsync(CodingWorkspace workspace, CancellationToken ct)
    {
        if (workspace.TaskWorktree is { } binding) await TaskWorktrees.ValidateBindingAsync(binding, ct).ConfigureAwait(false);
        if (!Directory.Exists(workspace.FullRoot)) throw new DirectoryNotFoundException("The working folder is unavailable.");
        var working = PhysicalPathIdentity.Resolve(workspace.FullRoot);
        var result = await RunAsync(working, ["rev-parse", "--path-format=absolute", "--show-toplevel", "--absolute-git-dir", "--git-common-dir"], false, ct).ConfigureAwait(false);
        var paths = result.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(path => path.TrimEnd('\r')).ToArray();
        if (paths.Length != 3 || paths.Any(path => !Path.IsPathFullyQualified(path) || !Directory.Exists(path)))
            throw new InvalidOperationException("Open a Git working folder to search repository files.");

        var checkout = PhysicalPathIdentity.Resolve(paths[0]);
        var git = PhysicalPathIdentity.Resolve(paths[1]);
        var common = PhysicalPathIdentity.Resolve(paths[2]);
        if (!EditorPathPolicy.IsUnder(working, checkout) || (workspace.TaskWorktree is { } task
            && (!SamePath(task.Worktree.Path, checkout) || !SamePath(task.Worktree.WorkingRoot, working)
                || !SamePath(task.CommonGitDirectory, common))))
            throw new TaskWorktreeUnavailableException("The working folder no longer belongs to the recorded Git checkout.");

        var branch = await RunAsync(working, ["symbolic-ref", "-q", "HEAD"], true, ct).ConfigureAwait(false);
        var commit = await RunAsync(working, ["rev-parse", "--verify", "-q", "HEAD"], true, ct).ConfigureAwait(false);
        var key = Hash(string.Join('\0', working, checkout, git, common));
        return new(key, working, checkout, git, common, EmptyAsNull(branch), EmptyAsNull(commit));
    }

    public static async Task<Inventory> ReadAsync(RepositoryIndexSource source, string? cacheRoot, CancellationToken ct)
    {
        var root = source.WorkingRoot;
        var ignore = GitIgnoreRules.Override(await RunAsync(root, GitIgnoreRules.ConfigQuery, true, ct).ConfigureAwait(false));
        string[] scope = ["--", "."];
        if (cacheRoot is not null && EditorPathPolicy.IsUnder(cacheRoot, root))
        {
            var relativeCache = Path.GetRelativePath(source.CheckoutRoot, cacheRoot).Replace('\\', '/');
            scope = [.. scope, ":(exclude,top,literal)" + relativeCache];
        }
        var staged = await RunAsync(root, ["ls-files", "--full-name", "--stage", "-z", .. scope], false, ct).ConfigureAwait(false);
        var deleted = await RunAsync(root, ["ls-files", "--full-name", "--deleted", "-z", .. scope], false, ct).ConfigureAwait(false);
        var untracked = await RunAsync(root, ["-c", ignore, "ls-files", "--full-name", "--others", "--exclude-standard", "-z", .. scope], false, ct).ConfigureAwait(false);
        var ignored = await RunAsync(root, ["-c", ignore, "ls-files", "--full-name", "--others", "--ignored", "--exclude-standard", "--directory", "-z", .. scope], false, ct).ConfigureAwait(false);
        var entries = new Dictionary<string, RepositoryFileExclusion?>(StringComparer.Ordinal);
        foreach (var record in Rows(staged))
        {
            var tab = record.IndexOf('\t');
            if (tab < 7) throw new InvalidOperationException("Git returned an unreadable file inventory.");
            var mode = record[..6];
            var exclusion = mode switch
            {
                "120000" => (RepositoryFileExclusion?)RepositoryFileExclusion.Linked,
                "160000" => RepositoryFileExclusion.Submodule,
                "100644" or "100755" => null,
                _ => RepositoryFileExclusion.Unreadable,
            };
            var path = record[(tab + 1)..];
            if (exclusion is not null || !entries.ContainsKey(path)) entries[path] = exclusion;
        }
        foreach (var path in Rows(untracked)) entries.TryAdd(path, path.EndsWith('/') ? RepositoryFileExclusion.Submodule : null);
        foreach (var path in Rows(ignored)) entries.TryAdd(path, RepositoryFileExclusion.Ignored);
        var missing = Rows(deleted).ToHashSet(StringComparer.Ordinal);
        var effective = new Dictionary<string, RepositoryFileExclusion?>(StringComparer.Ordinal);
        var directories = new Dictionary<string, RepositoryFileExclusion?>(StringComparer.Ordinal);
        var eligibility = new StringBuilder();
        foreach (var (checkoutPath, exclusion) in entries.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var relative = RepositoryFileEvidence.WorkingRelativePath(source, checkoutPath);
            if (relative is null) continue;
            var reason = exclusion ?? RepositoryFileEvidence.PathExclusion(relative)
                ?? RepositoryFileEvidence.AncestorExclusion(root, relative, directories);
            if (reason is null && missing.Contains(checkoutPath)) reason = RepositoryFileExclusion.Missing;
            if (reason is null && cacheRoot is not null && EditorPathPolicy.IsUnder(Path.GetFullPath(relative, root), cacheRoot))
                reason = RepositoryFileExclusion.Generated;
            effective.Add(relative, reason);
            if (reason is { } excluded) eligibility.Append((int)excluded).Append('\t').Append(relative).Append('\0');
        }

        return new(Hash(string.Join('\0', staged, untracked, ignored, deleted, eligibility.ToString())), effective);
    }

    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string? EmptyAsNull(string value) => value.Trim() is { Length: > 0 } text ? text : null;
    private static IEnumerable<string> Rows(string value) => value.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    private static bool SamePath(string a, string b) => string.Equals(PhysicalPathIdentity.Resolve(a), b, StringComparison.Ordinal);

    internal static async Task<bool> MayUseEditorFileAsync(string root, string relativePath, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(relativePath, root))!;
        return (await IgnoredChildrenAsync(root, directory, [relativePath], ct).ConfigureAwait(false)).Count == 0;
    }

    /// <summary>Fresh ignore decisions for immediate children of one directory. Names use NUL-delimited UTF-8.</summary>
    internal static async Task<IReadOnlySet<string>> IgnoredChildrenAsync(string root, string directory,
        IReadOnlyList<string> paths, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (paths.Count > 256 || paths.Any(p => p.Length is 0 or > 512 || p.Contains('\0')))
            throw new ArgumentException("The ignore query exceeds its bounded input.");
        if (paths.Count == 0) return new HashSet<string>(StringComparer.Ordinal);
        var ignoreFilePresent = false;
        for (var dir = new DirectoryInfo(directory); dir != null; dir = dir.Parent)
        {
            ignoreFilePresent |= File.Exists(Path.Combine(dir.FullName, ".gitignore"));
            if (!Path.Exists(Path.Combine(dir.FullName, ".git"))) continue;
            var ignore = GitIgnoreRules.Override(await RunAsync(root, GitIgnoreRules.ConfigQuery, true, ct).ConfigureAwait(false));
            var excluded = await RunAsync(root, ["-c", ignore, "check-ignore", "--no-index", "--stdin", "-z"], true, ct,
                string.Join('\0', paths) + '\0').ConfigureAwait(false);
            return Rows(excluded).ToHashSet(StringComparer.Ordinal);
        }
        // A plain folder with ignore rules has no repository to interpret those rules.
        return ignoreFilePresent ? paths.ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
    }

    private static async Task<string> RunAsync(string root, string[] args, bool allowMissing, CancellationToken ct, string? input = null)
    {
        var start = GitInvocation.CreateStartInfo(root, args);
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        if (input is not null) start.StandardInputEncoding = new UTF8Encoding(false);
        using var process = ChildProcessLauncher.Start(start);
        var output = ReadBoundedAsync(process.StandardOutput, MaxOutput, ct);
        var error = ReadBoundedAsync(process.StandardError, 8 * 1024, ct);
        try
        {
            if (input is not null) await process.StandardInput.WriteAsync(input.AsMemory(), ct).ConfigureAwait(false);
            process.StandardInput.Close();
            await (await Task.WhenAny(output, error).ConfigureAwait(false)).ConfigureAwait(false);
            var stdout = await output.ConfigureAwait(false);
            var stderr = await error.ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            if (process.ExitCode == 0 || (allowMissing && process.ExitCode == 1)) return stdout;
            if (args[0] == "rev-parse" && args.Contains("--show-toplevel"))
                throw new InvalidOperationException("Open a Git working folder to search repository files.");
            var reason = stderr.Trim().Split('\n')[0];
            throw new InvalidOperationException($"Git could not read the working folder. {reason}");
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            throw;
        }
    }

    private static async Task<string> ReadBoundedAsync(TextReader reader, int maxChars, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        while (await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false) is var read && read > 0)
        {
            if (read > maxChars - text.Length)
                throw new InvalidOperationException("The Git file inventory exceeds the local search limit. Open a smaller project folder.");
            text.Append(buffer, 0, read);
        }
        return text.ToString();
    }
}
