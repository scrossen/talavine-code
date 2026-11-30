using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Review;
using SwarmCore.Coding.Tools;
using SwarmCore.Testing;

namespace SwarmCode.Hosting.Tests;

public sealed class GitChangeReviewTests : TempDirTest
{
    private const string FileName = "review.txt";

    [GitFact]
    public async Task Staging_and_unstaging_one_hunk_preserves_other_working_and_index_edits()
    {
        var (workspace, review) = CreateRepository();
        var root = workspace.FullRoot;
        Write(root, (8, "previously staged"));
        Git(root, "add", FileName);
        Write(root, (8, "previously staged"), (35, "chosen working hunk"), (60, "unrelated working hunk"));
        var working = File.ReadAllBytes(Path.Combine(root, FileName));
        var original = await review.ReadAsync(workspace, FileName);
        Assert.Single(original.Staged.Hunks);
        Assert.Equal(2, original.Unstaged.Hunks.Count);

        // A different index entry may change after the review. The selected revision still applies to this file.
        File.WriteAllText(Path.Combine(root, "other.txt"), "competing staged edit");
        Git(root, "add", "other.txt");
        Git(root, "update-index", "--assume-unchanged", "other.txt");
        File.WriteAllText(Path.Combine(root, "intent.txt"), "unrelated intent-to-add");
        Git(root, "add", "-N", "intent.txt");
        var otherEntries = Git(root, "ls-files", "--stage", "--debug", "-v", "-z", "--", "other.txt", "intent.txt");
        var hunk = original.Unstaged.Hunks.Single(item => item.Text.Contains("chosen working hunk", StringComparison.Ordinal));
        await review.ApplyAsync(workspace, new(original.Revision, GitReviewSide.Unstaged, GitReviewAction.Stage, hunk.Id));
        await AssertIndexBytesAsync(root, FileName, FileText((8, "previously staged"), (35, "chosen working hunk")));
        Assert.Equal("competing staged edit", Git(root, "show", ":other.txt"));
        Assert.Equal(working, File.ReadAllBytes(Path.Combine(root, FileName)));
        Assert.Equal(otherEntries, Git(root, "ls-files", "--stage", "--debug", "-v", "-z", "--", "other.txt", "intent.txt"));

        var staged = await review.ReadAsync(workspace, FileName);
        var chosen = staged.Staged.Hunks.Single(item => item.Text.Contains("chosen working hunk", StringComparison.Ordinal));
        await review.ApplyAsync(workspace, new(staged.Revision, GitReviewSide.Staged, GitReviewAction.Unstage, chosen.Id));
        await AssertIndexBytesAsync(root, FileName, FileText((8, "previously staged")));
        Assert.Equal("competing staged edit", Git(root, "show", ":other.txt"));
        Assert.Equal(working, File.ReadAllBytes(Path.Combine(root, FileName)));
        Assert.Equal(otherEntries, Git(root, "ls-files", "--stage", "--debug", "-v", "-z", "--", "other.txt", "intent.txt"));
    }

    [GitFact]
    public async Task A_new_file_with_a_literal_path_can_be_staged_and_unstaged_without_removing_it()
    {
        var (workspace, review) = CreateRepository();
        var root = workspace.FullRoot;
        const string newPath = "new [literal].txt";
        File.WriteAllText(Path.Combine(root, newPath), "new file\n");
        File.WriteAllText(Path.Combine(root, "new l.txt"), "a different file\n");
        var untracked = await review.ReadAsync(workspace, newPath);
        Assert.Contains("new file", untracked.Unstaged.Text);
        Assert.False(untracked.Unstaged.CanApplyHunks);
        await review.ApplyAsync(workspace, new(untracked.Revision, GitReviewSide.Unstaged, GitReviewAction.Stage));
        Assert.Equal("new file\n", Git(root, "show", ":" + newPath));
        Assert.DoesNotContain("new l.txt", Git(root, "diff", "--cached", "--name-only"));

        var added = await review.ReadAsync(workspace, newPath);
        await review.ApplyAsync(workspace, new(added.Revision, GitReviewSide.Staged, GitReviewAction.Unstage));
        Assert.Equal("new file\n", File.ReadAllText(Path.Combine(root, newPath)));
        Assert.Empty(Git(root, "diff", "--cached", "--name-only"));
    }

