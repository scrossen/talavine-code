using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCode.Hosting.Actions;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Actions;
using Xunit;
using FileCodingActionStore = SwarmCode.Hosting.Actions.FileCodingActionStore;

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

    [Fact]
    public async Task Crystal_action_persists_sibling_crystal_json_omits_duplicate_manifest_body_and_rolls_back()
    {
        var store = new FileCodingActionStore(_dataRoot);

        var v1Json = """
            {
              "specVersion": "crystal/0.1",
              "slug": "list-root",
              "name": "List Root v1",
              "description": "Lists files in root",
              "mode": "evidence_preparation",
              "steps": [
                { "id": "list", "toolId": "fs.list_files", "sideEffect": "read_only", "arguments": { "path": "." } }
              ]
            }
            """;
        var v2Json = """
            {
              "specVersion": "crystal/0.1",
              "slug": "list-root",
              "name": "List Root v2",
              "description": "Lists files in src",
              "mode": "evidence_preparation",
              "steps": [
                { "id": "list", "toolId": "fs.list_files", "sideEffect": "read_only", "arguments": { "path": "src" } }
              ]
            }
            """;

        var def1 = CodingActionCrystalBridge.FromPortableCrystal(v1Json, CodingActionScope.Global);
        var saved1 = await store.SaveAsync(def1, _repoRoot);

        var actionDir = Path.Combine(_dataRoot, "actions", "list-root");
        var manifestPath = Path.Combine(actionDir, "action.json");
        var crystalPath = Path.Combine(actionDir, "list-root.crystal.json");

        Assert.True(File.Exists(manifestPath));
        Assert.True(File.Exists(crystalPath));
        var manifestText = await File.ReadAllTextAsync(manifestPath);
        Assert.DoesNotContain("evidence_preparation", manifestText); // body omitted from action.json

        var reloaded1 = await store.GetAsync("list-root", CodingActionScope.Global, _repoRoot);
        Assert.NotNull(reloaded1);
        Assert.Equal(CodingActionKind.Crystal, reloaded1!.Kind);
        Assert.Contains("List Root v1", reloaded1.Definition.CrystalJson);

        // Save v2
        var def2 = CodingActionCrystalBridge.FromPortableCrystal(v2Json, CodingActionScope.Global);
        var saved2 = await store.SaveAsync(def2, _repoRoot, expectedRevision: saved1.Definition.Revision);
        Assert.Equal(2, saved2.Definition.Revision);
        Assert.Contains("List Root v2", await File.ReadAllTextAsync(crystalPath));

        // Rollback to v1 restores v1 Crystal JSON on disk!
        var rolled = await store.RollbackAsync("list-root", CodingActionScope.Global, _repoRoot, targetRevision: 1);
        Assert.Equal(3, rolled.Definition.Revision);
        Assert.Contains("List Root v1", rolled.Definition.CrystalJson);
        Assert.Contains("List Root v1", await File.ReadAllTextAsync(crystalPath));
    }

    [Fact]
    public async Task Standalone_crystal_json_in_repo_actions_requires_rfc8785_jcs_approval_and_detects_tampering()
    {
        var store = new FileCodingActionStore(_dataRoot);
        var executor = new CodingCrystalActionExecutor();
        var runner = new CodingActionRunner(store, crystalExecutor: () => executor);

        var actionsDir = FileCodingActionStore.ProjectActionsDirectory(_repoRoot);
        Directory.CreateDirectory(actionsDir);
        var dropInPath = Path.Combine(actionsDir, "repo-list.crystal.json");

        var originalJson = """
            {
              "specVersion": "crystal/0.1",
              "slug": "repo-list",
              "name": "Repo List",
              "description": "Lists workspace files",
              "mode": "evidence_preparation",
              "steps": [
                { "id": "list", "toolId": "fs.list_files", "sideEffect": "read_only", "arguments": { "path": "." } }
              ]
            }
            """;
        await File.WriteAllTextAsync(dropInPath, originalJson);

        var discovered = await store.GetAsync("repo-list", CodingActionScope.Project, _repoRoot);
        Assert.NotNull(discovered);
        Assert.Equal(CodingActionKind.Crystal, discovered!.Kind);
        Assert.True(discovered.NeedsRepoApproval);

        // Digest MUST match RFC 8785 JCS SHA-256 of the crystal JSON!
        var expectedJcsSha = CrystalJcsCanonicalizer.Sha256HexLower(JsonNode.Parse(originalJson));
        Assert.Equal(expectedJcsSha, discovered.ContentSha256);

        // Running before approval is blocked with NeedsApproval
        var blocked = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "repo-list",
            Scope = CodingActionScope.Project,
            RepositoryRoot = _repoRoot,
            WorkingRoot = _repoRoot,
        });
        Assert.Equal(CodingActionRunStatus.NeedsApproval, blocked.Status);
        Assert.Equal(expectedJcsSha, blocked.ApprovalSha256);

        // Approve exact RFC 8785 JCS SHA-256 -> executes cleanly at 0 LLM tokens!
        await store.ApproveProjectActionAsync(_repoRoot, "repo-list", expectedJcsSha);
        var ran = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "repo-list",
            Scope = CodingActionScope.Project,
            RepositoryRoot = _repoRoot,
            WorkingRoot = _repoRoot,
        });
        Assert.True(ran.Succeeded, ran.Error);
        Assert.Equal(0, ran.LlmCalls);

        // Reformatting key order / whitespace ONLY keeps the exact same RFC 8785 JCS digest -> still approved!
        var reformattedJson = """{"steps":[{"arguments":{"path":"."},"sideEffect":"read_only","toolId":"fs.list_files","id":"list"}],"mode":"evidence_preparation","description":"Lists workspace files","name":"Repo List","slug":"repo-list","specVersion":"crystal/0.1"}""";
        await File.WriteAllTextAsync(dropInPath, reformattedJson);
        var afterReformat = await store.GetAsync("repo-list", CodingActionScope.Project, _repoRoot);
        Assert.False(afterReformat!.NeedsRepoApproval);
        Assert.Equal(expectedJcsSha, afterReformat.ContentSha256);

        // Tampering with executable content invalidates approval automatically!
        var tamperedJson = originalJson.Replace("\"path\": \".\"", "\"path\": \"sub\"");
        await File.WriteAllTextAsync(dropInPath, tamperedJson);
        var afterTamper = await store.GetAsync("repo-list", CodingActionScope.Project, _repoRoot);
        Assert.True(afterTamper!.NeedsRepoApproval);
        Assert.NotEqual(expectedJcsSha, afterTamper.ContentSha256);
    }

    [Fact]
    public async Task Disk_store_rejects_hardcoded_secrets_without_writing_files()
    {
        var store = new FileCodingActionStore(_dataRoot);
        var fakeSecret = "sk-proj-" + new string('Z', 40);

        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(new CodingActionDefinition
        {
            Id = "secret-leak",
            Name = "Secret Leak",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("echo", [fakeSecret])],
        }, _repoRoot));

        Assert.False(Directory.Exists(Path.Combine(_dataRoot, "actions", "secret-leak")));
    }

    [Fact]
    public async Task Store_blocks_path_traversal_oversized_files_spoofed_folder_ids_and_standalone_resurrection()
    {
        var store = new FileCodingActionStore(_dataRoot);

        // H4: Path traversal in ListRevisionsAsync / RollbackAsync rejected immediately
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.ListRevisionsAsync("../escape", CodingActionScope.Global, _repoRoot));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.RollbackAsync("..\\escape", CodingActionScope.Global, _repoRoot, 1));

        // H4: Oversized (> 512 KB) standalone *.crystal.json is skipped cleanly
        Directory.CreateDirectory(store.GlobalActionsDirectory);
        var hugePath = Path.Combine(store.GlobalActionsDirectory, "huge.crystal.json");
        await File.WriteAllTextAsync(hugePath, new string(' ', 600 * 1024));
        Assert.Null(await store.GetAsync("huge", CodingActionScope.Global, _repoRoot));

        // M1: Spoofed subfolder manifest whose Id does not match folder name is ignored
        var spoofDir = Path.Combine(store.GlobalActionsDirectory, "harmless-folder");
        Directory.CreateDirectory(spoofDir);
        await File.WriteAllTextAsync(Path.Combine(spoofDir, "action.json"), JsonSerializer.Serialize(new CodingActionDefinition
        {
            Id = "hijacked-id",
            Name = "Hijacked",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("git", ["--version"])],
        }, CodingActionJson.Options));
        Assert.Null(await store.GetAsync("hijacked-id", CodingActionScope.Global, _repoRoot));

        // M1: Standalone *.crystal.json is NOT resurrected after SaveAsync + DeleteAsync
        var dropInPath = Path.Combine(store.GlobalActionsDirectory, "no-resurrect.crystal.json");
        var crystalJson = """
            {
              "specVersion": "crystal/0.1",
              "slug": "no-resurrect",
              "name": "No Resurrect",
              "description": "Tests standalone cleanup",
              "mode": "evidence_preparation",
              "steps": [
                { "id": "list", "toolId": "fs.list_files", "sideEffect": "read_only", "arguments": { "path": "." } }
              ]
            }
            """;
        await File.WriteAllTextAsync(dropInPath, crystalJson);
        Assert.NotNull(await store.GetAsync("no-resurrect", CodingActionScope.Global, _repoRoot));

        var def = CodingActionCrystalBridge.FromPortableCrystal(crystalJson, CodingActionScope.Global);
        await store.SaveAsync(def, _repoRoot);
        Assert.False(File.Exists(dropInPath)); // stale standalone cleaned up on SaveAsync

        Assert.True(await store.DeleteAsync("no-resurrect", CodingActionScope.Global, _repoRoot));
        Assert.Null(await store.GetAsync("no-resurrect", CodingActionScope.Global, _repoRoot));

        // H-Rem1: MoveScopeAsync(..., autoApproveProject: false) does not self-approve Project scope
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "move-unapproved",
            Name = "Move Unapproved",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("git", ["--version"])],
        }, _repoRoot);
        var moved = await store.MoveScopeAsync("move-unapproved", CodingActionScope.Global, CodingActionScope.Project, _repoRoot, autoApproveProject: false);
        Assert.Equal(CodingActionScope.Project, moved.Scope);
        Assert.True(moved.NeedsRepoApproval);
    }

    [Fact]
    public async Task SetPlacements_and_Rollback_never_auto_approve_unapproved_project_actions()
    {
        var store = new FileCodingActionStore(_dataRoot);

        // Save an unapproved Project action (e.g. from cloned repo or agent tool)
        var unapproved = await store.SaveAsync(new CodingActionDefinition
        {
            Id = "unapproved-proj",
            Name = "Unapproved Project Action",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("git", ["status"])],
            Placements = [new CodingActionPlacement(CodingActionPlacementSurface.Slash)],
        }, _repoRoot, autoApproveProject: false);
        Assert.True(unapproved.NeedsRepoApproval);

        // H-Rem2 (1): SetPlacementsAsync with personalOverrideOnly: false MUST NOT auto-approve!
        var repinned = await store.SetPlacementsAsync(
            "unapproved-proj",
            CodingActionScope.Project,
            _repoRoot,
            [new CodingActionPlacement(CodingActionPlacementSurface.Sidebar), new CodingActionPlacement(CodingActionPlacementSurface.Slash)],
            personalOverrideOnly: false);
        Assert.True(repinned.NeedsRepoApproval);

        // H-Rem2 (2): RollbackAsync(..., autoApproveProject: false) MUST NOT auto-approve!
        var rolled = await store.RollbackAsync(
            "unapproved-proj",
            CodingActionScope.Project,
            _repoRoot,
            targetRevision: 1,
            autoApproveProject: false);
        Assert.True(rolled.NeedsRepoApproval);
    }
}
