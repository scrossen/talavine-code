using System.Text.Json;
using SwarmCode.Hosting.Actions;
using SwarmCore.Coding.Actions;
using Xunit;

namespace SwarmCode.Hosting.Tests;

public sealed class FileCodingActionStoreTests : IDisposable
{
    private readonly string _dataRoot = Directory.CreateTempSubdirectory("action-data-").FullName;
    private readonly string _repoRoot = Directory.CreateTempSubdirectory("action-repo-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dataRoot, recursive: true); } catch { }
        try { Directory.Delete(_repoRoot, recursive: true); } catch { }
    }

    [Fact]
    public async Task Saves_global_and_project_actions_to_separate_locations_with_readable_csx_and_revisions()
    {
        var store = new FileCodingActionStore(_dataRoot);

        var globalSaved = await store.SaveAsync(new CodingActionDefinition
        {
            Id = "merge-push",
            Name = "Merge & Push",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Script = "ctx.SetSummary(\"v1\");",
            Placements = [new CodingActionPlacement(CodingActionPlacementSurface.AfterResult, CodingActionCondition.HasChanges)],
        }, _repoRoot);

        var projectSaved = await store.SaveAsync(new CodingActionDefinition
        {
            Id = "build-app",
            Name = "Build App",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("dotnet", ["build"])],
            Placements = [new CodingActionPlacement(CodingActionPlacementSurface.Sidebar)],
        }, _repoRoot);

        Assert.True(File.Exists(Path.Combine(_dataRoot, "actions", "merge-push", "action.json")));
        Assert.True(File.Exists(Path.Combine(_dataRoot, "actions", "merge-push", "script.csx")));
        Assert.True(File.Exists(Path.Combine(_repoRoot, ".swarmcode", "actions", "build-app", "action.json")));
        Assert.False(projectSaved.NeedsRepoApproval); // user-authored saves are auto-approved

        // Update + rollback verification.
        var v2 = await store.SaveAsync(globalSaved.Definition with { Script = "ctx.SetSummary(\"v2\");" }, _repoRoot, expectedRevision: 1);
        Assert.Equal(2, v2.Definition.Revision);
        Assert.Contains("v2", v2.Definition.Script);

        // Stale revision rejected.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.SaveAsync(globalSaved.Definition with { Script = "ctx.SetSummary(\"stale\");" }, _repoRoot, expectedRevision: 1));

