using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Testing;

namespace SwarmCode.Hosting.Tests;

public sealed class TaskWorktreeSnapshotTests : TempDirTest
{
    [GitFact]
    public async Task Snapshot_preserves_staged_and_working_versions_and_copies_only_selected_untracked_files()
    {
        var root = InitRepository();
        Write(root, "stage.txt", "staged version\n");
        Git(root, "add", "--", "stage.txt");
        Write(root, "stage.txt", "working version\n");
        Git(root, "mv", "old name.txt", "new name.txt");
        File.Delete(Path.Combine(root, "delete.txt"));
        File.AppendAllText(Path.Combine(root, ".git", "info", "exclude"), "\nignored-local.txt\n");
        var alternateIgnores = Path.Combine(Tmp, "extra-ignores");
        File.WriteAllText(alternateIgnores, "ignored-config.txt\n");
        Git(root, "config", "core.excludesFile", alternateIgnores);
        Write(root, "ignored-local.txt", "private local ignored file\n");
        Write(root, "ignored-config.txt", "private configured ignored file\n");
        Write(root, "include.txt", "selected untracked file\n");
        Write(root, "leave.txt", "unselected untracked file\n");
        var originalIndex = File.ReadAllBytes(IndexPath(root));
        var originalCommit = Git(root, "rev-parse", "HEAD").Trim();

        var catalog = new WorkspaceSessionCatalog(Paths);
        var service = new TaskWorkspaceService(catalog, Paths);
        var choices = await service.ReadChoicesAsync(root);
        var branch = Assert.Single(choices.Branches);
        var preview = await service.PreviewSnapshotAsync(choices, branch);
        Assert.Contains(preview.Files, file => file.Path == "stage.txt" && file.Staged == 'M' && file.Working == 'M');
        Assert.Contains(preview.Files, file => file.Path == "old name.txt" && file.Staged == 'D');
        Assert.Contains(preview.Files, file => file.Path == "new name.txt" && file.Staged == 'A');
        Assert.Contains(preview.Files, file => file.Path == "delete.txt" && file.Working == 'D');
        Assert.Equal(new[] { "include.txt", "leave.txt" }, preview.Files.Where(file => file.Untracked).Select(file => file.Path));
        var selection = new TaskWorktreeSnapshotSelection(preview, ["include.txt"]);
        var task = await service.CreateAsync(choices, branch, null, null, null, false, snapshot: selection);
        var worktree = Assert.IsType<TaskWorktreeBinding>(task.TaskWorktree).Worktree;

        Assert.Equal(originalIndex, File.ReadAllBytes(IndexPath(root)));
        Assert.Equal(originalCommit, Git(root, "rev-parse", "HEAD").Trim());
        Assert.Equal(originalCommit, Git(worktree.Path, "rev-parse", "HEAD").Trim());
        Assert.Equal("working version\n", File.ReadAllText(Path.Combine(root, "stage.txt")));
        Assert.Equal("working version\n", File.ReadAllText(Path.Combine(worktree.Path, "stage.txt")));
        Assert.Equal("staged version", Git(worktree.Path, "show", ":stage.txt").Trim());
        Assert.Equal("rename content\n", File.ReadAllText(Path.Combine(worktree.Path, "new name.txt")));
        Assert.False(File.Exists(Path.Combine(worktree.Path, "old name.txt")));
        Assert.False(File.Exists(Path.Combine(worktree.Path, "delete.txt")));
        Assert.Equal("deleted only in working files", Git(worktree.Path, "show", ":delete.txt").Trim());
        Assert.Equal("selected untracked file\n", File.ReadAllText(Path.Combine(worktree.Path, "include.txt")));
        foreach (var file in new[] { "leave.txt", "ignored-local.txt", "ignored-config.txt" })
        {
            Assert.True(File.Exists(Path.Combine(root, file)));
            Assert.False(File.Exists(Path.Combine(worktree.Path, file)));
        }
        Assert.Equal(Git(root, "ls-files", "--stage", "-z"), Git(worktree.Path, "ls-files", "--stage", "-z"));
    }

    [GitFact]
    public async Task Snapshot_preview_uses_a_deep_scratch_index_without_changing_the_source_index()
    {
        var root = InitRepository();
        Git(root, "config", "core.longpaths", "false");
        Write(root, "stage.txt", "unsaved local change\n");
        var index = File.ReadAllBytes(IndexPath(root));
        var choices = await TaskWorktrees.ListAsync(root);
        var branch = Assert.Single(choices.Branches);
        var scratch = Path.Combine(Tmp, new string('s', 120), new string('t', 120));

        var preview = await TaskWorktreeSnapshot.PreviewAsync(choices, branch, scratch);

        Assert.Contains(preview.Files, file => file.Path == "stage.txt" && file.Working == 'M');
        Assert.Equal(index, File.ReadAllBytes(IndexPath(root)));
    }

