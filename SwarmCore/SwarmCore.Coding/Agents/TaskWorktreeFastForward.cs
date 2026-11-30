using SwarmCore.Abstractions.IO;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding.Tools;

namespace SwarmCore.Coding.Agents;

/// <summary>A fast-forward whose live checkout could need inspection before another integration.</summary>
public sealed class TaskWorktreeIntegrationException(string message, Exception inner) : InvalidOperationException(message, inner);

internal static class TaskWorktreeFastForward
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public static async Task ApplyAsync(TaskWorktreeBinding binding, TaskWorktreeReview reviewed, string scratchRoot, string operationId, CancellationToken ct)
    {
        var destination = binding.DestinationPath;
        await CheckSupportedAsync(destination, reviewed, ct).ConfigureAwait(false);
        var index = await IndexPathAsync(destination, ct).ConfigureAwait(false);
        if (!File.Exists(index)) throw new InvalidOperationException("The destination Git index is missing.");
        if (File.GetAttributes(index).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("Integration requires a regular Git index file.");
        var indexLock = index + ".lock";
        var privateIndex = PrivateIndexPath(index, operationId);
        var preparedMarker = privateIndex + ".owner";
        var (failure, drivers) = await GitProcess.QueryDriversAsync(destination, Timeout, ct).ConfigureAwait(false);
        if (failure is { } failed) throw new InvalidOperationException(GitProcess.ErrorText(failed.ExitCode, failed.Stdout, failed.Stderr));
        ManagedScratch.Sweep(scratchRoot);
        using var scratch = ManagedScratch.Create(scratchRoot, "worktree-integration");
        var admin = Path.Combine(scratch.Path, "git");
        Directory.CreateDirectory(Path.Combine(admin, "logs"));
        await File.WriteAllTextAsync(Path.Combine(admin, "HEAD"), reviewed.DestinationCommit + "\n", ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(admin, "commondir"), binding.CommonGitDirectory.Replace('\\', '/') + "\n", ct).ConfigureAwait(false);
        var detached = new Dictionary<string, string>
        {
            ["GIT_DIR"] = admin,
            ["GIT_WORK_TREE"] = destination,
            ["GIT_INDEX_FILE"] = privateIndex,
        };
        var readOnly = new Dictionary<string, string> { ["GIT_OPTIONAL_LOCKS"] = "0" };

        var ownsIndexLock = false;
        var checkoutMayHaveChanged = false;
        IChildProcess? refs = null;
        try
        {
            await using (var reservation = new FileStream(preparedMarker, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await reservation.WriteAsync(MarkerBytes(operationId), ct).ConfigureAwait(false);
                reservation.Flush(flushToDisk: true);
            }
            File.Move(preparedMarker, indexLock, overwrite: false);
            ownsIndexLock = true;
            File.Copy(index, privateIndex, overwrite: false);
            // The real index lock fences normal Git checkout writers. Prepare the real HEAD update too: the
            // files ref backend holds HEAD.lock and the branch's ref lock until the transaction commits or aborts.
            var start = GitProcess.CreateStartInfo(destination, ["update-ref", "-m", "Talavine task fast-forward", "--stdin"]);
            start.StandardInputEncoding = new System.Text.UTF8Encoding(false);
            refs = ChildProcessLauncher.Start(start) ?? throw new InvalidOperationException("Git could not prepare the destination update.");
            var stderr = refs.StandardError.ReadToEndAsync();
            await WriteAsync(refs, $"start\nupdate HEAD {reviewed.SourceCommit} {reviewed.DestinationCommit}\nprepare\n", ct).ConfigureAwait(false);
            await ExpectAsync(refs, "start: ok", stderr, ct).ConfigureAwait(false);
            await ExpectAsync(refs, "prepare: ok", stderr, ct).ConfigureAwait(false);

            var realBranch = await RequiredAsync(destination, ["symbolic-ref", "--quiet", "HEAD"], ct).ConfigureAwait(false);
            if (realBranch != binding.DestinationRef) throw new InvalidOperationException("The destination switched branches. Compare again before integrating.");
            if (await GitWorktreeSafety.HasActiveOperationAsync(destination, ct).ConfigureAwait(false))
                throw new InvalidOperationException("Finish the Git operation already in progress in the destination.");
            if (!string.IsNullOrEmpty(await GitTextAsync(["status", "--porcelain", "--untracked-files=all"], readOnly, ct).ConfigureAwait(false)))
                throw new InvalidOperationException("The destination has uncommitted changes.");

            // Only the private HEAD and index can change during this merge. Git still checks the actual
            // checkout, including ignored collisions, while the immutable real index marker fences other Git writers.
            checkoutMayHaveChanged = true;
            var merge = await GitProcess.RunWithDriversAsync(destination,
                ["merge", "--ff-only", "--no-edit", "--no-autostash", "--no-overwrite-ignore", reviewed.SourceCommit],
                drivers, Timeout, ct, detached).ConfigureAwait(false);
            if (merge.ExitCode != 0)
            {
                checkoutMayHaveChanged = !string.IsNullOrEmpty(await GitTextAsync(["status", "--porcelain", "--untracked-files=all"], readOnly, ct).ConfigureAwait(false));
                throw new InvalidOperationException(GitProcess.ErrorText(merge.ExitCode, merge.Stdout, merge.Stderr));
            }
            var actualHead = await GitTextAsync(["rev-parse", "--verify", "HEAD"], detached, ct).ConfigureAwait(false);
            var indexTree = await GitTextAsync(["write-tree"], detached, ct).ConfigureAwait(false);
            var reviewedTree = await GitTextAsync(["rev-parse", "--verify", reviewed.SourceCommit + "^{tree}"], detached, ct).ConfigureAwait(false);
            if (actualHead != reviewed.SourceCommit || indexTree != reviewedTree)
                throw new InvalidOperationException("Git did not prepare the exact reviewed tree.");
            await GitTextAsync(["diff-files", "--quiet", "--ignore-submodules=all"], detached, ct).ConfigureAwait(false);

            await WriteAsync(refs, "commit\n", ct).ConfigureAwait(false);
            await ExpectAsync(refs, "commit: ok", stderr, ct).ConfigureAwait(false);
            File.Move(privateIndex, index, overwrite: true);
            checkoutMayHaveChanged = false;
        }
        catch (Exception ex) when (checkoutMayHaveChanged)
        {
            throw new TaskWorktreeIntegrationException("Integration stopped after Git began updating the checkout. Review the destination and its index before retrying.", ex);
        }
        finally
        {
            if (refs is not null)
            {
                using (refs)
                {
                    if (!refs.HasExited)
                    {
                        try { refs.StandardInput.Close(); }
                        catch (IOException) { }
                        if (!refs.WaitForExit(TimeSpan.FromSeconds(2))) refs.Kill(entireProcessTree: true);
                    }
                }
            }
            if (!checkoutMayHaveChanged)
            {
                try
                {
                    DeleteOwnedMarker(preparedMarker, operationId);
                    if (ownsIndexLock)
                    {
                        File.Delete(privateIndex);
                        DeleteOwnedMarker(indexLock, operationId);
                    }
                }
                catch (Exception ex) when (ownsIndexLock && ex is IOException or UnauthorizedAccessException)
                {
                    throw new TaskWorktreeIntegrationException("Git finished but could not release the recorded integration lock. Compare the worktree before continuing.", ex);
                }
            }
        }

        async Task<string> GitTextAsync(string[] args, IReadOnlyDictionary<string, string> environment, CancellationToken token)
        {
            var (exit, stdout, stderr) = await GitProcess.RunWithDriversAsync(destination, args, drivers, Timeout, token, environment).ConfigureAwait(false);
            return exit == 0 ? stdout.Trim() : throw new InvalidOperationException(GitProcess.ErrorText(exit, stdout, stderr));
        }
    }

    /// <summary>Settles only a proved unchanged checkout or the exact prepared index of a committed update.</summary>
    public static async Task<bool> ReconcileAsync(TaskWorktreeBinding binding, TaskWorktreeReview reviewed, string operationId, CancellationToken ct)
    {
        var root = binding.DestinationPath;
        var index = await IndexPathAsync(root, ct).ConfigureAwait(false);
        var marker = index + ".lock";
        var privateIndex = PrivateIndexPath(index, operationId);
        if (!File.Exists(marker))
        {
            // Before marker acquisition the only possible artifact is the prepared marker. Its bytes prove ownership.
            if (File.Exists(privateIndex)) return false;
            DeleteOwnedMarker(privateIndex + ".owner", operationId);
            return await CheckoutMatchesAsync(root, reviewed.DestinationCommit, null, ct).ConfigureAwait(false)
                || await CheckoutMatchesAsync(root, reviewed.SourceCommit, null, ct).ConfigureAwait(false);
        }
        if (!IsOwnedMarker(marker, operationId) || await GitWorktreeSafety.HasActiveOperationAsync(root, ct).ConfigureAwait(false)) return false;
        var head = await RequiredAsync(root, ["rev-parse", "--verify", "HEAD"], ct).ConfigureAwait(false);
        if (head != reviewed.DestinationCommit && head != reviewed.SourceCommit) return false;
        var start = GitProcess.CreateStartInfo(root, ["update-ref", "--stdin"]);
        start.StandardInputEncoding = new System.Text.UTF8Encoding(false);
        using var refs = ChildProcessLauncher.Start(start) ?? throw new InvalidOperationException("Git could not verify the recovered checkout.");
        var stderr = refs.StandardError.ReadToEndAsync();
        var recovered = false;
        try
        {
            // An update to the same object holds both files-backend locks without changing a ref. Abort on exit.
            await WriteAsync(refs, $"start\nupdate HEAD {head} {head}\nprepare\n", ct).ConfigureAwait(false);
            await ExpectAsync(refs, "start: ok", stderr, ct).ConfigureAwait(false);
            await ExpectAsync(refs, "prepare: ok", stderr, ct).ConfigureAwait(false);
            if (!IsOwnedMarker(marker, operationId)
                || await RequiredAsync(root, ["symbolic-ref", "--quiet", "HEAD"], ct).ConfigureAwait(false) != binding.DestinationRef) return false;
            if (head == reviewed.SourceCommit && File.Exists(privateIndex))
            {
                if (!await CheckoutMatchesAsync(root, head, privateIndex, ct).ConfigureAwait(false)) return false;
                File.Move(privateIndex, index, overwrite: true);
            }
            else if (!await CheckoutMatchesAsync(root, head, null, ct).ConfigureAwait(false)) return false;

            File.Delete(privateIndex);
            DeleteOwnedMarker(privateIndex + ".owner", operationId);
            recovered = true;
            return true;
        }
        finally
        {
            if (!refs.HasExited)
            {
                try { refs.StandardInput.Close(); }
                catch (IOException) { }
                if (!refs.WaitForExit(TimeSpan.FromSeconds(2))) refs.Kill(entireProcessTree: true);
            }
            if (recovered) DeleteOwnedMarker(marker, operationId);
        }
    }

    private static async Task<bool> CheckoutMatchesAsync(string root, string expectedCommit, string? index, CancellationToken ct)
    {
        if (index is not null && (!File.Exists(index) || File.GetAttributes(index).HasFlag(FileAttributes.ReparsePoint))) return false;
        var (failure, drivers) = await GitProcess.QueryDriversAsync(root, Timeout, ct).ConfigureAwait(false);
        if (failure is not null) return false;
        var env = new Dictionary<string, string> { ["GIT_OPTIONAL_LOCKS"] = "0" };
        if (index is not null) env["GIT_INDEX_FILE"] = index;
        var (exit, _, _) = await GitProcess.RunWithDriversAsync(root,
            ["diff-index", "--quiet", "--cached", "--ignore-submodules=all", expectedCommit, "--"], drivers, Timeout, ct, env).ConfigureAwait(false);
        if (exit != 0) return false;
        var (status, output, _) = await GitProcess.RunWithDriversAsync(root,
            ["status", "--porcelain", "--untracked-files=all"], drivers, Timeout, ct, env).ConfigureAwait(false);
        return status == 0 && output.Trim().Length == 0;
    }

    private static string PrivateIndexPath(string index, string operationId)
    {
        if (!Guid.TryParseExact(operationId, "N", out _)) throw new InvalidOperationException("The integration's file ownership record is invalid.");
        return index + ".talavine-" + operationId;
    }

    private static ReadOnlyMemory<byte> MarkerBytes(string operationId)
        => System.Text.Encoding.ASCII.GetBytes("Talavine worktree integration " + operationId + "\n");

    private static bool IsOwnedMarker(string path, string operationId)
    {
        var info = new FileInfo(path);
        var expected = MarkerBytes(operationId);
        return info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.Length == expected.Length
            && File.ReadAllBytes(path).AsSpan().SequenceEqual(expected.Span);
    }

    private static void DeleteOwnedMarker(string path, string operationId)
    {
        if (IsOwnedMarker(path, operationId)) File.Delete(path);
    }

    public static async Task<string> IndexPathAsync(string root, CancellationToken ct)
        => Path.GetFullPath(await RequiredAsync(root, ["rev-parse", "--git-path", "index"], ct).ConfigureAwait(false), root);


    private static async Task CheckSupportedAsync(string root, TaskWorktreeReview reviewed, CancellationToken ct)
    {
        if (await RequiredAsync(root, ["rev-parse", "--show-ref-format"], ct).ConfigureAwait(false) != "files")
            throw new InvalidOperationException("Fast-forward requires Git's files reference format.");
        foreach (var setting in new[] { "core.sparseCheckout", "index.sparse", "core.splitIndex", "extensions.worktreeConfig" })
        {
            var (exit, value, error) = await GitProcess.RunAsync(root, ["config", "--bool", "--get", setting], Timeout, ct).ConfigureAwait(false);
            if (exit is not (0 or 1)) throw new InvalidOperationException(GitProcess.ErrorText(exit, value, error));
            if (value.Trim() == "true") throw new InvalidOperationException($"Fast-forward cannot safely update a checkout using {setting}.");
        }
        var raw = await RequiredAsync(root, ["diff", "--raw", "--no-renames", reviewed.DestinationCommit, reviewed.SourceCommit, "--"], ct).ConfigureAwait(false);
        if (raw.Split('\n').Any(line => line.StartsWith(":160000 ", StringComparison.Ordinal) || line.Length >= 15 && line[8..14] == "160000"))
            throw new InvalidOperationException("Fast-forward cannot safely apply changes to submodules.");
    }

    private static async Task<string> RequiredAsync(string root, string[] args, CancellationToken ct)
    {
        var (exit, stdout, stderr) = await GitProcess.RunAsync(root, args, Timeout, ct).ConfigureAwait(false);
        return exit == 0 ? stdout.Trim() : throw new InvalidOperationException(GitProcess.ErrorText(exit, stdout, stderr));
    }

    private static async Task WriteAsync(IChildProcess child, string text, CancellationToken ct)
    {
        await child.StandardInput.WriteAsync(text.AsMemory(), ct).ConfigureAwait(false);
        await child.StandardInput.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<IChildProcess> HoldHeadAsync(string root, string expectedCommit, CancellationToken ct)
    {
        if (await RequiredAsync(root, ["rev-parse", "--show-ref-format"], ct).ConfigureAwait(false) != "files")
            throw new InvalidOperationException("Copying current changes requires Git's files reference format.");
        var start = GitProcess.CreateStartInfo(root, ["update-ref", "--stdin"]);
        start.StandardInputEncoding = new System.Text.UTF8Encoding(false);
        var refs = ChildProcessLauncher.Start(start) ?? throw new InvalidOperationException("Git could not lock the new checkout's HEAD.");
        try
        {
            var stderr = refs.StandardError.ReadToEndAsync();
            // Prepare a same-object update to hold both the branch and symbolic HEAD. Disposing aborts it.
            await WriteAsync(refs, $"start\nupdate HEAD {expectedCommit} {expectedCommit}\nprepare\n", ct).ConfigureAwait(false);
            await ExpectAsync(refs, "start: ok", stderr, ct).ConfigureAwait(false);
            await ExpectAsync(refs, "prepare: ok", stderr, ct).ConfigureAwait(false);
            return refs;
        }
        catch { AbortHeldHead(refs); throw; }
    }

    internal static void AbortHeldHead(IChildProcess refs)
    {
        using (refs)
        {
            if (refs.HasExited) return;
            try { refs.StandardInput.Close(); }
            catch (IOException) { }
            if (!refs.WaitForExit(TimeSpan.FromSeconds(2))) refs.Kill(entireProcessTree: true);
        }
    }

    private static async Task ExpectAsync(IChildProcess child, string expected, Task<string> stderr, CancellationToken ct)
    {
        var actual = await child.StandardOutput.ReadLineAsync(ct).AsTask().WaitAsync(Timeout, ct).ConfigureAwait(false);
        if (actual != expected)
            throw new InvalidOperationException("Git could not lock the reviewed destination. " + await stderr.WaitAsync(Timeout, ct).ConfigureAwait(false));
    }
}
