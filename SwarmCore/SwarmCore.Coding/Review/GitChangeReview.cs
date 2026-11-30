using System.Runtime.Versioning;
using System.Text;
using SwarmCore.Abstractions.IO;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Abstractions.Scheduling;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.RepositorySearch;

namespace SwarmCore.Coding.Review;

/// <summary>Reviews and applies exact local Git changes in one selected checkout. No commits or refs are written.</summary>
public sealed class GitChangeReviewService(string scratchRoot)
{
    private static readonly string[] IndexDebugFields = ["  ctime: ", "  mtime: ", "  dev: ", "  uid: ", "  size: "];

    public Task<GitReviewRevision> ReadRevisionAsync(CodingWorkspace workspace, string path, string? originalPath, CancellationToken ct)
        => WithinBudgetAsync(async token => (await GitReviewFrame.ReadAsync(workspace, path, originalPath, token).ConfigureAwait(false)).Revision, ct);

    public Task<GitChangeReview> ReadAsync(CodingWorkspace workspace, string path, string? originalPath = null, CancellationToken ct = default)
        => WithinBudgetAsync(async token =>
        {
            using var scratch = PrepareScratch();
            var frame = await GitReviewFrame.ReadAsync(workspace, path, originalPath, token).ConfigureAwait(false);
            var view = await DescribeAsync(frame, scratch.Path, token).ConfigureAwait(false);
            await CheckRevisionAsync(workspace, frame.Revision, token).ConfigureAwait(false);
            return view;
        }, ct);