    [GitFact]
    public async Task Same_length_and_timestamp_changes_after_preview_refuse_creation()
    {
        var root = InitRepository();
        var catalog = new WorkspaceSessionCatalog(Paths);
        var service = new TaskWorkspaceService(catalog, Paths);
        var choices = await service.ReadChoicesAsync(root);
        var branch = Assert.Single(choices.Branches);
        var preview = await service.PreviewSnapshotAsync(choices, branch);
        Assert.Empty(preview.Files);
        var path = Path.Combine(root, "stage.txt");
        var mtime = File.GetLastWriteTimeUtc(path);
        Write(root, "stage.txt", "xxxx\n");
        File.SetLastWriteTimeUtc(path, mtime);
        var index = File.ReadAllBytes(IndexPath(root));

        var held = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(choices, branch, null, null, null,
            false, snapshot: new(preview, [])));
        Assert.Contains("source changed", held.Message);
        Assert.Empty(await catalog.ListAsync());
        Assert.Equal(index, File.ReadAllBytes(IndexPath(root)));
        Assert.Equal("xxxx\n", File.ReadAllText(path));
        Assert.Empty(Git(root, "branch", "--list", "swarmcode/task-*").Trim());

        var current = await service.PreviewSnapshotAsync(choices, branch);
        using var capture = await TaskWorktreeSnapshot.CaptureAsync(choices, branch, new(current, []), Path.Combine(Tmp, "snapshot-scratch"));
        Write(root, "stage.txt", "yyyy\n");
        File.SetLastWriteTimeUtc(path, mtime);
        var changedDuringPreparation = await Assert.ThrowsAsync<InvalidOperationException>(() => capture.VerifySourceAsync(choices, branch));
        Assert.Contains("source changed", changedDuringPreparation.Message);
        Assert.Equal(index, File.ReadAllBytes(IndexPath(root)));
    }

    [GitFact]
    public async Task Unsupported_index_flags_are_reported_without_mutating_the_index()
    {
        var root = InitRepository();
        var service = new TaskWorkspaceService(new(Paths), Paths);
        var choices = await service.ReadChoicesAsync(root);
        var branch = Assert.Single(choices.Branches);
        Write(root, "intent.txt", "local file\n");
        Git(root, "add", "-N", "--", "intent.txt");
        var intentIndex = File.ReadAllBytes(IndexPath(root));
        var intent = await Assert.ThrowsAsync<InvalidOperationException>(() => service.PreviewSnapshotAsync(choices, branch));
        Assert.Contains("intent-to-add", intent.Message);
        Assert.Equal(intentIndex, File.ReadAllBytes(IndexPath(root)));
        Assert.Equal("local file\n", File.ReadAllText(Path.Combine(root, "intent.txt")));

        Git(root, "update-index", "--force-remove", "--", "intent.txt");
        Git(root, "update-index", "--assume-unchanged", "--", "stage.txt");
        var assumeIndex = File.ReadAllBytes(IndexPath(root));
        var assume = await Assert.ThrowsAsync<InvalidOperationException>(() => service.PreviewSnapshotAsync(choices, branch));
        Assert.Contains("assume-unchanged", assume.Message);
        Assert.Equal(assumeIndex, File.ReadAllBytes(IndexPath(root)));
    }

    [GitFact]
    public async Task Interrupted_publication_retains_a_dirty_applied_snapshot_without_replaying_it()
    {
        var root = InitRepository();
        Write(root, "stage.txt", "staged local data\n");
        Git(root, "add", "--", "stage.txt");
        Write(root, "stage.txt", "unsaved local data\n");
        var index = File.ReadAllBytes(IndexPath(root));
        var catalog = new WorkspaceSessionCatalog(Paths);
        var service = new TaskWorkspaceService(catalog, Paths);
        var choices = await service.ReadChoicesAsync(root);
        var branch = Assert.Single(choices.Branches);
        var preview = await service.PreviewSnapshotAsync(choices, branch);
        var id = Guid.NewGuid().ToString("N");
        var planned = (await TaskWorktrees.PrepareNewAsync(choices, branch, Paths.WorktreesDirectory, id))
            with { SnapshotOwner = TaskWorktreeSnapshotOwner.CurrentProcess() };
        using (var capture = await TaskWorktreeSnapshot.CaptureAsync(choices, branch, new(preview, []), Path.Combine(Tmp, "snapshot-scratch")))
        {
            await Assert.ThrowsAsync<IOException>(() => catalog.PublishTaskWorktreeAsync(id, root, null, null, false, planned, async () =>
            {
                await capture.VerifySourceAsync(choices, branch);
                await TaskWorktrees.MaterializeAsync(choices, branch, planned);
                using var publication = await capture.ApplyAsync(planned);
                throw new IOException("Interrupted before catalog publication");
            }, default));
        }

        var reopened = new WorkspaceSessionCatalog(Paths);
        var retained = await new TaskWorkspaceService(reopened, Paths).ReadChoicesAsync(root);
        Assert.Contains(retained.RetainedWorktrees, item => item.Contains(planned.Worktree.Path, StringComparison.Ordinal));
        Assert.Null(await reopened.GetAsync(id));
        Assert.Equal("unsaved local data\n", File.ReadAllText(Path.Combine(planned.Worktree.Path, "stage.txt")));
        Assert.Equal("staged local data", Git(planned.Worktree.Path, "show", ":stage.txt").Trim());
        Assert.Equal(index, File.ReadAllBytes(IndexPath(root)));
    }

    [GitFact]
    public async Task Snapshot_applies_file_directory_replacements_without_copying_unselected_children()
    {
        var root = InitRepository();
        Write(root, "flat", "original file");
        Directory.CreateDirectory(Path.Combine(root, "tree", "nested"));
        Write(root, Path.Combine("tree", "child.txt"), "original child");
        Write(root, Path.Combine("tree", "nested", "child.txt"), "original nested child");
        Git(root, "add", "-A");
        Git(root, "commit", "-m", "File and directory baseline");

        File.Delete(Path.Combine(root, "flat"));
        Directory.CreateDirectory(Path.Combine(root, "flat"));
        Write(root, Path.Combine("flat", "include.txt"), "selected child");
        Write(root, Path.Combine("flat", "leave.txt"), "unselected child");
        File.Delete(Path.Combine(root, "tree", "nested", "child.txt"));
        File.Delete(Path.Combine(root, "tree", "child.txt"));
        Directory.Delete(Path.Combine(root, "tree", "nested"));
        Directory.Delete(Path.Combine(root, "tree"));
        Write(root, "tree", "replacement file");
        var index = File.ReadAllBytes(IndexPath(root));

        var service = new TaskWorkspaceService(new(Paths), Paths);
        var choices = await service.ReadChoicesAsync(root);
        var branch = Assert.Single(choices.Branches);
        var preview = await service.PreviewSnapshotAsync(choices, branch);
        Assert.Contains(preview.Files, file => file.Path == "flat" && file.Working == 'D');
        Assert.Contains(preview.Files, file => file.Path == "flat/leave.txt" && file.Untracked);
        var task = await service.CreateAsync(choices, branch, null, null, null, false, snapshot: new(preview, ["flat/include.txt", "tree"]));
        var target = Assert.IsType<TaskWorktreeBinding>(task.TaskWorktree).Worktree.Path;

        Assert.Equal("selected child", File.ReadAllText(Path.Combine(target, "flat", "include.txt")));
        Assert.False(File.Exists(Path.Combine(target, "flat", "leave.txt")));
        Assert.Equal("replacement file", File.ReadAllText(Path.Combine(target, "tree")));
        Assert.Equal("unselected child", File.ReadAllText(Path.Combine(root, "flat", "leave.txt")));
        Assert.Equal(index, File.ReadAllBytes(IndexPath(root)));
    }

    [GitFact]
    public async Task Case_only_rename_is_refused_before_creating_a_worktree_on_a_case_insensitive_checkout()
    {
        var root = InitRepository();
        Git(root, "config", "core.ignorecase", "true");
        Git(root, "mv", "stage.txt", "temporary-case-name.txt");
        Git(root, "mv", "temporary-case-name.txt", "Stage.txt");
        var index = File.ReadAllBytes(IndexPath(root));
        var service = new TaskWorkspaceService(new(Paths), Paths);
        var choices = await service.ReadChoicesAsync(root);
        var issue = await Assert.ThrowsAsync<InvalidOperationException>(() => service.PreviewSnapshotAsync(choices, Assert.Single(choices.Branches)));

        Assert.Contains("differ only by case", issue.Message);
        Assert.Equal(index, File.ReadAllBytes(IndexPath(root)));
        Assert.Equal("base\n", File.ReadAllText(Path.Combine(root, "Stage.txt")));
        Assert.Empty(Git(root, "branch", "--list", "swarmcode/task-*").Trim());
    }

    [GitFact]
    public async Task Publication_fences_Git_writers_and_refuses_an_unexpected_file_instead_of_discarding_it()
    {
        var root = InitRepository();
        var catalog = new WorkspaceSessionCatalog(Paths);
        var service = new TaskWorkspaceService(catalog, Paths);
        var baseCommit = Git(root, "rev-parse", "HEAD").Trim();
        Git(root, "branch", "same-commit", baseCommit);
        var otherCommit = Git(root, "commit-tree", baseCommit + "^{tree}", "-p", baseCommit, "-m", "Concurrent fixture").Trim();
        Write(root, "stage.txt", "working content\n");
        var choices = await service.ReadChoicesAsync(root);
        var branch = choices.Branches.Single(branch => branch.Ref == choices.Destination.Ref);
        var preview = await service.PreviewSnapshotAsync(choices, branch);
        var id = Guid.NewGuid().ToString("N");
        var planned = (await TaskWorktrees.PrepareNewAsync(choices, branch, Paths.WorktreesDirectory, id))
            with { SnapshotOwner = TaskWorktreeSnapshotOwner.CurrentProcess() };
        var working = planned.Worktree.Path;
        using var capture = await TaskWorktreeSnapshot.CaptureAsync(choices, branch, new(preview, []), Path.Combine(Tmp, "fence-scratch"));
        TaskWorktreeSnapshot.Publication? publication = null;
        InvalidOperationException refused;
        try
        {
            refused = await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.PublishTaskWorktreeAsync(id, root, null, null, false, planned, async () =>
            {
                await TaskWorktrees.MaterializeAsync(choices, branch, planned);
                publication = await capture.ApplyAsync(planned);
                Assert.NotEqual(0, TestGit.Run(working, "switch", "same-commit").ExitCode);
                Assert.NotEqual(0, TestGit.Run(working, "update-ref", "refs/heads/" + planned.Worktree.Branch, otherCommit, baseCommit).ExitCode);
                Assert.Equal(baseCommit, Git(working, "rev-parse", "HEAD").Trim());
                Assert.Equal(planned.Worktree.Branch, Git(working, "branch", "--show-current").Trim());
                Write(working, "outside-preview.txt", "another writer's file");
            }, default, verifyBeforePublication: () => publication!.VerifyAsync()));
        }
        finally { publication?.Dispose(); }

        Assert.Contains("outside the reviewed snapshot", refused.Message);
        Assert.Null(await catalog.GetAsync(id));
        Assert.Equal("another writer's file", File.ReadAllText(Path.Combine(working, "outside-preview.txt")));
        Assert.False(File.Exists(Path.Combine(root, "outside-preview.txt")));
    }

    [GitFact]
    public async Task An_owning_reopen_releases_only_the_exact_abandoned_snapshot_reservation()
    {
        var root = InitRepository();
        var catalog = new WorkspaceSessionCatalog(Paths);
        var choices = await TaskWorktrees.ListAsync(root);
        var branch = Assert.Single(choices.Branches);
        var reopened = new WorkspaceSessionCatalog(Paths);
        var observer = new SessionCodingWorkspaceResolver(reopened, Options.Create(new CodingOptions { RepositoryRoot = root }));
        var ownership = new FileTaskOwnership(Paths);
        using var services = new ServiceCollection().AddSingleton(reopened).AddSingleton(ownership).BuildServiceProvider();

        foreach (var mode in new[] { "abandoned", "foreign", "live", "unverifiable" })
        {
            var live = TaskWorktreeSnapshotOwner.CurrentProcess();
            var owner = mode switch
            {
                "live" => live,
                "unverifiable" => live with { StartedUtcTicks = 0 },
                _ => live with { StartedUtcTicks = live.StartedUtcTicks - TimeSpan.TicksPerDay },
            };
            var id = Guid.NewGuid().ToString("N");
            var planned = (await TaskWorktrees.PrepareNewAsync(choices, branch, Paths.WorktreesDirectory, id)) with { SnapshotOwner = owner };
            var target = planned.Worktree.Path;
            var task = await catalog.PublishTaskWorktreeAsync(id, root, null, null, false, planned,
                () => TaskWorktrees.MaterializeAsync(choices, branch, planned), default);
            Write(target, "stage.txt", "published staged content");
            Git(target, "add", "--", "stage.txt");
            Write(target, "stage.txt", "published working content");
            var index = IndexPath(target);
            var indexBytes = File.ReadAllBytes(index);
            var privateIndex = index + ".task-snapshot-" + owner.OperationId;
            var marker = index + ".lock";
            var markerText = "Talavine task snapshot " + (mode == "foreign" ? Guid.NewGuid().ToString("N") : owner.OperationId) + "\n";
            File.WriteAllText(marker, markerText);
            File.WriteAllBytes(privateIndex, indexBytes);

            Assert.Equal(target, (await observer.ResolveAsync(task.Id, default))!.RepositoryRoot);
            await TaskOwnerRecovery.CheckAsync(services, task.Id, default);
            Assert.Equal(markerText, File.ReadAllText(marker));
            using (var execution = ownership.Acquire(task.Id))
            using (ownership.Bind(execution))
                await TaskOwnerRecovery.CheckAsync(services, task.Id, default);

            Assert.Equal(indexBytes, File.ReadAllBytes(index));
            Assert.Equal("published working content", File.ReadAllText(Path.Combine(target, "stage.txt")));
            Assert.Equal(branch.Commit, Git(target, "rev-parse", "HEAD").Trim());
            if (mode == "abandoned")
            {
                Assert.False(File.Exists(marker));
                Assert.False(File.Exists(privateIndex));
                Assert.Equal("published staged content", Git(target, "show", ":stage.txt").Trim());
                Git(target, "add", "--", "stage.txt");
            }
            else
            {
                Assert.Equal(markerText, File.ReadAllText(marker));
                Assert.Equal(indexBytes, File.ReadAllBytes(privateIndex));
            }
        }
    }

    [GitFact]
    public async Task Pending_snapshot_cleanup_keeps_clean_checkouts_with_unresolved_reservations()
    {
        var root = InitRepository();
        var catalog = new WorkspaceSessionCatalog(Paths);
        var choices = await TaskWorktrees.ListAsync(root);
        var branch = Assert.Single(choices.Branches);
        foreach (var mode in new[] { "foreign", "live", "unverifiable", "private-writer" })
        {
            var live = TaskWorktreeSnapshotOwner.CurrentProcess();
            var owner = mode switch
            {
                "live" => live,
                "unverifiable" => live with { StartedUtcTicks = 0 },
                _ => live with { StartedUtcTicks = live.StartedUtcTicks - TimeSpan.TicksPerDay },
            };
            var id = Guid.NewGuid().ToString("N");
            var planned = (await TaskWorktrees.PrepareNewAsync(choices, branch, Paths.WorktreesDirectory, id)) with { SnapshotOwner = owner };
            var target = planned.Worktree.Path;
            await Assert.ThrowsAsync<IOException>(() => catalog.PublishTaskWorktreeAsync(id, root, null, null, false, planned, async () =>
            {
                await TaskWorktrees.MaterializeAsync(choices, branch, planned);
                throw new IOException("Stopped before copying the first file.");
            }, default));

            Assert.Empty(Git(target, "--no-optional-locks", "status", "--porcelain"));
            var index = IndexPath(target);
            var reservation = mode switch
            {
                "foreign" => index + ".lock",
                "private-writer" => index + ".task-snapshot-" + owner.OperationId + ".lock",
                _ => index + ".task-snapshot-" + owner.OperationId + ".owner",
            };
            var marker = "Talavine task snapshot " + owner.OperationId + "\n";
            var payload = mode == "foreign" ? "a different Git reservation" : marker;
            File.WriteAllText(reservation, payload);
            if (mode == "private-writer") File.WriteAllText(index + ".lock", marker);

            var reopened = new WorkspaceSessionCatalog(Paths);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var retained = await reopened.ReconcileTaskWorktreesAsync(choices.CommonGitDirectory, id, default);
                Assert.Contains("snapshot's Git reservation", Assert.Single(retained));
                Assert.Equal(payload, File.ReadAllText(reservation));
                Assert.Equal("base\n", File.ReadAllText(Path.Combine(target, "stage.txt")));
                Assert.Null(await reopened.GetAsync(id));
            }
            if (mode == "private-writer") Assert.Equal(marker, File.ReadAllText(index + ".lock"));
        }
    }

    private string InitRepository()
    {
        var root = Path.Combine(Tmp, "main");
        Directory.CreateDirectory(root);
        TestGit.InitRepository(root);
        Write(root, "stage.txt", "base\n");
        Write(root, "old name.txt", "rename content\n");
        Write(root, "delete.txt", "deleted only in working files\n");
        Git(root, "add", "-A");
        Git(root, "commit", "-m", "Reviewed baseline");
        return root;
    }

    private static string IndexPath(string root) => Path.GetFullPath(Git(root, "rev-parse", "--git-path", "index").Trim(), root);
    private static void Write(string root, string file, string contents) => File.WriteAllText(Path.Combine(root, file), contents);
    private static string Git(string root, params string[] args) => TestGit.RunChecked(root, args);
}