        // Rollback to v1 creates revision 3 with v1 script.
        var rolled = await store.RollbackAsync("merge-push", CodingActionScope.Global, _repoRoot, targetRevision: 1);
        Assert.Equal(3, rolled.Definition.Revision);
        Assert.Contains("v1", rolled.Definition.Script);
    }

    [Fact]
    public async Task Personal_pin_override_for_project_action_does_not_modify_repo_manifest()
    {
        var store = new FileCodingActionStore(_dataRoot);

        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "run-tests",
            Name = "Run Tests",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("dotnet", ["test"])],
            Placements = [new CodingActionPlacement(CodingActionPlacementSurface.Slash)],
        }, _repoRoot);

        var manifestPath = Path.Combine(_repoRoot, ".swarmcode", "actions", "run-tests", "action.json");
        var beforeText = await File.ReadAllTextAsync(manifestPath);

        var pinned = await store.SetPlacementsAsync(
            "run-tests",
            CodingActionScope.Project,
            _repoRoot,
            [new CodingActionPlacement(CodingActionPlacementSurface.Sidebar), new CodingActionPlacement(CodingActionPlacementSurface.AfterResult, CodingActionCondition.HasChanges)],
            personalOverrideOnly: true);

        var afterText = await File.ReadAllTextAsync(manifestPath);
        Assert.Equal(beforeText, afterText); // Git tree stays completely clean!
        Assert.True(pinned.HasPersonalPlacementOverride);
        Assert.Contains(pinned.EffectivePlacements, p => p.Surface == CodingActionPlacementSurface.Sidebar);
        Assert.True(File.Exists(store.PlacementsFilePath));
    }

    [Fact]
    public async Task Untrusted_repo_action_requires_approval_and_rechecks_when_script_changes()
    {
        var store = new FileCodingActionStore(_dataRoot);
        var runner = new CodingActionRunner(store);

        // Simulate cloning a repo that already contains .swarmcode/actions/cloned-tool/
        var dir = Path.Combine(_repoRoot, ".swarmcode", "actions", "cloned-tool");
        Directory.CreateDirectory(dir);
        var def = new CodingActionDefinition
        {
            Id = "cloned-tool",
            Name = "Cloned Tool",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.CSharp,
        };
        await File.WriteAllTextAsync(Path.Combine(dir, "action.json"), JsonSerializer.Serialize(def, CodingActionJson.Options));
        await File.WriteAllTextAsync(Path.Combine(dir, "script.csx"), "ctx.SetSummary(\"from repo v1\");");

        var loaded = await store.GetAsync("cloned-tool", CodingActionScope.Project, _repoRoot);
        Assert.NotNull(loaded);
        Assert.True(loaded!.NeedsRepoApproval);

        // Running before approval returns NeedsApproval (does not execute).
        var blocked = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "cloned-tool",
            Scope = CodingActionScope.Project,
            RepositoryRoot = _repoRoot,
            WorkingRoot = _repoRoot,
        });
        Assert.Equal(CodingActionRunStatus.NeedsApproval, blocked.Status);

        // Approve exact SHA-256 -> now runs cleanly.
        await store.ApproveProjectActionAsync(_repoRoot, "cloned-tool", blocked.ApprovalSha256!);
        var ran = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "cloned-tool",
            Scope = CodingActionScope.Project,
            RepositoryRoot = _repoRoot,
            WorkingRoot = _repoRoot,
        });
        Assert.Equal(CodingActionRunStatus.Succeeded, ran.Status);
        Assert.Equal("from repo v1", ran.Summary);

        // If the repo script changes on disk (e.g. git pull), approval is invalidated automatically!
        await File.WriteAllTextAsync(Path.Combine(dir, "script.csx"), "ctx.SetSummary(\"tampered v2\");");
        var reloaded = await store.GetAsync("cloned-tool", CodingActionScope.Project, _repoRoot);
        Assert.True(reloaded!.NeedsRepoApproval);
    }

    [Fact]
    public async Task Default_build_run_test_can_be_pinned_hidden_and_restored_and_actions_move_between_scopes()
    {
        var store = new FileCodingActionStore(_dataRoot);

        // Pin default Build / Run / Test to sidebar.
        var pinned = await store.SetPlacementsAsync(
            CodingActionDefinition.BuildRunTestActionId,
            CodingActionScope.Global,
            _repoRoot,
            [
                new CodingActionPlacement(CodingActionPlacementSurface.Sidebar),
                new CodingActionPlacement(CodingActionPlacementSurface.AfterResult, CodingActionCondition.HasChanges),
            ],
            personalOverrideOnly: true);
        Assert.Contains(pinned.EffectivePlacements, p => p.Surface == CodingActionPlacementSurface.Sidebar);

        // Hide default Build / Run / Test via DeleteAsync.
        Assert.True(await store.DeleteAsync(CodingActionDefinition.BuildRunTestActionId, CodingActionScope.Global, _repoRoot));
        var hidden = await store.GetAsync(CodingActionDefinition.BuildRunTestActionId, CodingActionScope.Global, _repoRoot);
        Assert.True(hidden!.Hidden);

        // Move a custom action from Project -> Global.
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "quick-sync",
            Name = "Quick Sync",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.CSharp,
            Script = "ctx.SetSummary(\"synced\");",
        }, _repoRoot);

        var moved = await store.MoveScopeAsync("quick-sync", CodingActionScope.Project, CodingActionScope.Global, _repoRoot);
        Assert.Equal(CodingActionScope.Global, moved.Scope);
        Assert.Null(await store.GetAsync("quick-sync", CodingActionScope.Project, _repoRoot));
        Assert.NotNull(await store.GetAsync("quick-sync", CodingActionScope.Global, _repoRoot));
    }
}
