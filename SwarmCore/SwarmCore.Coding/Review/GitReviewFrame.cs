using System.Security.Cryptography;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.RepositorySearch;
using SwarmCore.Coding.Tools;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Review;

internal sealed record GitReviewFrame(GitReviewRevision Revision, string FullPath, string? HeadMode, string? IndexMode,
    byte[]? Head, byte[]? Index, byte[]? Worktree, byte[]? WorkingForDiff, bool UsesCrLf, string? Limitation)
{
    public const int MaxFileBytes = 256 * 1024;

    public static async Task<GitReviewFrame> ReadAsync(CodingWorkspace workspace, string path, string? originalPath, CancellationToken ct)
    {
        ValidatePath(path);
        var source = await RepositoryGitInventory.ReadSourceAsync(workspace, ct).ConfigureAwait(false);
        var directoryIdentity = TaskCreationIdentity.Capture(source.WorkingRoot, source.CheckoutRoot, source.GitDirectory, source.CommonGitDirectory);
        var root = source.WorkingRoot;
        var full = Path.GetFullPath(path, root);
        var checkoutPath = Path.GetRelativePath(source.CheckoutRoot, full).Replace('\\', '/');
        var headEntries = source.Commit is { } commit
            ? ExactRecords(await GitReviewProcess.TextAsync(source.CheckoutRoot,
                ["--literal-pathspecs", "ls-tree", "-z", commit, "--", checkoutPath], ct).ConfigureAwait(false), '\t', checkoutPath) : "";
        var indexEntries = ExactRecords(await GitReviewProcess.TextAsync(source.CheckoutRoot,
            ["--literal-pathspecs", "ls-files", "--stage", "-z", "--", checkoutPath], ct).ConfigureAwait(false), '\t', checkoutPath);
        var flags = ExactRecords(await GitReviewProcess.TextAsync(source.CheckoutRoot,
            ["--literal-pathspecs", "ls-files", "-v", "-z", "--", checkoutPath], ct).ConfigureAwait(false), ' ', checkoutPath);
        var timeout = TimeSpan.FromSeconds(8);
        var (failure, drivers) = await GitProcess.QueryDriversAsync(root, timeout, ct).ConfigureAwait(false);
        if (failure is { } failed) throw new InvalidOperationException(GitProcess.ErrorText(failed.ExitCode, failed.Stdout, failed.Stderr));
        var ignoreConfig = await GitReviewProcess.RunAsync(root, GitIgnoreRules.ConfigQuery, GitReviewProcess.MetadataLimit, ct, allowDiff: true).ConfigureAwait(false);
        var ignore = GitIgnoreRules.Override(GitReviewProcess.Utf8.GetString(ignoreConfig.Bytes));
        var (statusExit, status, statusError) = await GitProcess.RunWithDriversAsync(root,
            ["-c", ignore, "--literal-pathspecs", "status", "--porcelain=v2", "-z", "--untracked-files=all", "--", path], drivers, timeout, ct,
            new Dictionary<string, string> { ["GIT_OPTIONAL_LOCKS"] = "0" }).ConfigureAwait(false);
        if (statusExit != 0) throw new InvalidOperationException(GitProcess.ErrorText(statusExit, status, statusError));
        var attributes = await GitReviewProcess.TextAsync(root,
            ["--literal-pathspecs", "check-attr", "-z", "filter", "text", "eol", "working-tree-encoding", "ident", "diff", "--", path], ct).ConfigureAwait(false);
        var (settings, _) = await GitReviewProcess.RunAsync(root, ["config", "--get-regexp",
            "^(core\\.autocrlf|core\\.filemode|core\\.sparsecheckout|core\\.splitindex|index\\.sparse)$"], GitReviewProcess.MetadataLimit,
            ct, allowDiff: true).ConfigureAwait(false);
        var config = GitReviewProcess.Utf8.GetString(settings);
        var rules = RepositoryGitInventory.Hash(string.Join('\0', flags, status, attributes, config));
        var head = ParseEntry(headEntries, staged: false);
        var index = ParseEntry(indexEntries, staged: true);
        var reason = DescribeUnsupported(headEntries, indexEntries, originalPath, flags, status, attributes, config, head, index);
        if (reason is not null) return Frame(null, null, null, null, reason);
        if (head is null && index is null && !status.Split('\0').Contains("? " + checkoutPath, StringComparer.Ordinal))
            return Frame(null, null, null, null, "Git does not list this path as an unignored, untracked file.");

        var (working, mode, problem) = await ReadFileAsync(root, path, index?.Mode, config, ct).ConfigureAwait(false);
        if (problem is not null) return Frame(null, null, null, mode, problem);
        var old = await ReadBlobAsync(root, head, ct).ConfigureAwait(false);
        var staged = await ReadBlobAsync(root, index, ct).ConfigureAwait(false);
        if ((head is not null && old is null) || (index is not null && staged is null))
            reason = "This file exceeds the 256 KiB review limit.";
        else if (!GitReviewPatch.IsText(old) || !GitReviewPatch.IsText(staged) || !GitReviewPatch.IsText(working))
            reason = "This binary or non-UTF-8 file can be reviewed by status only.";
        var compare = working;
        var usesCrLf = false;
        if (reason is null && working is not null && NormalizeLineEndings(config, attributes))
        {
            var text = GitReviewProcess.Utf8.GetString(working);
            var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
            if (normalized.Contains('\r') || staged is not null && Array.IndexOf(staged, (byte)'\r') >= 0
                || normalized != text && text.Replace("\r\n", "", StringComparison.Ordinal).Contains('\n'))
                reason = "This file has mixed or previously staged CRLF line endings. Review this change in Git.";
            else if (normalized != text)
            {
                usesCrLf = true;
                compare = GitReviewProcess.Utf8.GetBytes(normalized);
            }
        }
        return Frame(old, staged, working, mode, reason, compare, usesCrLf);

        GitReviewFrame Frame(byte[]? old, byte[]? staged, byte[]? working, string? mode, string? limitation,
            byte[]? comparable = null, bool crlf = false)
            => new(new GitReviewRevision(source, path, originalPath, EmptyAsNull(headEntries), EmptyAsNull(indexEntries), Hash(working), mode, rules)
                { CheckoutIdentity = directoryIdentity },
                full, head?.Mode, index?.Mode, old, staged, working, comparable, crlf, limitation);
    }

    public static string? Hash(byte[]? bytes) => bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes));

    // A literal Git pathspec can include descendants. Only one exact path belongs to this review.
    private static string ExactRecords(string records, char separator, string path)
        => string.Concat(records.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(record => record.IndexOf(separator) is var split && split >= 0 && record.AsSpan(split + 1).SequenceEqual(path))
            .Select(record => record + "\0"));

    private static string? DescribeUnsupported(string headEntries, string indexEntries, string? originalPath, string flags,
        string status, string attributes, string config, GitEntry? head, GitEntry? index)
    {
        if (originalPath is not null || status.StartsWith("2 ", StringComparison.Ordinal))
            return "Renamed or copied files are shown by status. Use Git to change both paths together.";
        if (headEntries.Length > 0 && head is null || indexEntries.Length > 0 && index is null)
            return "This path has conflicting or unsupported Git entries. Resolve them in Git before editing it here.";
        if (head?.Mode is not (null or "100644" or "100755") || index?.Mode is not (null or "100644" or "100755"))
            return "Git links, submodules and special file types are shown by status only.";
        if (flags.Split('\0', StringSplitOptions.RemoveEmptyEntries).Any(flag => flag[0] == 'S' || char.IsLower(flag[0]))
            || status.StartsWith("1 .A ", StringComparison.Ordinal) || status.StartsWith("u ", StringComparison.Ordinal))
            return "Resolve the index conflicts or remove intent-to-add, skip-worktree or assume-unchanged flags in Git first.";
        var values = attributes.Split('\0');
        for (var i = 2; i < values.Length; i += 3)
            if (values[i] is not ("unspecified" or "unset"))
                return "This file uses Git attributes that can transform its bytes. Review or stage it in Git.";
        if (IsOn(ConfigValue(config, "core.sparsecheckout")) || IsOn(ConfigValue(config, "core.splitindex")) || IsOn(ConfigValue(config, "index.sparse")))
            return "This checkout uses a sparse or split index. Review changes in Git.";
        return null;
    }

    private static async Task<(byte[]? Bytes, string? Mode, string? Problem)> ReadFileAsync(string root, string relative,
        string? indexMode, string config, CancellationToken ct)
    {
        var full = Path.GetFullPath(relative, root);
        if (!EditorPathPolicy.IsUnder(full, root) || RepositoryFileEvidence.AncestorExclusion(root, relative) is not null
            || !string.Equals(full, SandboxPathResolver.ResolvePhysicalPath(full), PathComparison))
            return (null, null, "Linked paths and nested Git folders cannot be edited from this review.");
        var file = new FileInfo(full);
        if (file.LinkTarget is not null || Directory.Exists(full)) return (null, null, "This path is a link or a directory.");
        if (!file.Exists) return (null, null, null);
        using var handle = RepositoryFileEvidence.Open(full);
        if (handle is null || handle.IsInvalid || !RepositoryFileEvidence.OpenedAt(handle, full))
            return (null, null, "The reviewed file could not be opened safely.");
        var length = RandomAccess.GetLength(handle);
        if (length > MaxFileBytes) return (null, null, "This file exceeds the 256 KiB review limit.");
        var content = new byte[(int)length];
        var read = 0;
        while (read < content.Length)
        {
            var count = await RandomAccess.ReadAsync(handle, content.AsMemory(read), read, ct).ConfigureAwait(false);
            if (count == 0) return (null, null, "The file changed while it was read. Refresh changes.");
            read += count;
        }
        if (!RepositoryFileEvidence.OpenedAt(handle, full) || RandomAccess.GetLength(handle) != length)
            return (null, null, "The file changed while it was read. Refresh changes.");
        var mode = OperatingSystem.IsWindows() || ConfigValue(config, "core.filemode") is "false" or "no" or "off" or "0"
            ? indexMode ?? "100644" : File.GetUnixFileMode(full).HasFlag(UnixFileMode.UserExecute) ? "100755" : "100644";
        return (content, mode, null);
    }

    private static async Task<byte[]?> ReadBlobAsync(string root, GitEntry? entry, CancellationToken ct)
    {
        if (entry is null) return null;
        var response = await GitReviewProcess.RunAsync(root, ["cat-file", "blob", entry.ObjectId], MaxFileBytes, ct,
            admitTruncation: true).ConfigureAwait(false);
        return response.Truncated ? null : response.Bytes;
    }

    private static GitEntry? ParseEntry(string records, bool staged)
    {
        var lines = records.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != 1) return null;
        var separator = lines[0].IndexOf('\t');
        if (separator <= 0) return null;
        var fields = lines[0][..separator].Split(' ');
        if (fields.Length != 3 || (staged ? fields[2] != "0" : fields[1] != "blob")) return null;
        var objectId = fields[staged ? 1 : 2];
        return objectId.Length is 40 or 64 && objectId.All(char.IsAsciiHexDigit) ? new(fields[0], objectId) : null;
    }

    private static void ValidatePath(string path)
    {
        if (path.Length is 0 or > 512 || Path.IsPathRooted(path) || path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl)
            || path.Split('/').Any(part => part is "" or "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The changed file path cannot be reviewed safely.");
    }

    private static string? EmptyAsNull(string text) => text.Length == 0 ? null : text;
    private static bool IsOn(string? setting) => setting is "true" or "yes" or "on" or "1";

    private static string? ConfigValue(string config, string key)
    {
        var entry = config.Split('\n', StringSplitOptions.TrimEntries).LastOrDefault(line => line.StartsWith(key + " ", StringComparison.Ordinal));
        return entry?[(key.Length + 1)..].ToLowerInvariant();
    }

    private static bool NormalizeLineEndings(string config, string attributes)
    {
        var setting = ConfigValue(config, "core.autocrlf");
        return (IsOn(setting) || setting == "input") && !attributes.Contains("\0text\0unset\0", StringComparison.Ordinal);
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private sealed record GitEntry(string Mode, string ObjectId);
}
