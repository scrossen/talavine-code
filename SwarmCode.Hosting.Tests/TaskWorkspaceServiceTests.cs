using Microsoft.Extensions.Options;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Testing;

namespace SwarmCode.Hosting.Tests;

public sealed partial class TaskWorkspaceServiceTests : TempDirTest
{
    [GitFact]
    public async Task Creation_binds_an_explicit_baseline_and_rejects_a_moved_checkout_without_touching_dirty_files()
    {
        var root = GitRepo("primary");
        Git(root, "branch", "stable");
        var choices = await TaskWorktrees.ListAsync(root);
        var stable = choices.Branches.Single(branch => branch.Ref == "refs/heads/stable");
        Commit(root, "new HEAD");
        await File.WriteAllTextAsync(Path.Combine(root, "change.txt"), "dirty destination");

        var catalog = new WorkspaceSessionCatalog(Paths);
        var service = new TaskWorkspaceService(catalog, Paths);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(choices, stable, null, null, null, false));
        Assert.Contains("checkout changed", refused.Message);
        Assert.Empty(await catalog.ListAsync());

        choices = await TaskWorktrees.ListAsync(root);
        var task = await service.CreateAsync(choices, stable, null, null, null, false);
        var binding = Assert.IsType<TaskWorktreeBinding>(task.TaskWorktree);
        Assert.Equal(stable.Commit, binding.Worktree.BaseCommit);
        Assert.Equal(stable.Commit, Git(binding.Worktree.Path, "rev-parse", "HEAD").Trim());
        Assert.Equal("baseline", (await File.ReadAllTextAsync(Path.Combine(binding.Worktree.WorkingRoot, "change.txt"))).Trim());
        Assert.Equal("dirty destination", await File.ReadAllTextAsync(Path.Combine(root, "change.txt")));

