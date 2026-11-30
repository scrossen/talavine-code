using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCore.Agent.AppControl;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.TaskControl;
using SwarmCore.Testing;

namespace SwarmCode.Hosting.Tests;

public sealed partial class TaskWorkspaceServiceTests
{
    [GitFact]
    public async Task Removing_a_linked_origin_keeps_a_published_managed_checkout_and_its_original_receipt_usable()
    {
        var main = GitRepo("main");
        var linked = Path.Combine(Tmp, "linked");
        Git(main, "worktree", "add", "-b", "linked", linked);
        var catalog = new WorkspaceSessionCatalog(Paths);
        var service = new TaskWorkspaceService(catalog, Paths);
        var preview = await service.PreviewCreationAsync(linked);
        var id = Guid.NewGuid();
        var choice = new TaskCreationSelection(preview.SourceId, preview.Destination, "worktree", preview.Branches.Single(b => b.Ref == "refs/heads/linked"));
        var saved = await service.CreateCheckedAsync(linked, id, choice);
        Git(main, "worktree", "remove", linked);
        var replay = await new TaskWorkspaceService(new(Paths), Paths).CreateCheckedAsync(linked, id, choice);
        Assert.Equal(saved.Id, replay.Id);
        Assert.NotNull(await new IdeCompanionTasks(catalog, Paths, _ => null).FindAsync(saved.WorkingRoot!, saved.Id, default));
    }

