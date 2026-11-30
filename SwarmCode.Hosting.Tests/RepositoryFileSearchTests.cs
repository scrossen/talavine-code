using System.Security.Cryptography;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.RepositorySearch;
using SwarmCore.Testing;

namespace SwarmCode.Hosting.Tests;

public sealed class RepositoryFileSearchTests : TempDirTest
{
    [GitFact]
    public async Task Two_worktrees_keep_equal_names_distinct_and_open_only_the_selected_root()
    {
        var main = CreateRepository();
        var catalog = new WorkspaceSessionCatalog(Paths);
        var worktrees = new TaskWorkspaceService(catalog, Paths);
        var choices = await worktrees.ReadChoicesAsync(main);
        var branch = Assert.Single(choices.Branches);
        var first = await worktrees.CreateAsync(choices, branch, null, null, null, false);
        var second = await worktrees.CreateAsync(choices, branch, null, null, null, false);
        var search = new RepositoryFileSearch(Paths, catalog);
        var a = await search.SelectAsync(main, first.Id);
        var b = await search.SelectAsync(main, second.Id);
        Write(a.Workspace.FullRoot, "same.txt", "first workspace");
        Write(b.Workspace.FullRoot, "same.txt", "second workspace");
        await search.RefreshAsync(a);
        await search.RefreshAsync(b);

        var firstResult = await search.SearchAsync(a, "same.txt", RepositoryFileMatch.Exact);
        var secondResult = await search.SearchAsync(b, "smtxt", RepositoryFileMatch.Fuzzy);
        var firstFile = Assert.Single(firstResult.Matches);
        var secondFile = Assert.Single(secondResult.Matches);
        Assert.Equal("same.txt", firstFile.RelativePath);
        Assert.Equal(firstFile.RelativePath, secondFile.RelativePath);
        Assert.NotEqual(firstFile.Sha256, secondFile.Sha256);
        Assert.NotEqual(firstResult.Source.Key, secondResult.Source.Key);
        Assert.Equal(firstResult.Source.CommonGitDirectory, secondResult.Source.CommonGitDirectory);
        Assert.NotEqual(firstResult.Source.GitDirectory, secondResult.Source.GitDirectory);
        Assert.Equal("first workspace", File.ReadAllText(await search.ValidateOpenAsync(a, firstResult.Source, firstFile)));
        Assert.Equal("second workspace", File.ReadAllText(await search.ValidateOpenAsync(b, secondResult.Source, secondFile)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => search.ValidateOpenAsync(a, secondResult.Source, secondFile));

        TestGit.RunChecked(b.Workspace.FullRoot, "switch", "-c", "repurposed");
        await Assert.ThrowsAsync<TaskWorktreeUnavailableException>(() => search.SearchAsync(b, "same.txt", RepositoryFileMatch.Exact));
        await Assert.ThrowsAsync<TaskWorktreeUnavailableException>(() => search.RefreshAsync(b));
        await Assert.ThrowsAsync<TaskWorktreeUnavailableException>(() => search.ValidateOpenAsync(b, secondResult.Source, secondFile));
        Assert.Equal("baseline", File.ReadAllText(Path.Combine(main, "same.txt")));

        await catalog.DeleteAsync(first.Id);
        await Assert.ThrowsAsync<TaskWorktreeUnavailableException>(() => search.SearchAsync(a, "same", RepositoryFileMatch.Exact));
    }

    [GitFact]
    public async Task Renames_deletions_same_stat_edits_and_branch_moves_require_a_refresh()
    {
        var root = CreateRepository();
        var index = new RepositoryFileIndex(new RepositoryFileIndexCache(Paths));
        var workspace = new CodingWorkspace { RepositoryRoot = root };
        await index.RefreshAsync(workspace);
        var original = await index.SearchAsync(workspace, "same", RepositoryFileMatch.Exact);
        var oldHit = Assert.Single(original.Matches);
        var path = Path.Combine(root, "same.txt");
        var modified = File.GetLastWriteTimeUtc(path);
        Write(root, "same.txt", "changed!");
        File.SetLastWriteTimeUtc(path, modified);
        Assert.Equal(oldHit.Length, new FileInfo(path).Length);

        await NeedsRefreshAsync("same");
        await Assert.ThrowsAsync<InvalidOperationException>(() => index.ValidateOpenAsync(workspace, original.Source, oldHit));
        await index.RefreshAsync(workspace);
        var changed = await index.SearchAsync(workspace, "same", RepositoryFileMatch.Exact);
        Assert.NotEqual(oldHit.Sha256, Assert.Single(changed.Matches).Sha256);

        File.Move(path, Path.Combine(root, "renamed.txt"));
        await NeedsRefreshAsync("same");
        await index.RefreshAsync(workspace);
        Assert.Equal("renamed.txt", Assert.Single((await index.SearchAsync(workspace, "renamed", RepositoryFileMatch.Exact)).Matches).RelativePath);
        File.Delete(Path.Combine(root, "renamed.txt"));
        await NeedsRefreshAsync("renamed");
        await index.RefreshAsync(workspace);

        TestGit.RunChecked(root, "switch", "-c", "other-view");
        await NeedsRefreshAsync("same");
        var moved = await index.SearchAsync(workspace, "same", RepositoryFileMatch.Exact);
        Assert.Equal("refs/heads/other-view", moved.Source.Branch);
        Assert.Equal(original.Source.Key, moved.Source.Key);
        Assert.Equal(original.Source.Commit, moved.Source.Commit);

        async Task NeedsRefreshAsync(string query)
        {
            var held = await index.SearchAsync(workspace, query, RepositoryFileMatch.Exact);
            Assert.Equal(RepositoryIndexState.NeedsRefresh, held.State);
            Assert.Empty(held.Matches);
            Assert.Null(held.MatchesCheckedAt);
        }
    }

    [GitFact]
    public async Task Unstaged_tracked_deletions_and_restorations_change_the_inventory()
    {
        var root = CreateRepository();
        Write(root, "other.txt", "another tracked file");
        TestGit.RunChecked(root, "add", "other.txt");
        TestGit.RunChecked(root, "commit", "-m", "Another tracked file");
        var workspace = new CodingWorkspace { RepositoryRoot = root };
        var index = new RepositoryFileIndex(new RepositoryFileIndexCache(Paths));
        await index.RefreshAsync(workspace);
        Assert.Single((await index.SearchAsync(workspace, "other", RepositoryFileMatch.Exact)).Matches);

        File.Delete(Path.Combine(root, "same.txt"));
        var deleted = await index.SearchAsync(workspace, "other", RepositoryFileMatch.Exact);
        Assert.Equal(RepositoryIndexState.NeedsRefresh, deleted.State);
        Assert.Empty(deleted.Matches);
        var missing = await index.RefreshAsync(workspace);
        Assert.Contains(missing.Exclusions, item => item.Reason == RepositoryFileExclusion.Missing && item.Examples.Contains("same.txt"));
        Assert.Empty((await index.SearchAsync(workspace, "same", RepositoryFileMatch.Exact)).Matches);

        Write(root, "same.txt", "baseline");
        var restored = await index.SearchAsync(workspace, "same", RepositoryFileMatch.Exact);
        Assert.Equal(RepositoryIndexState.NeedsRefresh, restored.State);
        Assert.Empty(restored.Matches);
        await index.RefreshAsync(workspace);
        Assert.Equal("same.txt", Assert.Single((await index.SearchAsync(workspace, "same", RepositoryFileMatch.Exact)).Matches).RelativePath);
    }

    [GitFact]
    public async Task A_valid_cache_record_cannot_authorize_reading_or_opening_an_ignored_file()
    {
        var root = CreateRepository();
        Write(root, ".gitignore", "private.txt\n");
        var ignored = "ignored file contents"u8.ToArray();
        await File.WriteAllBytesAsync(Path.Combine(root, "private.txt"), ignored);
        var workspace = new CodingWorkspace { RepositoryRoot = root };
        var cache = new RepositoryFileIndexCache(Paths);
        var index = new RepositoryFileIndex(cache);
        var clean = await index.RefreshAsync(workspace);
        var forged = new RepositoryIndexedFile("private.txt", Convert.ToHexString(SHA256.HashData(ignored)), ignored.Length);
        var poisoned = clean with { Revision = Guid.NewGuid().ToString("N"), Files = [.. clean.Files, forged] };
        Assert.True(await cache.TryCommitAsync(poisoned, clean.Revision, default));
        Assert.Contains(forged, (await cache.ReadAsync(clean.Source.Key, default))!.Files);

        var result = await index.SearchAsync(workspace, "private", RepositoryFileMatch.Exact);
        Assert.Equal(RepositoryIndexState.NeedsRefresh, result.State);
        Assert.Empty(result.Matches);
        await Assert.ThrowsAsync<InvalidOperationException>(() => index.ValidateOpenAsync(workspace, clean.Source, forged));
        await index.RefreshAsync(workspace);
        Assert.Empty((await index.SearchAsync(workspace, "private", RepositoryFileMatch.Exact)).Matches);
    }

    [GitFact]
    public async Task A_new_nested_repository_invalidates_previously_indexed_tracked_descendants()
    {
        var root = CreateRepository();
        Write(root, "embedded/member.txt", "outer tracked file");
        TestGit.RunChecked(root, "add", "embedded/member.txt");
        TestGit.RunChecked(root, "commit", "-m", "Record existing folder");
        var workspace = new CodingWorkspace { RepositoryRoot = root };
        var index = new RepositoryFileIndex(new RepositoryFileIndexCache(Paths));
        await index.RefreshAsync(workspace);
        var before = await index.SearchAsync(workspace, "member", RepositoryFileMatch.Exact);
        var hit = Assert.Single(before.Matches);

        TestGit.InitRepository(Path.Combine(root, "embedded"));
        Assert.Contains("embedded/member.txt", TestGit.RunChecked(root, "ls-files", "--stage"));
        var invalidated = await index.SearchAsync(workspace, "same", RepositoryFileMatch.Exact);
        Assert.Equal(RepositoryIndexState.NeedsRefresh, invalidated.State);
        Assert.Empty(invalidated.Matches);
        await Assert.ThrowsAsync<InvalidOperationException>(() => index.ValidateOpenAsync(workspace, before.Source, hit));

        var refreshed = await index.RefreshAsync(workspace);
        Assert.Contains(refreshed.Exclusions, item => item.Reason == RepositoryFileExclusion.Submodule && item.Examples.Contains("embedded/member.txt"));
        Assert.Empty((await index.SearchAsync(workspace, "member", RepositoryFileMatch.Exact)).Matches);
    }

    [GitFact]
    public async Task The_index_excludes_ignored_generated_binary_oversized_and_linked_files()
    {
        var root = CreateRepository();
        Write(root, "linked/note.txt", "original tracked file");
        TestGit.RunChecked(root, "add", "linked/note.txt");
        TestGit.RunChecked(root, "commit", "-m", "Add tracked folder");
        var outside = Directory.CreateDirectory(Path.Combine(Tmp, "outside")).FullName;
        Write(outside, "note.txt", "outside contents");
        Directory.Move(Path.Combine(root, "linked"), Path.Combine(Tmp, "replaced"));
        FileSystemLinks.CreateDirectoryLink(Path.Combine(root, "linked"), outside);
        Write(root, "obj/generated.cs", "generated output");
        Write(root, ".gitignore", "ignored.txt\n");
        Write(root, "ignored.txt", "repository ignore");
        var ignoreFile = Path.Combine(Tmp, "external-ignore");
        File.WriteAllText(ignoreFile, "excluded-by-config.txt\n");
        TestGit.RunChecked(root, "config", "core.excludesFile", ignoreFile);
        Write(root, "excluded-by-config.txt", "configured ignore");
        await File.WriteAllBytesAsync(Path.Combine(root, "bytes.txt"), [1, 0, 2]);
        await using (var large = File.Create(Path.Combine(root, "large.txt"))) large.SetLength(RepositoryFileIndex.MaxFileBytes + 1);

        var workspace = new CodingWorkspace { RepositoryRoot = root };
        var index = new RepositoryFileIndex(new RepositoryFileIndexCache(Paths));
        await index.RefreshAsync(workspace);
        var result = await index.SearchAsync(workspace, "", RepositoryFileMatch.Exact);
        Assert.Contains(result.Matches, file => file.RelativePath == "same.txt");
        Assert.DoesNotContain(result.Matches, file => file.RelativePath is "linked/note.txt" or "ignored.txt"
            or "excluded-by-config.txt" or "obj/generated.cs" or "bytes.txt" or "large.txt");
        Assert.Contains(result.Exclusions, entry => entry.Reason == RepositoryFileExclusion.Ignored && entry.Count == 2);
        Assert.Contains(result.Exclusions, entry => entry.Reason == RepositoryFileExclusion.Linked && entry.Examples.Contains("linked/note.txt"));
        Assert.Contains(result.Exclusions, entry => entry.Reason == RepositoryFileExclusion.Generated);
        Assert.Contains(result.Exclusions, entry => entry.Reason == RepositoryFileExclusion.Binary);
        Assert.Contains(result.Exclusions, entry => entry.Reason == RepositoryFileExclusion.TooLarge);
        Assert.Equal("outside contents", File.ReadAllText(Path.Combine(outside, "note.txt")));
    }

    [GitFact]
    public async Task A_delayed_or_cancelled_refresh_cannot_replace_a_newer_profile_index_and_corruption_rebuilds()
    {
        var root = CreateRepository();
        var workspace = new CodingWorkspace { RepositoryRoot = root };
        var store = new RepositoryFileIndexCache(Paths);
        var current = new RepositoryFileIndex(store);
        var delayed = new DelayedCommit(store);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var pending = new RepositoryFileIndex(delayed).RefreshAsync(workspace, ct: timeout.Token);
        await delayed.Preparing.Task.WaitAsync(timeout.Token);
        Write(root, "same.txt", "new bytes");
        var latest = await current.RefreshAsync(workspace, ct: timeout.Token);
        delayed.Release.TrySetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        Assert.Equal(latest.Revision, (await store.ReadAsync(latest.Source.Key, timeout.Token))!.Revision);

        using var cancel = new CancellationTokenSource();
        var stopped = new DelayedCommit(store);
        var cancelled = new RepositoryFileIndex(stopped).RefreshAsync(workspace, ct: cancel.Token);
        await stopped.Preparing.Task.WaitAsync(timeout.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(latest.Revision, (await store.ReadAsync(latest.Source.Key, timeout.Token))!.Revision);

        var path = Assert.Single(Directory.GetFiles(store.Root, "*.file-index.json"));
        await File.WriteAllTextAsync(path, "{ broken data");
        var unavailable = await current.SearchAsync(workspace, "same", RepositoryFileMatch.Exact);
        Assert.Equal(RepositoryIndexState.NeedsRefresh, unavailable.State);
        Assert.Empty(unavailable.Matches);
        await current.RefreshAsync(workspace);
        Assert.Single((await current.SearchAsync(workspace, "same", RepositoryFileMatch.Exact)).Matches);
    }

    private string CreateRepository()
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "main")).FullName;
        TestGit.InitRepository(root);
        Write(root, "same.txt", "baseline");
        TestGit.RunChecked(root, "add", "same.txt");
        TestGit.RunChecked(root, "commit", "-m", "Baseline");
        return root;
    }

    private static void Write(string root, string relative, string text)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private sealed class DelayedCommit(IRepositoryFileIndexCache inner) : IRepositoryFileIndexCache
    {
        public TaskCompletionSource Preparing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<RepositoryIndexSnapshot?> ReadAsync(string key, CancellationToken ct) => inner.ReadAsync(key, ct);

        public async Task<bool> TryCommitAsync(RepositoryIndexSnapshot snapshot, string? expectedRevision, CancellationToken ct)
        {
            Preparing.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return await inner.TryCommitAsync(snapshot, expectedRevision, ct);
        }
    }
}