        var reopened = new WorkspaceSessionCatalog(Paths);
        var resolver = new SessionCodingWorkspaceResolver(reopened, Options.Create(new CodingOptions { RepositoryRoot = root }));
        var workspace = Assert.IsType<CodingWorkspace>(await resolver.ResolveAsync(task.Id));
        Assert.Equal(binding.Worktree.WorkingRoot, workspace.FullRoot);
        Assert.Equal(binding, workspace.TaskWorktree);
    }

    [GitFact]
    public async Task Fork_and_local_checkout_references_keep_the_worktree_and_stale_deleted_actions_do_not_run()
    {
        var (root, catalog, service, task, binding) = await ManagedTaskAsync();
        var competing = new WorkspaceSessionCatalog(Paths);
        var rename = competing.RenameAsync(task.Id, "Renamed elsewhere");
        var fork = await catalog.PublishForkAsync(task.Id, (_, _) => Task.CompletedTask, default);
        await rename;
        var after = Assert.IsType<WorkspaceSessionInfo>(await competing.GetAsync(task.Id));
        Assert.Equal("Renamed elsewhere", after.Title);
        Assert.Equal(binding, after.TaskWorktree);
        Assert.Equal(TaskWorktreeOwnership.Shared, fork.TaskWorktree?.Ownership);
        Assert.Equal(task.WorkingRoot, fork.WorkingRoot);

        var referenced = await Assert.ThrowsAsync<InvalidOperationException>(() => service.RemoveAsync(task.Id, binding));
        Assert.Contains("Other sessions", referenced.Message);
        await competing.DeleteAsync(fork.Id);
        var local = await competing.CreateAsync(binding.Worktree.Path);
        referenced = await Assert.ThrowsAsync<InvalidOperationException>(() => service.RemoveAsync(task.Id, binding));
        Assert.Contains("Other sessions", referenced.Message);
        await competing.DeleteAsync(local.Id);

        var dependentChoices = await TaskWorktrees.ListAsync(binding.Worktree.WorkingRoot);
        var dependent = await service.CreateAsync(dependentChoices,
            dependentChoices.Branches.Single(branch => branch.Ref == dependentChoices.Destination.Ref), null, null, null, false);
        referenced = await Assert.ThrowsAsync<InvalidOperationException>(() => service.RemoveAsync(task.Id, binding));
        Assert.Contains("Other sessions", referenced.Message);
        await competing.DeleteAsync(dependent.Id);

        await File.WriteAllTextAsync(Path.Combine(binding.Worktree.Path, "change.txt"), "dirty task");
        Assert.False((await service.RemoveAsync(task.Id, binding)).Removed);
        Assert.True(Directory.Exists(binding.Worktree.Path));
        await File.WriteAllTextAsync(Path.Combine(binding.Worktree.Path, "change.txt"), "baseline\n");
        await File.AppendAllTextAsync(Path.Combine(root, ".git", "info", "exclude"), "\nprivate-notes.txt\n");
        var notes = Path.Combine(binding.Worktree.Path, "private-notes.txt");
        await File.WriteAllTextAsync(notes, "local worktree notes");
        Assert.Empty(Git(binding.Worktree.Path, "status", "--porcelain").Trim());
        Assert.Contains("ignored files", (await service.RemoveAsync(task.Id, binding)).Message);
        Assert.Equal("local worktree notes", await File.ReadAllTextAsync(notes));
        await competing.DeleteAsync(task.Id);
        var stale = await Assert.ThrowsAsync<InvalidOperationException>(() => service.RemoveAsync(task.Id, binding));
        Assert.Contains("deleted", stale.Message);
        Assert.True(Directory.Exists(binding.Worktree.Path));
        Assert.Equal("baseline", (await File.ReadAllTextAsync(Path.Combine(root, "change.txt"))).Trim());
    }

    [GitFact]
    public async Task Borrowing_a_registered_checkout_preserves_its_branch_and_rejects_a_repurposed_folder()
    {
        var root = GitRepo("primary");
        var checkout = Path.Combine(Tmp, "existing");
        Git(root, "worktree", "add", "-b", "existing", checkout);
        var choices = await TaskWorktrees.ListAsync(root);
        var selected = Assert.Single(choices.Borrowable);
        var catalog = new WorkspaceSessionCatalog(Paths);
        var service = new TaskWorkspaceService(catalog, Paths);
        var task = await service.CreateAsync(choices, null, selected, null, null, false);
        var binding = Assert.IsType<TaskWorktreeBinding>(task.TaskWorktree);
        Assert.Equal(TaskWorktreeOwnership.Borrowed, binding.Ownership);
        Assert.Equal(selected.Path, binding.Worktree.WorkingRoot);
        Assert.False((await service.RemoveAsync(task.Id, binding)).Removed);
        Assert.True(Directory.Exists(selected.Path));

        Git(root, "worktree", "remove", checkout);
        GitRepo("existing");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReviewAsync(task.Id, binding));
        Assert.Contains("different Git repository", error.Message);
        var resolver = new SessionCodingWorkspaceResolver(catalog, Options.Create(new CodingOptions { RepositoryRoot = root }));
        await Assert.ThrowsAsync<TaskWorktreeUnavailableException>(() => resolver.ResolveAsync(task.Id));
        Assert.False((await service.RemoveAsync(task.Id, binding)).Removed);
    }

    [GitFact]
    public async Task Fast_forward_updates_the_exact_branch_and_files_and_preserves_ignored_collisions()
    {
        var (root, _, service, task, binding) = await ManagedTaskAsync();
        var source = binding.Worktree.Path;
        const string collision = "ignored.txt";
        await File.WriteAllTextAsync(Path.Combine(source, collision), "tracked task file");
        Git(source, "add", "--", collision);
        Git(source, "commit", "-m", "add task file");
        var reviewed = await service.ReviewAsync(task.Id, binding);
        Assert.True(reviewed.CanIntegrate, reviewed.Summary);
        var ignoredFile = Path.Combine(root, collision);
        await File.AppendAllTextAsync(Path.Combine(root, ".git", "info", "exclude"), "\n" + collision + "\n");
        await File.WriteAllTextAsync(ignoredFile, "ignored destination contents");

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => service.IntegrateAsync(task.Id, binding, reviewed));
        Assert.Equal(binding.DestinationCommit, Git(root, "rev-parse", "HEAD").Trim());
        Assert.Equal("ignored destination contents", await File.ReadAllTextAsync(ignoredFile));
        Assert.False(File.Exists(Path.Combine(root, ".git", "index.lock")));

        File.Delete(ignoredFile);
        await service.IntegrateAsync(task.Id, binding, reviewed);
        Assert.Equal(reviewed.SourceCommit, Git(root, "rev-parse", "HEAD").Trim());
        Assert.Equal(binding.DestinationRef, Git(root, "symbolic-ref", "HEAD").Trim());
        Assert.Equal("tracked task file", await File.ReadAllTextAsync(ignoredFile));
        Assert.Empty(Git(root, "status", "--porcelain").Trim());
        Assert.True((await service.RemoveAsync(task.Id, binding)).Removed);
        Assert.False(Directory.Exists(source));
    }

    [GitFact]
    public async Task Integration_preserves_an_existing_merge_even_when_the_destination_status_is_clean()
    {
        var (root, _, service, task, binding) = await ManagedTaskAsync();
        Commit(binding.Worktree.Path, "task edit");
        var reviewed = await service.ReviewAsync(task.Id, binding);
        Assert.True(reviewed.CanIntegrate, reviewed.Summary);
        var secondWorktree = Path.Combine(Tmp, "existing-merge");
        Git(root, "worktree", "add", "-b", "existing-merge", secondWorktree);
        Git(secondWorktree, "commit", "--allow-empty", "-m", "another user's commit");
        Git(root, "merge", "--no-ff", "--no-commit", "existing-merge");
        Assert.Empty(Git(root, "status", "--porcelain").Trim());
        var mergeHead = Path.Combine(root, ".git", "MERGE_HEAD");
        var before = await File.ReadAllTextAsync(mergeHead);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.IntegrateAsync(task.Id, binding, reviewed));
        Assert.Contains("already in progress", error.Message);
        Assert.Equal(before, await File.ReadAllTextAsync(mergeHead));
        Assert.Equal(reviewed.DestinationCommit, Git(root, "rev-parse", "HEAD").Trim());
    }

    [GitFact]
    public async Task Restart_keeps_a_foreign_lock_and_publishes_only_the_exact_prepared_index_with_owned_marker()
    {
        var (root, _, service, task, binding) = await ManagedTaskAsync();
        var source = binding.Worktree.Path;
        Commit(source, "new task content");
        var reviewed = await service.ReviewAsync(task.Id, binding);
        var operationId = Guid.NewGuid().ToString("N");
        var realIndex = Path.Combine(root, ".git", "index");
        var privateIndex = realIndex + ".talavine-" + operationId;
        var marker = realIndex + ".lock";

        // Recreate the persisted post-ref-commit state. The destination files and private index
        // contain the exact reviewed tree while the real index still contains the old tree.
        File.Copy(Path.GetFullPath(Git(source, "rev-parse", "--git-path", "index").Trim(), source), privateIndex);
        File.Copy(Path.Combine(source, "change.txt"), Path.Combine(root, "change.txt"), overwrite: true);
        Git(root, "update-ref", "HEAD", reviewed.SourceCommit, reviewed.DestinationCommit);
        await File.WriteAllTextAsync(marker, "foreign Git lock");
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(Paths.SessionIndexPath))!.AsObject();
        doc["pendingTaskIntegrations"] = JsonSerializer.SerializeToNode(new[] { new { TaskId = task.Id, Binding = binding, Reviewed = reviewed, OperationId = operationId } },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await File.WriteAllTextAsync(Paths.SessionIndexPath, doc.ToJsonString());

        var reopened = new TaskWorkspaceService(new(Paths), Paths);
        var held = await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.ReviewAsync(task.Id, binding));
        Assert.Contains("interrupted integration", held.Message);
        Assert.Equal("foreign Git lock", await File.ReadAllTextAsync(marker));
        Assert.True(File.Exists(privateIndex));

        await File.WriteAllTextAsync(marker, "Talavine worktree integration " + operationId + "\n");
        var recovered = await reopened.ReviewAsync(task.Id, binding);
        Assert.Contains("already includes", recovered.Summary);
        Assert.False(File.Exists(marker));
        Assert.False(File.Exists(privateIndex));
        Assert.Equal(reviewed.SourceCommit, Git(root, "rev-parse", "HEAD").Trim());
        Assert.Empty(Git(root, "status", "--porcelain").Trim());
    }

    [GitFact]
    public async Task Next_project_read_reconciles_only_an_unpublished_unchanged_worktree_after_interruption()
    {
        var root = GitRepo("primary");
        var catalog = new WorkspaceSessionCatalog(Paths);
        var id = Guid.NewGuid().ToString("N");
        var choices = await TaskWorktrees.ListAsync(root);
        var branch = Assert.Single(choices.Branches);
        var binding = await TaskWorktrees.PrepareNewAsync(choices, branch, Paths.WorktreesDirectory, id);
        await Assert.ThrowsAsync<IOException>(() => catalog.PublishTaskWorktreeAsync(id, root, null, null, false, binding, async () =>
        {
            await TaskWorktrees.MaterializeAsync(choices, branch, binding);
            throw new IOException("Publication interrupted");
        }, default));
        Assert.Null(await catalog.GetAsync(id));
        Assert.True(Directory.Exists(binding.Worktree.Path));

        var reopened = new WorkspaceSessionCatalog(Paths);
        var service = new TaskWorkspaceService(reopened, Paths);
        var recovered = await service.ReadChoicesAsync(root);
        Assert.Empty(recovered.RetainedWorktrees);
        Assert.False(Directory.Exists(binding.Worktree.Path));
        Assert.Empty(Git(root, "branch", "--list", binding.Worktree.Branch).Trim());
        Assert.Empty(await reopened.ListAsync());
    }

    [GitFact]
    public async Task Creation_recovery_removes_only_the_exact_branch_left_by_a_failed_worktree_add()
    {
        var root = GitRepo("primary");
        var catalog = new WorkspaceSessionCatalog(Paths);
        var choices = await TaskWorktrees.ListAsync(root);
        var branch = Assert.Single(choices.Branches);
        var id = Guid.NewGuid().ToString("N");
        var binding = await TaskWorktrees.PrepareNewAsync(choices, branch, Paths.WorktreesDirectory, id);
        Git(root, "branch", "unrelated", branch.Commit);
        await Assert.ThrowsAsync<IOException>(() => catalog.PublishTaskWorktreeAsync(id, root, null, null, false, binding, () =>
        {
            Git(root, "branch", binding.Worktree.Branch, binding.Worktree.BaseCommit);
            throw new IOException("Git interrupted after the branch was created");
        }, default));
        Assert.False(Directory.Exists(binding.Worktree.Path));
        Assert.Contains(binding.Worktree.Branch, Git(root, "branch", "--list"));

        var reopened = new TaskWorkspaceService(new(Paths), Paths);
        var recovered = await reopened.ReadChoicesAsync(root);
        Assert.Empty(recovered.RetainedWorktrees);
        Assert.Empty(Git(root, "branch", "--list", binding.Worktree.Branch).Trim());
        Assert.Equal(branch.Commit, Git(root, "rev-parse", "refs/heads/unrelated").Trim());
    }

    [GitFact]
    public async Task Removal_and_creation_recovery_preserve_a_clean_worktree_with_a_merge_in_progress()
    {
        var (root, catalog, service, task, binding) = await ManagedTaskAsync();
        const string incomingBranch = "incoming-empty-change";
        var incoming = Path.Combine(Tmp, "incoming");
        Git(root, "worktree", "add", "-b", incomingBranch, incoming);
        Git(incoming, "commit", "--allow-empty", "-m", "Incoming empty commit");
        var incomingHead = Git(incoming, "rev-parse", "HEAD").Trim();

        var publishedMerge = StartCleanMerge(binding.Worktree.Path);
        var removal = await service.RemoveAsync(task.Id, binding);
        Assert.False(removal.Removed);
        Assert.Contains("Git operation in progress", removal.Message);
        Assert.Equal(incomingHead, (await File.ReadAllTextAsync(publishedMerge)).Trim());

        var choices = await TaskWorktrees.ListAsync(root);
        var branch = choices.Branches.Single(candidate => candidate.Ref == choices.Destination.Ref);
        var id = Guid.NewGuid().ToString("N");
        var pending = await TaskWorktrees.PrepareNewAsync(choices, branch, Paths.WorktreesDirectory, id);
        string? unpublishedMerge = null;
        await Assert.ThrowsAsync<IOException>(() => catalog.PublishTaskWorktreeAsync(id, root, null, null, false, pending, async () =>
        {
            await TaskWorktrees.MaterializeAsync(choices, branch, pending);
            unpublishedMerge = StartCleanMerge(pending.Worktree.Path);
            throw new IOException("Publication interrupted");
        }, default));

        var reopened = new TaskWorkspaceService(new(Paths), Paths);
        var recovered = await reopened.ReadChoicesAsync(root);
        Assert.Contains(recovered.RetainedWorktrees, note => note.Contains("Git operation in progress", StringComparison.Ordinal));
        var mergeMetadata = Assert.IsType<string>(unpublishedMerge);
        Assert.Equal(incomingHead, (await File.ReadAllTextAsync(mergeMetadata)).Trim());
        Assert.Contains(recovered.Borrowable, checkout => checkout.Path == pending.Worktree.Path);
        var index = Path.GetFullPath(Git(pending.Worktree.Path, "rev-parse", "--git-path", "index").Trim(), pending.Worktree.Path);
        var indexBeforeMove = await File.ReadAllBytesAsync(index);

        var relocated = Path.Combine(Tmp, "relocated-checkout");
        Directory.Move(pending.Worktree.Path, relocated);
        recovered = await reopened.ReadChoicesAsync(root);
        Assert.Contains(recovered.RetainedWorktrees, note => note.Contains("registered checkout is missing", StringComparison.Ordinal));
        Assert.Equal(incomingHead, (await File.ReadAllTextAsync(mergeMetadata)).Trim());
        Assert.Equal(indexBeforeMove, await File.ReadAllBytesAsync(index));
        Assert.Equal(branch.Commit, Git(root, "rev-parse", "refs/heads/" + pending.Worktree.Branch).Trim());

        string StartCleanMerge(string checkout)
        {
            Git(checkout, "merge", "--no-commit", "--no-ff", incomingBranch);
            Assert.Empty(Git(checkout, "status", "--porcelain").Trim());
            return Path.GetFullPath(Git(checkout, "rev-parse", "--git-path", "MERGE_HEAD").Trim(), checkout);
        }
    }

    [GitFact]
    public async Task Integration_rechecks_reviewed_source_and_destination_and_leaves_divergent_heads_intact()
    {
        var (root, _, service, task, binding) = await ManagedTaskAsync();
        var source = binding.Worktree.Path;
        Commit(source, "reviewed task edit");
        var review = await service.ReviewAsync(task.Id, binding);
        Assert.True(review.CanIntegrate);
        Commit(source, "new task edit");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.IntegrateAsync(task.Id, binding, review));
        Assert.Equal(binding.DestinationCommit, Git(root, "rev-parse", "HEAD").Trim());

        Commit(root, "overlapping destination edit");
        var destinationHead = Git(root, "rev-parse", "HEAD").Trim();
        var taskHead = Git(source, "rev-parse", "HEAD").Trim();
        var divergent = await service.ReviewAsync(task.Id, binding);
        Assert.False(divergent.CanIntegrate);
        Assert.Contains("diverged", divergent.Summary);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.IntegrateAsync(task.Id, binding, review));
        Assert.Equal(destinationHead, Git(root, "rev-parse", "HEAD").Trim());
        Assert.Equal(taskHead, Git(source, "rev-parse", "HEAD").Trim());
        Assert.False((await service.RemoveAsync(task.Id, binding)).Removed);
    }

    private async Task<(string Root, WorkspaceSessionCatalog Catalog, TaskWorkspaceService Service, WorkspaceSessionInfo Task, TaskWorktreeBinding Binding)> ManagedTaskAsync()
    {
        var root = GitRepo("primary");
        var catalog = new WorkspaceSessionCatalog(Paths);
        var service = new TaskWorkspaceService(catalog, Paths);
        var choices = await TaskWorktrees.ListAsync(root);
        var task = await service.CreateAsync(choices, Assert.Single(choices.Branches), null, null, null, false);
        return (root, catalog, service, task, Assert.IsType<TaskWorktreeBinding>(task.TaskWorktree));
    }

    private string GitRepo(string name)
    {
        var root = Path.Combine(Tmp, name);
        Directory.CreateDirectory(root);
        TestGit.InitRepository(root);
        Commit(root, "baseline");
        return root;
    }

    private static void Commit(string root, string contents)
    {
        File.WriteAllText(Path.Combine(root, "change.txt"), contents + "\n");
        Git(root, "add", "--", "change.txt");
        Git(root, "commit", "-m", contents);
    }

    private static string Git(string root, params string[] arguments) => TestGit.RunChecked(root, arguments);
}