    public Task<GitReviewOutcome> ApplyAsync(CodingWorkspace workspace, GitReviewCommand command, CancellationToken ct = default)
        => WithinBudgetAsync(async token =>
        {
            var initial = await CheckRevisionAsync(workspace, command.Revision, token).ConfigureAwait(false);
            var source = initial.Revision.Source;
            if (source.Commit is not { } commit) throw new InvalidOperationException("Make an initial commit before changing the index from review.");
            using var scratch = PrepareScratch();
            var review = await DescribeAsync(initial, scratch.Path, token).ConfigureAwait(false);
            var group = command.Side == GitReviewSide.Staged ? review.Staged : review.Unstaged;
            if (!group.Actions.Contains(command.Action)) throw new InvalidOperationException(group.Limitation ?? "That action is unavailable for this change.");
            var replacement = await PrepareReplacementAsync(initial, command, group, scratch.Path, token).ConfigureAwait(false);
            var reservationRoot = Path.Combine(scratchRoot, "index-reservations");
            Directory.CreateDirectory(reservationRoot);
            using var lease = ExclusiveFileLease.TryOpen(Path.Combine(reservationRoot, "review.lease"))
                ?? throw new InvalidOperationException("Another review is updating a checkout. Try again after it finishes.");

            var reservationKey = RepositoryGitInventory.Hash(string.Join('\0', source.CheckoutRoot, source.GitDirectory, source.CommonGitDirectory));
            var journal = Path.Combine(reservationRoot, reservationKey + ".review.json");
            if (File.Exists(journal)) await RecoverIndexAsync(journal, source, token).ConfigureAwait(false);
            if (Directory.EnumerateFiles(reservationRoot, "*.review.json").Take(32).Count() >= 32)
                throw new InvalidOperationException("Too many interrupted review operations are waiting for recovery.");
            var owner = TaskWorktreeSnapshotOwner.CurrentProcess();
            AtomicJsonFile.Write(journal, new Reservation(source, owner));
            try
            {
                using var fence = await TaskSnapshotCheckoutFence.AcquireAsync(source.CheckoutRoot, commit, owner, token).ConfigureAwait(false);
                var frame = await CheckRevisionAsync(workspace, command.Revision, token).ConfigureAwait(false);
                if (await GitWorktreeSafety.HasActiveOperationAsync(source.CheckoutRoot, token).ConfigureAwait(false))
                    throw new InvalidOperationException("Finish the Git operation in this checkout before changing reviewed files.");
                if (command.Action == GitReviewAction.Undo)
                {
                    if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("Working-file undo requires an exclusive Windows file handle.");
                    return await UndoFileAsync(frame, replacement!, token).ConfigureAwait(false);
                }

                await UpdatePrivateIndexAsync(frame, command.Action, replacement, command.HunkId is not null, fence.PrivateIndex, token).ConfigureAwait(false);
                await CheckRevisionAsync(workspace, command.Revision, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                fence.PublishIndex();
                return new GitReviewOutcome(command.Action == GitReviewAction.Stage ? "Staged the reviewed change." : "Unstaged the reviewed change.");
            }
            finally
            {
                await RemoveSettledReservationAsync(workspace, journal, source, owner).ConfigureAwait(false);
            }
        }, ct);

    private ScratchLease PrepareScratch()
    {
        var root = Path.Combine(scratchRoot, "previews");
        ManagedScratch.Sweep(root);
        return ManagedScratch.Create(root, "change-review");
    }

    private static async Task<GitReviewFrame> CheckRevisionAsync(CodingWorkspace workspace, GitReviewRevision expected, CancellationToken ct)
    {
        var current = await GitReviewFrame.ReadAsync(workspace, expected.Path, expected.OriginalPath, ct).ConfigureAwait(false);
        if (current.Revision != expected) throw new InvalidOperationException("The reviewed checkout or file changed. Refresh changes before applying anything.");
        return current;
    }

    private static async Task<GitChangeReview> DescribeAsync(GitReviewFrame frame, string scratch, CancellationToken ct)
    {
        var staged = frame.Revision.HeadEntry is not null || frame.Revision.IndexEntry is not null;
        var stageChanged = staged && (frame.HeadMode != frame.IndexMode || !SameBytes(frame.Head, frame.Index));
        var workChanged = frame.Revision.WorktreeMode != frame.IndexMode || !SameBytes(frame.WorkingForDiff, frame.Index);
        var canEdit = frame.Revision.Source.Commit is not null && frame.Limitation is null;
        var stagedView = await GitReviewPatch.DescribeAsync(scratch, GitReviewSide.Staged, frame.Head, frame.Index, frame.Limitation,
            canEdit && stageChanged ? [GitReviewAction.Unstage] : [], ct).ConfigureAwait(false);
        var unstagedActions = new List<GitReviewAction>();
        if (canEdit && workChanged)
        {
            unstagedActions.Add(GitReviewAction.Stage);
            if (OperatingSystem.IsWindows() && frame.Worktree is not null && frame.Index is not null && frame.Revision.WorktreeMode == frame.IndexMode)
                unstagedActions.Add(GitReviewAction.Undo);
        }
        var unstagedView = await GitReviewPatch.DescribeAsync(scratch, GitReviewSide.Unstaged, frame.Index, frame.WorkingForDiff,
            frame.Limitation, unstagedActions, ct).ConfigureAwait(false);
        return new(frame.Revision,
            stagedView with { CanApplyHunks = frame.Head is not null && frame.Index is not null && frame.HeadMode == frame.IndexMode },
            unstagedView with { CanApplyHunks = frame.Index is not null && frame.Worktree is not null && frame.IndexMode == frame.Revision.WorktreeMode },
            frame.Limitation);
    }

    private static async Task<byte[]?> PrepareReplacementAsync(GitReviewFrame frame, GitReviewCommand command, GitReviewDiff group,
        string scratch, CancellationToken ct)
    {
        if (command.HunkId is null)
            return command.Action switch { GitReviewAction.Stage => frame.WorkingForDiff, GitReviewAction.Unstage => frame.Head, _ => WorktreeBytes(frame, frame.Index!) };
        var hunk = group.Hunks.FirstOrDefault(item => item.Id == command.HunkId)
            ?? throw new InvalidOperationException("That hunk is no longer in the reviewed diff.");
        var current = command.Action == GitReviewAction.Undo ? frame.WorkingForDiff : frame.Index;
        var allowsHunks = command.Side == GitReviewSide.Staged
            ? frame.Head is not null && frame.Index is not null && frame.HeadMode == frame.IndexMode
            : frame.Worktree is not null && frame.Index is not null && frame.Revision.WorktreeMode == frame.IndexMode;
        if (!allowsHunks || current is null) throw new InvalidOperationException("Apply this addition, deletion or mode change as a whole file.");
        var replacement = await GitReviewPatch.ApplyAsync(scratch, current, hunk, command.Action != GitReviewAction.Stage, ct).ConfigureAwait(false);
        if (replacement.AsSpan().SequenceEqual(current)) throw new InvalidOperationException("Git did not apply the reviewed hunk.");
        if (replacement.Length > GitReviewFrame.MaxFileBytes) throw new InvalidOperationException("The result exceeds the review size limit.");
        return command.Action == GitReviewAction.Undo ? WorktreeBytes(frame, replacement) : replacement;
    }

    private static byte[] WorktreeBytes(GitReviewFrame frame, byte[] normalized)
        => frame.UsesCrLf ? GitReviewProcess.Utf8.GetBytes(GitReviewProcess.Utf8.GetString(normalized).Replace("\n", "\r\n", StringComparison.Ordinal)) : normalized;

    private static async Task UpdatePrivateIndexAsync(GitReviewFrame frame, GitReviewAction action, byte[]? bytes, bool hunk,
        string index, CancellationToken ct)
    {
        var source = frame.Revision.Source;
        var relative = Path.GetRelativePath(source.CheckoutRoot, frame.FullPath).Replace('\\', '/');
        var mode = hunk ? frame.IndexMode : action == GitReviewAction.Stage ? frame.Revision.WorktreeMode : frame.HeadMode;
        var target = bytes is null
            ? new string('0', source.Commit!.Length)
            : GitReviewProcess.Utf8.GetString((await GitReviewProcess.RunAsync(source.CheckoutRoot,
                ["hash-object", "-w", "--no-filters", "--stdin"], GitReviewProcess.MetadataLimit, ct, index, bytes).ConfigureAwait(false)).Bytes).Trim();
        if (target.Length != source.Commit!.Length || !target.All(char.IsAsciiHexDigit))
            throw new InvalidOperationException("Git did not prepare the reviewed file content.");
        var original = await ReadIndexAsync(source.CheckoutRoot, index, relative, ct).ConfigureAwait(false);
        var update = GitReviewProcess.Utf8.GetBytes($"{mode ?? "0"} {target}\t{relative}\0");
        await GitReviewProcess.RunAsync(source.CheckoutRoot, ["update-index", "-z", "--index-info"], GitReviewProcess.MetadataLimit,
            ct, index, update).ConfigureAwait(false);
        var actual = await ReadIndexAsync(source.CheckoutRoot, index, relative, ct).ConfigureAwait(false);
        var expected = bytes is null ? "" : $"H {mode} {target} 0\t{relative}\0";
        if (actual.Unrelated != original.Unrelated)
            throw new InvalidOperationException("Applying this change would alter another index entry. Resolve the file or folder conflict in Git.");
        if (actual.Selected != expected) throw new InvalidOperationException("Git did not stage the exact prepared content.");
    }

    private static async Task<(string Selected, string Unrelated)> ReadIndexAsync(string root, string index, string relative, CancellationToken ct)
    {
        // Include every staged record and its debug flags, including intent-to-add. Git may evict an
        // ancestor or a child of the selected path when applying --index-info to a private index.
        var listing = await GitReviewProcess.RunAsync(root, ["ls-files", "--stage", "-v", "--debug", "-z"], 8 * 1024 * 1024, ct, index)
            .ConfigureAwait(false);
        var entries = GitReviewProcess.Utf8.GetString(listing.Bytes);
        var selected = new StringBuilder();
        var unrelated = new StringBuilder();
        var start = 0;
        while (start < entries.Length)
        {
            var nul = entries.IndexOf('\0', start);
            var tab = entries.IndexOf('\t', start);
            if (nul < 0 || tab < start || tab >= nul) throw IndexFormatChanged();
            var end = nul + 1;
            foreach (var field in IndexDebugFields)
            {
                if (!entries.AsSpan(end).StartsWith(field, StringComparison.Ordinal)) throw IndexFormatChanged();
                var newline = entries.IndexOf('\n', end);
                if (newline < 0 || (field == "  size: " && !entries.AsSpan(end, newline - end).Contains("\tflags: ", StringComparison.Ordinal)))
                    throw IndexFormatChanged();
                end = newline + 1;
            }
            if (entries.AsSpan(tab + 1, nul - tab - 1).SequenceEqual(relative))
                selected.Append(entries, start, nul + 1 - start);
            else
                unrelated.Append(entries, start, end - start);
            start = end;
        }
        return (selected.ToString(), unrelated.ToString());

        static InvalidOperationException IndexFormatChanged() => new("Git returned an unsupported index format. Apply this change in Git.");
    }

    [SupportedOSPlatform("windows")]
    private async Task<GitReviewOutcome> UndoFileAsync(GitReviewFrame frame, byte[] replacement, CancellationToken ct)
    {
        var reviewed = frame.Worktree!;
        // Existing writable/delete handles make this open fail. Keep this same handle through the write;
        // there is no last-path-check followed by a Replace/rename to race with a normal editor save.
        await using var file = new FileStream(frame.FullPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1, useAsync: true);
        if (!RepositoryFileEvidence.OpenedAt(file.SafeFileHandle, frame.FullPath) || file.Length != reviewed.Length)
            throw new InvalidOperationException("The file changed before its undo. Refresh changes.");
        RequireSingleLink(file);
        var actual = new byte[reviewed.Length];
        await file.ReadExactlyAsync(actual, ct).ConfigureAwait(false);
        if (!actual.AsSpan().SequenceEqual(reviewed)) throw new InvalidOperationException("The file changed before its undo. Refresh changes.");

        var recoveryRoot = Path.Combine(scratchRoot, "undo-recovery");
        ManagedScratch.Sweep(recoveryRoot);
        if (Directory.Exists(recoveryRoot) && Directory.EnumerateDirectories(recoveryRoot, "change-undo-*").Take(64).Count() >= 64)
            throw new InvalidOperationException("The review recovery folder is full. Copy any recovery files you need before trying again.");
        using var recovery = ManagedScratch.Create(recoveryRoot, "change-undo");
        var backup = Path.Combine(recovery.Path, "original");
        await using (var output = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, useAsync: true))
        {
            await output.WriteAsync(reviewed, ct).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
        }
        await File.WriteAllTextAsync(Path.Combine(recovery.Path, "path.txt"), frame.FullPath, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        RequireSingleLink(file);
        recovery.Retain();
        var start = 0;
        var end = replacement.Length;
        while (start < Math.Min(reviewed.Length, replacement.Length) && reviewed[start] == replacement[start]) start++;
        if (reviewed.Length == replacement.Length)
            while (end > start && reviewed[end - 1] == replacement[end - 1]) end--;
        try
        {
            file.Position = start;
            await file.WriteAsync(replacement.AsMemory(start, end - start), CancellationToken.None).ConfigureAwait(false);
            if (file.Length != replacement.Length) file.SetLength(replacement.Length);
            file.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Undo may be incomplete. The original file was kept at {backup}.", ex);
        }
        return new("Undid the reviewed working-file change.");

        static void RequireSingleLink(FileStream file)
        {
            if (!WindowsFileIdentity.HasOneLink(file.SafeFileHandle))
                throw new InvalidOperationException("Undo requires a file with one filesystem link. This file may share bytes with another path.");
        }
    }

    private static async Task RecoverIndexAsync(string journal, RepositoryIndexSource current, CancellationToken ct)
    {
        var saved = AtomicJsonFile.Read<Reservation>(journal);
        if (saved is not { Source: { Commit: { } commit } before, Owner: { } owner } || !SameIndex(before, current)
            || !await TaskSnapshotCheckoutFence.TryRecoverAsync(current.CheckoutRoot, commit, owner, ct,
                reclaim: current.Commit == commit && current.Branch == before.Branch).ConfigureAwait(false))
            throw new InvalidOperationException("An interrupted review still holds this Git index. Review the checkout and its lock before retrying.");
        File.Delete(journal);
    }

    private static async Task RemoveSettledReservationAsync(CodingWorkspace workspace, string journal, RepositoryIndexSource source, TaskWorktreeSnapshotOwner owner)
    {
        // Recheck the physical index after both rollback and success. A foreign or unreachable reservation
        // keeps its journal; optional cleanup cannot overwrite the outcome of a completed action.
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var current = await RepositoryGitInventory.ReadSourceAsync(workspace, cleanup.Token).ConfigureAwait(false);
            if (SameIndex(source, current) && await TaskSnapshotCheckoutFence.TryRecoverAsync(current.CheckoutRoot, source.Commit!, owner,
                cleanup.Token, reclaim: false).ConfigureAwait(false)) File.Delete(journal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException) { }
    }

    private static bool SameIndex(RepositoryIndexSource left, RepositoryIndexSource right)
        => left.CheckoutRoot == right.CheckoutRoot && left.GitDirectory == right.GitDirectory && left.CommonGitDirectory == right.CommonGitDirectory;

    private static bool SameBytes(byte[]? left, byte[]? right)
        => left is null || right is null ? left is null && right is null : left.AsSpan().SequenceEqual(right);

    private static async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await action(budget.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("Checking this change took too long. Refresh and try a smaller change."); }
    }

    private sealed record Reservation(RepositoryIndexSource Source, TaskWorktreeSnapshotOwner Owner);
}