    [GitFact]
    public async Task Published_isolated_project_survives_removal_of_the_original_project_folder_and_fences_replaced_common_directory()
    {
        var root = GitRepo("parent");
        var source = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        File.WriteAllText(Path.Combine(source, "tracked.txt"), "source");
        Git(root, "add", "project");
        Git(root, "commit", "-m", "nested project");
        var catalog = new WorkspaceSessionCatalog(Paths);
        var service = new TaskWorkspaceService(catalog, Paths);
        var preview = await service.PreviewCreationAsync(source);
        var id = Guid.NewGuid();
        var selection = new TaskCreationSelection(preview.SourceId, preview.Destination, "worktree", Assert.Single(preview.Branches));
        var task = await service.CreateCheckedAsync(source, id, selection);
        Directory.Move(source, Path.Combine(root, "renamed"));
        var views = new IdeCompanionTasks(catalog, Paths, _ => null);
        Assert.NotNull(await views.FindAsync(task.WorkingRoot!, task.Id, default));
        Assert.Equal(task.Id, (await new TaskWorkspaceService(new(Paths), Paths).CreateCheckedAsync(source, id, selection)).Id);
        Assert.Equal("source", File.ReadAllText(Path.Combine(task.WorkingRoot!, "tracked.txt")));
        var discovery = Path.Combine(Tmp, "nested-discovery");
        await using var owners = new EditorTaskOwners(Paths, _ => SwarmCodeHostComposer.BuildConfiguration(Paths), discovery);
        await owners.OpenAsync((await views.FindAsync(task.WorkingRoot!, task.Id, default))!, owners.Find, default);
        Assert.True(owners.Find(task.Id)!.HasPublishedDesktopControl);
        Directory.CreateDirectory(source);
        Assert.Equal("staleChoice", (await Assert.ThrowsAsync<TaskCreationException>(() =>
            service.CreateCheckedAsync(source, Guid.NewGuid(), selection))).Code);
        Assert.Equal(task.Id, (await service.CreateCheckedAsync(source, id, selection)).Id);
        var common = task.TaskWorktree!.CommonGitDirectory;
        var moved = common + "-old";
        Directory.Move(common, moved);
        Directory.CreateDirectory(common);
        foreach (var dir in Directory.EnumerateDirectories(moved, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(common, Path.GetRelativePath(moved, dir)));
        foreach (var file in Directory.EnumerateFiles(moved, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(common, Path.GetRelativePath(moved, file)));
        Assert.Null(await views.FindAsync(task.WorkingRoot!, task.Id, default));
    }
    [GitFact]
    public async Task Independent_requests_publish_one_checked_task_preserve_dirty_files_and_retire_the_operation_on_delete()
    {
        var root = GitRepo("primary");
        var staged = Path.Combine(root, "change.txt");
        File.WriteAllText(staged, "index");
        Git(root, "add", "change.txt");
        File.WriteAllText(staged, "worktree");
        File.WriteAllText(Path.Combine(root, "user.txt"), "untracked");
        var before = Git(root, "status", "--porcelain");
        var catalog = new WorkspaceSessionCatalog(Paths);
        var first = new TaskWorkspaceService(catalog, Paths);
        var preview = await first.PreviewCreationAsync(root);
        var selection = new TaskCreationSelection(preview.SourceId, preview.Destination, "worktree", Assert.Single(preview.Branches));
        var op = Guid.NewGuid();
        var second = new TaskWorkspaceService(new(Paths), Paths);
        var results = await Task.WhenAll(first.CreateCheckedAsync(root, op, selection), second.CreateCheckedAsync(root, op, selection));
        Assert.All(results, task => Assert.Equal(op.ToString("N"), task.Id));
        var saved = Assert.Single(await catalog.ListAsync());
        Assert.Equal("baseline\n", File.ReadAllText(Path.Combine(saved.WorkingRoot!, "change.txt")).Replace("\r\n", "\n"));
        Assert.False(File.Exists(Path.Combine(saved.WorkingRoot!, "user.txt")));
        Assert.Equal(before, Git(root, "status", "--porcelain"));
        Assert.Equal("index", Git(root, "show", ":change.txt").TrimEnd());
        Assert.Equal("worktree", File.ReadAllText(staged));
        Assert.Equal("untracked", File.ReadAllText(Path.Combine(root, "user.txt")));
        await catalog.RenameAsync(saved.Id, "Renamed independently");
        Assert.Equal("Renamed independently", (await second.CreateCheckedAsync(root, op, selection)).Title);
        Assert.Equal("operationConflict", (await Assert.ThrowsAsync<TaskCreationException>(() =>
            second.CreateCheckedAsync(root, op, selection with { Mode = "local", Branch = null }))).Code);
        Assert.Single(Directory.EnumerateDirectories(Paths.WorktreesDirectory));
        await catalog.DeleteAsync(saved.Id);
        Assert.Equal("retired", (await Assert.ThrowsAsync<TaskCreationException>(() => second.CreateCheckedAsync(root, op, selection))).Code);
        Assert.Empty(await catalog.ListAsync());
    }

    [GitFact]
    public async Task Stale_branch_replaced_source_and_replaced_registered_checkout_cannot_be_published_or_replayed()
    {
        var root = GitRepo("source");
        var existing = Path.Combine(Tmp, "registered");
        Git(root, "worktree", "add", "-b", "second", existing);
        var catalog = new WorkspaceSessionCatalog(Paths);
        var service = new TaskWorkspaceService(catalog, Paths);
        var preview = await service.PreviewCreationAsync(root);
        var checkout = Assert.Single(preview.Checkouts);
        var borrow = new TaskCreationSelection(preview.SourceId, preview.Destination, "existing", Checkout: checkout);
        var saved = await service.CreateCheckedAsync(root, Guid.NewGuid(), borrow);
        Assert.Equal(existing, saved.WorkingRoot);
        var local = new TaskCreationSelection(preview.SourceId, preview.Destination, "local");
        Assert.Equal(root, (await service.CreateCheckedAsync(root, Guid.NewGuid(), local)).WorkingRoot);
        var branch = new TaskCreationSelection(preview.SourceId, preview.Destination, "worktree", preview.Branches.Single(b => b.Ref == checkout.Ref));
        Commit(existing, "moved");
        Assert.Equal("staleChoice", (await Assert.ThrowsAsync<TaskCreationException>(() => service.CreateCheckedAsync(root, Guid.NewGuid(), branch))).Code);
        Git(root, "worktree", "remove", existing);
        Git(root, "branch", "-f", "second", checkout.Commit);
        Git(root, "worktree", "add", existing, "second");
        Assert.Equal("staleChoice", (await Assert.ThrowsAsync<TaskCreationException>(() => service.CreateCheckedAsync(root, Guid.NewGuid(), borrow))).Code);
        await Assert.ThrowsAsync<TaskWorktreeUnavailableException>(() => service.CreateCheckedAsync(root, Guid.Parse(saved.Id), borrow));
        var original = Path.Combine(Tmp, "moved-source");
        Directory.Move(root, original);
        Git(Tmp, "clone", "--local", original, root);
        Assert.Equal("staleChoice", (await Assert.ThrowsAsync<TaskCreationException>(() => service.CreateCheckedAsync(root, Guid.NewGuid(), local))).Code);
        Assert.Equal(2, (await catalog.ObserveListAsync()).Count);
    }

    [GitFact]
    public async Task Interrupted_materialization_keeps_user_edits_and_reconciles_original_clean_plan_at_same_id()
    {
        var root = GitRepo("source");
        var catalog = new WorkspaceSessionCatalog(Paths);
        var service = new TaskWorkspaceService(catalog, Paths);
        var preview = await service.PreviewCreationAsync(root);
        var choices = await TaskWorktrees.ListAsync(preview.Workspace);
        var branch = Assert.Single(preview.Branches);
        var selection = new TaskCreationSelection(preview.SourceId, preview.Destination, "worktree", branch);
        var op = Guid.NewGuid();
        var id = op.ToString("N");
        var binding = (await TaskWorktrees.PrepareNewAsync(choices, branch, Paths.WorktreesDirectory, id)) with
            { CheckedSourceIdentity = TaskCreationIdentity.Capture(choices.ProjectPath, choices.Destination.Path, choices.CommonGitDirectory),
                CheckedProjectPath = preview.Workspace };
        var interrupted = new CheckedTaskPublication(selection.Fingerprint(preview.Workspace, TaskCreationIdentity.Capture(Paths.RootDirectory)), selection, _ => Task.FromResult(
            new CheckedTaskPlan(binding, async () =>
            {
                await TaskWorktrees.MaterializeAsync(choices, branch, binding);
                throw new IOException("simulated power loss before catalog publication");
            }, () => Task.CompletedTask)));
        await Assert.ThrowsAsync<IOException>(() => catalog.PublishCheckedTaskAsync(id, root, null, null, false, interrupted, default));
        var edit = Path.Combine(binding.Worktree.Path, "user.txt");
        File.WriteAllText(edit, "retain");
        var restarted = new TaskWorkspaceService(new(Paths), Paths);
        Assert.NotEmpty((await restarted.ReadChoicesAsync(root)).RetainedWorktrees);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.CreateCheckedAsync(root, op, selection));
        Assert.Equal("retain", File.ReadAllText(edit));
        Assert.Empty(await catalog.ObserveListAsync());
        File.Delete(edit);
        Assert.Equal(binding.Worktree.Path, (await restarted.CreateCheckedAsync(root, op, selection)).WorkingRoot);
        Assert.Single(await catalog.ObserveListAsync());
    }

    [GitFact]
    public async Task Companion_activation_failure_retries_same_task_and_publishes_exact_owner_without_sending()
    {
        var root = GitRepo("source");
        var catalog = new WorkspaceSessionCatalog(Paths);
        var discovery = Path.Combine(Tmp, "discovery");
        await using var owners = new EditorTaskOwners(Paths, _ => SwarmCodeHostComposer.BuildConfiguration(Paths), discovery);
        var tasks = new IdeCompanionTasks(catalog, Paths, owners.Find);
        var allowActivation = false;
        var creation = new IdeTaskCreation(catalog, Paths, tasks, (task, ct) => allowActivation
            ? owners.OpenAsync(task, owners.Find, ct) : throw new IOException("test interruption"));
        var preview = await creation.PreviewAsync(root, default);
        var selection = new TaskCreationSelection(preview.SourceId, preview.Destination, "local");
        var op = Guid.NewGuid();
        await using var companion = new IdeCompanionServer(tasks.ProfileId, tasks, NullLogger.Instance, discovery, creation: creation);
        Assert.True(await companion.StartAsync());
        var directory = new LoopbackDiscoveryDirectory(discovery);
        var endpoint = directory.Find(IdeCompanionServer.DiscoveryName)!;
        using var client = new HttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);
        var hello = await Post(new { version = 2, operation = "hello" });
        var host = hello["hostInstance"]!.GetValue<string>();
        object Command(string profile) => new { version = 2, operation = "task.create", hostInstance = host, profileId = profile,
            workspace = root, operationId = op, selection };
        var wrong = await Post(Command("wrong-profile"));
        Assert.False(wrong["ok"]!.GetValue<bool>());
        Assert.Empty(await catalog.ObserveListAsync());
        Assert.Equal("ownerUnavailable", (await Post(Command(tasks.ProfileId)))["code"]!.GetValue<string>());
        var saved = Assert.Single(await catalog.ObserveListAsync());
        allowActivation = true;
        var answer = await Post(Command(tasks.ProfileId));
        Assert.True(answer["ok"]!.GetValue<bool>(), answer.ToString());
        var returned = answer["task"]!;
        Assert.Equal(saved.Id, returned["id"]!.GetValue<string>());
        Assert.True(returned["isLive"]!.GetValue<bool>());
        Assert.Empty(owners.Find(saved.Id)!.Entries);
        var control = directory.Find(LocalTaskControlServer.DiscoveryKey(tasks.ProfileId, saved.Id));
        Assert.NotNull(control);
        Assert.Equal(returned.ToJsonString(), (await Post(Command(tasks.ProfileId)))["task"]!.ToJsonString());
        Assert.Single(await catalog.ObserveListAsync());
        async Task<JsonObject> Post(object value)
        {
            using var response = await client.PostAsJsonAsync(endpoint.Url, value);
            return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        }
    }
}
