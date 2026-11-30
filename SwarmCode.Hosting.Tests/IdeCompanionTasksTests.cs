using SwarmCore.Coding.Agents;
using SwarmCore.Testing;

namespace SwarmCode.Hosting.Tests;

public sealed class IdeCompanionTasksTests : TempDirTest
{
    [Fact]
    public async Task A_passive_editor_uses_the_effective_checkout_without_restoring_a_saved_job()
    {
        var main = Directory.CreateDirectory(Path.Combine(Tmp, "main")).FullName;
        var separate = Directory.CreateDirectory(Path.Combine(Tmp, "worktree")).FullName;
        var sessions = new WorkspaceSessionCatalog(Paths);
        var foreground = await sessions.CreateAsync(main, "Main task");
        var task = await sessions.CreateAsync(main, "Separate task", workingRoot: separate);
        var jobs = new FileConversationJobStore(Paths);
        var saved = new ConversationJob { State = "Running", Request = "private prompt", UpdatedUtc = DateTime.UtcNow };
        jobs.Save(task.Id, saved);
        var companion = new IdeCompanionTasks(sessions, Paths, _ => null);
        Assert.Equal(foreground.Id, Assert.Single(await companion.ListAsync(main, default)).Id);
        Assert.Null(await companion.FindAsync(main, task.Id, default));
        var match = Assert.Single(await companion.ListAsync(separate, default));
        Assert.Equal(task.Id, match.Id);
        Assert.False(match.IsLive);
        Assert.Equal("Last saved while running", match.State);
        Assert.DoesNotContain("private prompt", System.Text.Json.JsonSerializer.Serialize(match));
        var unchanged = jobs.Load(task.Id);
        Assert.Equal(saved.State, unchanged?.State);
        Assert.Equal(saved.UpdatedUtc, unchanged?.UpdatedUtc);

        await sessions.DeleteAsync(task.Id);
        Assert.Null(await companion.FindAsync(separate, task.Id, default));
        Assert.Empty(await companion.ListAsync(separate, default));
    }

    [GitFact]
    public async Task A_managed_worktree_is_attachable_under_profile_data_until_its_binding_is_repurposed()
    {
        var main = Directory.CreateDirectory(Path.Combine(Tmp, "main")).FullName;
        TestGit.RunChecked(main, "init");
        await File.WriteAllTextAsync(Path.Combine(main, "fixture.txt"), "base");
        TestGit.RunChecked(main, "add", "fixture.txt");
        TestGit.RunChecked(main, "-c", "user.name=Editor Fixture", "-c", "user.email=editor@example.invalid", "commit", "-m", "Base");
        var sessions = new WorkspaceSessionCatalog(Paths);
        var worktrees = new TaskWorkspaceService(sessions, Paths);
        var choices = await worktrees.ReadChoicesAsync(main);
        var task = await worktrees.CreateAsync(choices, Assert.Single(choices.Branches), null, null, null, false);
        var binding = Assert.IsType<TaskWorktreeBinding>(task.TaskWorktree);
        Assert.Equal(TaskWorktreeOwnership.Managed, binding.Ownership);
        var root = binding.Worktree.WorkingRoot;
        var companion = new IdeCompanionTasks(sessions, Paths, _ => null);
        Assert.Equal(task.Id, Assert.Single(await companion.ListAsync(root, default)).Id);
        Assert.Null(await companion.FindAsync(main, task.Id, default));
        Assert.NotNull(await companion.FindAsync(root, task.Id, default));

        TestGit.RunChecked(root, "switch", "-c", "repurposed");
        Assert.Null(await companion.FindAsync(root, task.Id, default));
        Assert.Empty(await companion.ListAsync(root, default));
    }
}