    [GitFact]
    public async Task Stale_bytes_same_commit_branch_changes_and_cancellation_hold_without_touching_the_index()
    {
        var (workspace, review) = CreateRepository();
        var root = workspace.FullRoot;
        var path = Path.Combine(root, FileName);
        Write(root, (35, "first edit"));
        var stale = await review.ReadAsync(workspace, FileName);
        var time = File.GetLastWriteTimeUtc(path);
        Write(root, (35, "later edit"));
        File.SetLastWriteTimeUtc(path, time);
        var baseline = File.ReadAllBytes(IndexPath(root));
        await Assert.ThrowsAsync<InvalidOperationException>(() => review.ApplyAsync(workspace,
            new(stale.Revision, GitReviewSide.Unstaged, GitReviewAction.Stage)));
        Assert.Equal(baseline, File.ReadAllBytes(IndexPath(root)));

        var current = await review.ReadAsync(workspace, FileName);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => review.ApplyAsync(workspace,
            new(current.Revision, GitReviewSide.Unstaged, GitReviewAction.Stage), cancelled.Token));
        Assert.Equal(baseline, File.ReadAllBytes(IndexPath(root)));
        Git(root, "switch", "-c", "same-commit-different-branch");
        var switchedIndex = File.ReadAllBytes(IndexPath(root));
        await Assert.ThrowsAsync<InvalidOperationException>(() => review.ApplyAsync(workspace,
            new(current.Revision, GitReviewSide.Unstaged, GitReviewAction.Stage)));
        Assert.Equal(switchedIndex, File.ReadAllBytes(IndexPath(root)));
        Assert.Equal(FileText((35, "later edit")), File.ReadAllText(path));
    }

    [GitFact]
    public async Task Undo_keeps_staging_and_other_hunks_and_refuses_an_existing_writer()
    {
        var (workspace, review) = CreateRepository();
        var root = workspace.FullRoot;
        var path = Path.Combine(root, FileName);
        Write(root, (8, "already staged"));
        Git(root, "add", FileName);
        Write(root, (8, "already staged"), (35, "discard this hunk"), (60, "keep this hunk"));
        var view = await review.ReadAsync(workspace, FileName);
        if (!OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain(GitReviewAction.Undo, view.Unstaged.Actions);
            return;
        }
        var hunk = view.Unstaged.Hunks.Single(item => item.Text.Contains("discard this hunk", StringComparison.Ordinal));
        var command = new GitReviewCommand(view.Revision, GitReviewSide.Unstaged, GitReviewAction.Undo, hunk.Id);
        var index = File.ReadAllBytes(IndexPath(root));
        using (var editor = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            await Assert.ThrowsAnyAsync<IOException>(() => review.ApplyAsync(workspace, command));
        Assert.Equal(FileText((8, "already staged"), (35, "discard this hunk"), (60, "keep this hunk")), File.ReadAllText(path));
        Assert.Equal(index, File.ReadAllBytes(IndexPath(root)));

        Assert.Empty(Directory.EnumerateFiles(ReservationRoot, "*.review.json"));
        Git(root, "switch", "-c", "undo-after-failed-action");
        index = File.ReadAllBytes(IndexPath(root));
        var fresh = await review.ReadAsync(workspace, FileName);
        await review.ApplyAsync(workspace, command with { Revision = fresh.Revision });
        Assert.Equal(Encoding.UTF8.GetBytes(FileText((8, "already staged"), (60, "keep this hunk"))), File.ReadAllBytes(path));
        Assert.Equal(index, File.ReadAllBytes(IndexPath(root)));
        await AssertIndexBytesAsync(root, FileName, FileText((8, "already staged")));
    }

    [GitFact]
    public async Task Undo_refuses_a_hard_link_outside_the_checkout_without_changing_either_path()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (workspace, review) = CreateRepository();
        var root = workspace.FullRoot;
        var path = Path.Combine(root, FileName);
        Write(root, (35, "linked working edit"));
        var view = await review.ReadAsync(workspace, FileName);
        var alias = Path.Combine(Tmp, "outside-alias.txt");
        Assert.True(CreateHardLinkW(alias, path, IntPtr.Zero), $"Could not create the test hard link ({Marshal.GetLastWin32Error()}).");
        var original = File.ReadAllBytes(path);
        var index = File.ReadAllBytes(IndexPath(root));
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => review.ApplyAsync(workspace,
            new(view.Revision, GitReviewSide.Unstaged, GitReviewAction.Undo)));
        Assert.Contains("filesystem link", refusal.Message);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(original, File.ReadAllBytes(alias));
        Assert.Equal(index, File.ReadAllBytes(IndexPath(root)));
    }

    [GitFact]
    public async Task Stage_cannot_replace_independently_staged_files_during_file_and_directory_changes()
    {
        var (workspace, review) = CreateRepository();
        var root = workspace.FullRoot;
        var tree = Path.Combine(root, "tree");
        File.WriteAllText(tree, "staged parent\n");
        Git(root, "add", "tree");
        File.Delete(tree);
        Directory.CreateDirectory(tree);
        var child = Path.Combine(tree, "item.txt");
        File.WriteAllText(child, "working child\n");
        var childReview = await review.ReadAsync(workspace, "tree/item.txt");
        Assert.Contains(GitReviewAction.Stage, childReview.Unstaged.Actions);
        var original = File.ReadAllBytes(IndexPath(root));
        var collision = await Assert.ThrowsAsync<InvalidOperationException>(() => review.ApplyAsync(workspace,
            new(childReview.Revision, GitReviewSide.Unstaged, GitReviewAction.Stage)));
        Assert.Contains("another index entry", collision.Message);
        Assert.Equal(original, File.ReadAllBytes(IndexPath(root)));
        await AssertIndexBytesAsync(root, "tree", "staged parent\n");
        Assert.Equal(Encoding.UTF8.GetBytes("working child\n"), File.ReadAllBytes(child));

        Git(root, "add", "--all", "tree");
        File.Delete(child);
        Directory.Delete(tree);
        File.WriteAllText(tree, "working parent\n");
        var parentReview = await review.ReadAsync(workspace, "tree");
        Assert.Contains(GitReviewAction.Stage, parentReview.Unstaged.Actions);
        Assert.Null(parentReview.Revision.IndexEntry);
        Assert.DoesNotContain("working child", parentReview.Unstaged.Text);
        original = File.ReadAllBytes(IndexPath(root));
        collision = await Assert.ThrowsAsync<InvalidOperationException>(() => review.ApplyAsync(workspace,
            new(parentReview.Revision, GitReviewSide.Unstaged, GitReviewAction.Stage)));
        Assert.Contains("another index entry", collision.Message);
        Assert.Equal(original, File.ReadAllBytes(IndexPath(root)));
        await AssertIndexBytesAsync(root, "tree/item.txt", "working child\n");
        Assert.Equal(Encoding.UTF8.GetBytes("working parent\n"), File.ReadAllBytes(tree));
    }

    [GitFact]
    public async Task A_settled_reservation_survives_a_branch_switch_only_until_its_lock_is_proven_absent()
    {
        var (workspace, review) = CreateRepository();
        var root = workspace.FullRoot;
        Write(root, (35, "pending change"));
        var source = (await review.ReadAsync(workspace, FileName)).Revision.Source;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\0', source.CheckoutRoot, source.GitDirectory, source.CommonGitDirectory))));
        var journal = Path.Combine(ReservationRoot, key + ".review.json");
        AtomicJsonFile.Write(journal, new { Source = source, Owner = TaskWorktreeSnapshotOwner.CurrentProcess() });
        Git(root, "switch", "-c", "same-checkout-after-cleanup");
        var fresh = await review.ReadAsync(workspace, FileName);
        var command = new GitReviewCommand(fresh.Revision, GitReviewSide.Unstaged, GitReviewAction.Stage);
        var index = File.ReadAllBytes(IndexPath(root));
        var foreignLock = IndexPath(root) + ".lock";
        File.WriteAllText(foreignLock, "foreign Git lock");
        try
        {
            var held = await Assert.ThrowsAsync<InvalidOperationException>(() => review.ApplyAsync(workspace, command));
            Assert.Contains("interrupted review", held.Message);
            Assert.True(File.Exists(journal));
            Assert.Equal("foreign Git lock", File.ReadAllText(foreignLock));
            Assert.Equal(index, File.ReadAllBytes(IndexPath(root)));
        }
        finally { File.Delete(foreignLock); }

        await review.ApplyAsync(workspace, command);
        Assert.False(File.Exists(journal));
        await AssertIndexBytesAsync(root, FileName, FileText((35, "pending change")));
    }

    [GitFact]
    public async Task Changes_and_review_honor_repository_and_configured_excludes_including_after_preview()
    {
        var (workspace, review) = CreateRepository();
        var root = workspace.FullRoot;
        const string repoIgnored = "repo-ignored.txt";
        const string globalIgnored = "global-ignored.txt";
        File.WriteAllText(Path.Combine(root, repoIgnored), "private repo data\n");
        File.WriteAllText(Path.Combine(root, globalIgnored), "private global data\n");
        var repoView = await review.ReadAsync(workspace, repoIgnored);
        var globalView = await review.ReadAsync(workspace, globalIgnored);
        Assert.Contains(GitReviewAction.Stage, repoView.Unstaged.Actions);
        Assert.Contains(GitReviewAction.Stage, globalView.Unstaged.Actions);
        File.WriteAllText(Path.Combine(root, ".gitignore"), repoIgnored + "\n");
        var globalIgnoreFile = Path.Combine(Tmp, "global-gitignore");
        File.WriteAllText(globalIgnoreFile, globalIgnored + "\n");
        Git(root, "config", "core.excludesFile", globalIgnoreFile);
        var index = File.ReadAllBytes(IndexPath(root));

        await using var host = await WorkspaceHost.CreateAsync(new SwarmCodeHostOptions { RepositoryRoot = root, DataPaths = Paths });
        var changes = await host.Services.GetRequiredService<WorkingTreeChangesReader>().GetStatusAsync(root);
        Assert.Null(changes.Error);
        Assert.Contains(changes.Entries, entry => entry.Path == ".gitignore");
        Assert.DoesNotContain(changes.Entries, entry => entry.Path == repoIgnored || entry.Path == globalIgnored);
        foreach (var view in new[] { repoView, globalView })
        {
            var fresh = await review.ReadAsync(workspace, view.Revision.Path);
            Assert.Empty(fresh.Unstaged.Actions);
            Assert.Contains("unignored", fresh.Limitation);
            Assert.DoesNotContain("private", fresh.Unstaged.Text);
            await Assert.ThrowsAsync<InvalidOperationException>(() => review.ApplyAsync(workspace,
                new(view.Revision, GitReviewSide.Unstaged, GitReviewAction.Stage)));
        }
        Assert.Equal(index, File.ReadAllBytes(IndexPath(root)));
    }

    [GitFact]
    public async Task The_review_of_crlf_working_bytes_stages_only_the_selected_normalized_hunk()
    {
        var (workspace, review) = CreateRepository();
        var root = workspace.FullRoot;
        Git(root, "config", "core.autocrlf", "true");
        var crlf = FileText((35, "chosen work"), (60, "other work")).Replace("\n", "\r\n", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(root, FileName), crlf);
        var view = await review.ReadAsync(workspace, FileName);
        Assert.Equal(2, view.Unstaged.Hunks.Count);
        var chosen = view.Unstaged.Hunks.Single(item => item.Text.Contains("chosen work", StringComparison.Ordinal));
        await review.ApplyAsync(workspace, new(view.Revision, GitReviewSide.Unstaged, GitReviewAction.Stage, chosen.Id));
        await AssertIndexBytesAsync(root, FileName, FileText((35, "chosen work")));
        Assert.Equal(Encoding.UTF8.GetBytes(crlf), File.ReadAllBytes(Path.Combine(root, FileName)));
    }

    [GitFact]
    public async Task Binary_large_flagged_and_renamed_files_are_visible_without_unsafe_actions()
    {
        var (workspace, review) = CreateRepository();
        var root = workspace.FullRoot;
        File.WriteAllBytes(Path.Combine(root, "binary.txt"), [1, 0, 2]);
        var binary = await review.ReadAsync(workspace, "binary.txt");
        Assert.Contains("binary", binary.Limitation);
        Assert.Empty(binary.Unstaged.Actions);
        File.WriteAllLines(Path.Combine(root, "huge.txt"), Enumerable.Repeat("many lines", 550));
        var large = await review.ReadAsync(workspace, "huge.txt");
        Assert.True(large.Unstaged.Truncated);
        Assert.Empty(large.Unstaged.Actions);

        File.WriteAllText(Path.Combine(root, "intent.txt"), "not yet staged");
        Git(root, "add", "-N", "intent.txt");
        var intent = await review.ReadAsync(workspace, "intent.txt");
        Assert.Contains("intent-to-add", intent.Limitation);
        Assert.Empty(intent.Unstaged.Actions);
        Git(root, "update-index", "--assume-unchanged", FileName);
        var flagged = await review.ReadAsync(workspace, FileName);
        Assert.Contains("assume-unchanged", flagged.Limitation);
        Git(root, "update-index", "--no-assume-unchanged", FileName);

        Git(root, "mv", FileName, "renamed.txt");
        var rename = Git(root, "status", "--porcelain=v1", "-z");
        Assert.Contains("R  renamed.txt\0" + FileName, rename);
        var renamed = await review.ReadAsync(workspace, "renamed.txt", FileName);
        Assert.Equal(FileName, renamed.Revision.OriginalPath);
        Assert.Empty(renamed.Staged.Actions);
    }

    [GitFact]
    public async Task Review_mutations_use_the_selected_worktree_and_hold_when_it_is_missing()
    {
        var (main, review) = CreateRepository();
        var catalog = new WorkspaceSessionCatalog(Paths);
        var worktrees = new TaskWorkspaceService(catalog, Paths);
        var choices = await worktrees.ReadChoicesAsync(main.FullRoot);
        var branch = Assert.Single(choices.Branches);
        var first = (await worktrees.CreateAsync(choices, branch, null, null, null, false)).TaskWorktree!;
        var second = (await worktrees.CreateAsync(choices, branch, null, null, null, false)).TaskWorktree!;
        var workspace = new CodingWorkspace { RepositoryRoot = second.Worktree.WorkingRoot, TaskWorktree = second };
        Write(first.Worktree.WorkingRoot, (25, "first worktree"));
        Write(second.Worktree.WorkingRoot, (25, "selected worktree"));
        var view = await review.ReadAsync(workspace, FileName);
        Assert.Contains("selected worktree", view.Unstaged.Text);
        await review.ApplyAsync(workspace, new(view.Revision, GitReviewSide.Unstaged, GitReviewAction.Stage));
        Assert.Equal(FileText((25, "selected worktree")), Git(second.Worktree.Path, "show", ":" + FileName));
        Assert.Equal(FileText(), Git(first.Worktree.Path, "show", ":" + FileName));
        Assert.Equal(FileText(), Git(main.FullRoot, "show", ":" + FileName));
        var staged = await review.ReadAsync(workspace, FileName);
        Directory.Move(second.Worktree.Path, Path.Combine(Tmp, "moved-checkout"));
        await Assert.ThrowsAsync<TaskWorktreeUnavailableException>(() => review.ApplyAsync(workspace,
            new(staged.Revision, GitReviewSide.Staged, GitReviewAction.Unstage)));
        Assert.Equal(FileText(), Git(main.FullRoot, "show", ":" + FileName));
    }

    private (CodingWorkspace Workspace, GitChangeReviewService Review) CreateRepository()
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "main")).FullName;
        TestGit.InitRepository(root);
        Write(root);
        File.WriteAllText(Path.Combine(root, "other.txt"), "another file");
        Git(root, "add", "--all");
        Git(root, "commit", "-m", "Reviewed base");
        return (new() { RepositoryRoot = root }, new(Path.Combine(Paths.RootDirectory, "review")));
    }

    private static void Write(string root, params (int Line, string Text)[] edits) => File.WriteAllText(Path.Combine(root, FileName), FileText(edits));
    private static string FileText(params (int Line, string Text)[] edits)
    {
        var lines = Enumerable.Range(1, 72).Select(number => $"line {number}").ToArray();
        foreach (var (line, text) in edits) lines[line - 1] = text;
        return string.Join('\n', lines) + "\n";
    }

    private static string IndexPath(string root) => Path.GetFullPath(Git(root, "rev-parse", "--git-path", "index").Trim(), root);
    private string ReservationRoot => Path.Combine(Paths.RootDirectory, "review", "index-reservations");
    private static string Git(string root, params string[] args) => TestGit.RunChecked(root, args);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string file, string existing, IntPtr security);

    private static async Task AssertIndexBytesAsync(string root, string path, string expected)
    {
        var bytes = Encoding.UTF8.GetBytes(expected);
        var blob = Git(root, "rev-parse", ":" + path).Trim();
        byte[] objectBytes = [.. Encoding.ASCII.GetBytes($"blob {bytes.Length}\0"), .. bytes];
        var hash = blob.Length == 40 ? SHA1.HashData(objectBytes) : SHA256.HashData(objectBytes);
        Assert.Equal(Convert.ToHexString(hash).ToLowerInvariant(), blob);

        using var reader = Process.Start(TestGit.StartInfo(root, ["cat-file", "blob", blob]))!;
        using var contents = new MemoryStream();
        var error = reader.StandardError.ReadToEndAsync();
        await reader.StandardOutput.BaseStream.CopyToAsync(contents);
        await reader.WaitForExitAsync();
        Assert.True(reader.ExitCode == 0, await error);
        Assert.Equal(bytes, contents.ToArray());
    }
}
