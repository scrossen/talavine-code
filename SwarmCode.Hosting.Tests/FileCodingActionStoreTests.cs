using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCode.Hosting.Actions;
using SwarmCode.Hosting.Crystals;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Actions;
using SwarmCore.Coding.Crystals;
using Xunit;
using FileCodingActionStore = SwarmCode.Hosting.Actions.FileCodingActionStore;

namespace SwarmCode.Hosting.Tests;

public sealed class FileCodingActionStoreTests : IDisposable
{
    private readonly string _dataRoot = Directory.CreateTempSubdirectory("crystal-data-").FullName;
    private readonly string _repoRoot = Directory.CreateTempSubdirectory("crystal-repo-").FullName;
    private readonly string _portableGlobalRoot = Directory.CreateTempSubdirectory("crystal-portable-global-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dataRoot, recursive: true); } catch { }
        try { Directory.Delete(_repoRoot, recursive: true); } catch { }
        try { Directory.Delete(_portableGlobalRoot, recursive: true); } catch { }
    }

    private FileCodingActionStore CreateStore(string? portableGlobalDir = "")
        => new(_dataRoot, portableGlobalCrystalsDirectory: portableGlobalDir);

    [Fact]
    public async Task Saves_global_and_project_crystals_to_separate_locations_with_readable_csx_and_external_revisions()
    {
        var store = CreateStore();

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

        Assert.True(File.Exists(Path.Combine(_dataRoot, "crystals", "merge-push", "crystal.json")));
        Assert.True(File.Exists(Path.Combine(_dataRoot, "crystals", "merge-push", "script.csx")));
        Assert.True(File.Exists(Path.Combine(_repoRoot, ".crystals", "build-app", "crystal.json")));
        Assert.False(Directory.Exists(Path.Combine(_repoRoot, ".crystals", "build-app", "revisions"))); // revisions never stored in repo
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
    public async Task Personal_pin_override_for_project_crystal_does_not_modify_repo_file()
    {
        var store = CreateStore();

        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "run-tests",
            Name = "Run Tests",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("dotnet", ["test"])],
            Placements = [new CodingActionPlacement(CodingActionPlacementSurface.Slash)],
        }, _repoRoot);

        var manifestPath = Path.Combine(_repoRoot, ".crystals", "run-tests", "crystal.json");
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
    public async Task Untrusted_repo_crystal_requires_approval_and_rechecks_when_script_changes()
    {
        var store = CreateStore();
        var runner = new CodingActionRunner(store);

        // Simulate cloning a repo that already contains .crystals/cloned-tool/
        var dir = Path.Combine(_repoRoot, ".crystals", "cloned-tool");
        Directory.CreateDirectory(dir);
        var def = new CodingActionDefinition
        {
            Id = "cloned-tool",
            Name = "Cloned Tool",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.CSharp,
        };
        await File.WriteAllTextAsync(Path.Combine(dir, "crystal.json"), JsonSerializer.Serialize(def, CodingActionJson.Options));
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
            IsUserInitiated = true,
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
            IsUserInitiated = true,
        });
        Assert.Equal(CodingActionRunStatus.Succeeded, ran.Status);
        Assert.Equal("from repo v1", ran.Summary);

        // If the repo script changes on disk (e.g. git pull), approval is invalidated automatically!
        await File.WriteAllTextAsync(Path.Combine(dir, "script.csx"), "ctx.SetSummary(\"tampered v2\");");
        var reloaded = await store.GetAsync("cloned-tool", CodingActionScope.Project, _repoRoot);
        Assert.True(reloaded!.NeedsRepoApproval);
    }

    [Fact]
    public async Task Default_build_run_test_can_be_pinned_hidden_and_restored_and_crystals_move_between_scopes()
    {
        var store = CreateStore();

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

        // Move a custom Crystal from Project -> Global.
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
    public async Task Portable_crystal_persists_as_crystal_json_with_external_revisions_and_rolls_back()
    {
        var store = CreateStore();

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

        var def1 = CodingActionCrystalBridge.FromPortableCrystal(v1Json, CodingActionScope.Project);
        var saved1 = await store.SaveAsync(def1, _repoRoot);

        // Project Kind=Crystal saves directly to <repo>/.crystals/<slug>.crystal.json with zero host state inside repo.
        var crystalPath = Path.Combine(_repoRoot, ".crystals", "list-root.crystal.json");
        Assert.True(File.Exists(crystalPath));
        Assert.False(File.Exists(Path.Combine(_repoRoot, ".crystals", "list-root", "crystal.json")));
        Assert.False(File.Exists(Path.Combine(_repoRoot, ".crystals", "workflow-crystal-approvals.json")));
        Assert.False(Directory.Exists(Path.Combine(_repoRoot, ".crystals", "revisions")));

        var reloaded1 = await store.GetAsync("list-root", CodingActionScope.Project, _repoRoot);
        Assert.NotNull(reloaded1);
        Assert.Equal(CodingActionKind.Crystal, reloaded1!.Kind);
        Assert.Contains("List Root v1", reloaded1.Definition.CrystalJson);

        // Save v2
        var def2 = CodingActionCrystalBridge.FromPortableCrystal(v2Json, CodingActionScope.Project);
        var saved2 = await store.SaveAsync(def2, _repoRoot, expectedRevision: saved1.Definition.Revision);
        Assert.Equal(2, saved2.Definition.Revision);
        Assert.Contains("List Root v2", await File.ReadAllTextAsync(crystalPath));

        // Rollback to v1 restores v1 Crystal JSON on disk!
        var rolled = await store.RollbackAsync("list-root", CodingActionScope.Project, _repoRoot, targetRevision: 1);
        Assert.Equal(3, rolled.Definition.Revision);
        Assert.Contains("List Root v1", rolled.Definition.CrystalJson);
        Assert.Contains("List Root v1", await File.ReadAllTextAsync(crystalPath));
    }

    [Fact]
    public async Task Standalone_crystal_json_in_repo_crystals_requires_rfc8785_jcs_approval_and_detects_tampering()
    {
        var store = CreateStore();
        var executor = new CodingCrystalActionExecutor();
        var runner = new CodingActionRunner(store, crystalExecutor: () => executor);

        var crystalsDir = FileCodingActionStore.ProjectCrystalsDirectory(_repoRoot);
        Directory.CreateDirectory(crystalsDir);
        var dropInPath = Path.Combine(crystalsDir, "repo-list.crystal.json");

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
            IsUserInitiated = true,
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
            IsUserInitiated = true,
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
    public async Task Bundle_crystal_with_sibling_skill_and_portable_global_discovery_invalidate_approval_on_skill_edit()
    {
        var store = CreateStore(_portableGlobalRoot);
        var executor = new CodingCrystalActionExecutor();
        var runner = new CodingActionRunner(store, crystalExecutor: () => executor);

        // 1. Portable global crystal in ~/.agent-crystals/crystals/<slug>.crystal.json
        var globalJson = """
            {
              "specVersion": "crystal/0.1",
              "slug": "quote-global",
              "name": "Quote Global",
              "description": "Cross-repo quoting crystal",
              "mode": "evidence_preparation",
              "steps": [
                { "id": "list", "toolId": "fs.list_files", "sideEffect": "read_only", "arguments": { "path": "." } }
              ],
              "x-synthesis": { "instructions": "Draft a clear quote." }
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(_portableGlobalRoot, "quote-global.crystal.json"), globalJson);

        var loadedGlobal = await store.GetAsync("quote-global", CodingActionScope.Global, _repoRoot);
        Assert.NotNull(loadedGlobal);
        Assert.Equal(CodingActionScope.Global, loadedGlobal!.Scope);
        Assert.False(loadedGlobal.NeedsRepoApproval);

        // 2. Project bundle crystal in .crystals/<slug>/<slug>.crystal.json + sibling SKILL.md
        var bundleDir = Path.Combine(_repoRoot, ".crystals", "repo-bundle");
        Directory.CreateDirectory(bundleDir);
        var bundleJson = """
            {
              "specVersion": "crystal/0.1",
              "slug": "repo-bundle",
              "name": "Repo Bundle",
              "description": "Reads repo files with SKILL guidance",
              "mode": "evidence_preparation",
              "steps": [
                { "id": "list", "toolId": "fs.list_files", "sideEffect": "read_only", "arguments": { "path": "." } }
              ]
            }
            """;
        var bundleFile = Path.Combine(bundleDir, "repo-bundle.crystal.json");
        var skillFile = Path.Combine(bundleDir, "SKILL.md");
        await File.WriteAllTextAsync(bundleFile, bundleJson);
        await File.WriteAllTextAsync(skillFile, "Original synthesis instructions v1.");

        var bundle = await store.GetAsync("repo-bundle", CodingActionScope.Project, _repoRoot);
        Assert.NotNull(bundle);
        Assert.True(bundle!.NeedsRepoApproval);

        // Blocked run surfaces synthesis preview in ApprovalSummary before approval!
        var blocked = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "repo-bundle",
            Scope = CodingActionScope.Project,
            RepositoryRoot = _repoRoot,
            WorkingRoot = _repoRoot,
            IsUserInitiated = true,
        });
        Assert.Equal(CodingActionRunStatus.NeedsApproval, blocked.Status);
        Assert.NotNull(blocked.ApprovalSummary);
        Assert.Contains("read_only", blocked.ApprovalSummary!.SideEffects);
        Assert.Contains("Original synthesis instructions v1.", blocked.ApprovalSummary.SynthesisPreview);

        // Approve exact combined SHA-256 -> executes and returns synthesis guidance!
        await store.ApproveProjectActionAsync(_repoRoot, "repo-bundle", blocked.ApprovalSha256!);
        var ran = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "repo-bundle",
            Scope = CodingActionScope.Project,
            RepositoryRoot = _repoRoot,
            WorkingRoot = _repoRoot,
            IsUserInitiated = true,
        });
        Assert.True(ran.Succeeded, ran.Error);
        Assert.Equal(CrystalMode.EvidencePreparation, ran.CrystalMode);
        Assert.Contains("Original synthesis instructions v1.", ran.SynthesisGuidance?.SkillContent);

        // Editing sibling SKILL.md alone MUST invalidate prior approval!
        await File.WriteAllTextAsync(skillFile, "Modified synthesis instructions v2.");
        var afterSkillEdit = await store.GetAsync("repo-bundle", CodingActionScope.Project, _repoRoot);
        Assert.True(afterSkillEdit!.NeedsRepoApproval);
        Assert.NotEqual(bundle.ContentSha256, afterSkillEdit.ContentSha256);
    }

    [Fact]
    public async Task Workflow_crystals_and_markdown_doc_crystals_coexist_safely_in_crystals_directory()
    {
        var workflowStore = CreateStore();
        var mdStore = new FileMarkdownCrystalStore(_dataRoot);

        // Save a Doc / Knowledge Crystal (markdown-crystal/0.2) into .crystals/
        await File.WriteAllTextAsync(Path.Combine(_repoRoot, "README.md"), "# Sample\n\n- Keep things clean.\n");
        var mdDoc = MarkdownCrystalCompiler.CompileFile(_repoRoot, "README.md");
        Assert.Equal("markdown-crystal/0.2", mdDoc.Crystal);
        await mdStore.SaveAsync(_repoRoot, mdDoc);

        // Save a portable workflow Crystal (crystal/0.1) into .crystals/
        var wfJson = """
            {
              "specVersion": "crystal/0.1",
              "slug": "verify-build",
              "name": "Verify Build",
              "description": "Runs git version",
              "mode": "verified_completion",
              "steps": [
                { "id": "git", "toolId": "shell.exec", "sideEffect": "exec", "arguments": { "fileName": "git", "argumentList": ["--version"] } }
              ]
            }
            """;
        var wfDef = CodingActionCrystalBridge.FromPortableCrystal(wfJson, CodingActionScope.Project);
        await workflowStore.SaveAsync(wfDef, _repoRoot);

        // Neither store misparses the other's files!
        var mdList = await mdStore.ListAsync(_repoRoot);
        Assert.Single(mdList, m => m.Name == "readme");
        Assert.DoesNotContain(mdList, m => m.Name == "verify-build");

        var wfList = await workflowStore.ListAsync(_repoRoot);
        Assert.Contains(wfList, w => w.Id == "verify-build" && w.Scope == CodingActionScope.Project);
        Assert.DoesNotContain(wfList, w => w.Id == "readme");

        // Deleting in one store must never delete the other's file!
        Assert.False(await mdStore.DeleteAsync(_repoRoot, "verify-build"));
        Assert.True(File.Exists(Path.Combine(_repoRoot, ".crystals", "verify-build.crystal.json")));

        Assert.False(await workflowStore.DeleteAsync("readme", CodingActionScope.Project, _repoRoot));
        Assert.True(File.Exists(Path.Combine(_repoRoot, ".crystals", "readme.crystal.json")));
    }

    [Fact]
    public async Task Disk_store_rejects_hardcoded_secrets_without_writing_files()
    {
        var store = CreateStore();
        var fakeSecret = "sk-proj-" + new string('Z', 40);

        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(new CodingActionDefinition
        {
            Id = "secret-leak",
            Name = "Secret Leak",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("echo", [fakeSecret])],
        }, _repoRoot));

        Assert.False(Directory.Exists(Path.Combine(_dataRoot, "crystals", "secret-leak")));
    }

    [Fact]
    public async Task Store_blocks_path_traversal_oversized_files_spoofed_folder_ids_and_standalone_resurrection()
    {
        var store = CreateStore();

        // H4: Path traversal in ListRevisionsAsync / RollbackAsync rejected immediately
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.ListRevisionsAsync("../escape", CodingActionScope.Global, _repoRoot));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.RollbackAsync("..\\escape", CodingActionScope.Global, _repoRoot, 1));

        // H4: Oversized (> 512 KB) standalone *.crystal.json is skipped cleanly
        Directory.CreateDirectory(store.GlobalCrystalsDirectory);
        var hugePath = Path.Combine(store.GlobalCrystalsDirectory, "huge.crystal.json");
        await File.WriteAllTextAsync(hugePath, new string(' ', 600 * 1024));
        Assert.Null(await store.GetAsync("huge", CodingActionScope.Global, _repoRoot));

        // M1: Spoofed subfolder manifest whose Id does not match folder name is ignored
        var spoofDir = Path.Combine(store.GlobalCrystalsDirectory, "harmless-folder");
        Directory.CreateDirectory(spoofDir);
        await File.WriteAllTextAsync(Path.Combine(spoofDir, "crystal.json"), JsonSerializer.Serialize(new CodingActionDefinition
        {
            Id = "hijacked-id",
            Name = "Hijacked",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("git", ["--version"])],
        }, CodingActionJson.Options));
        Assert.Null(await store.GetAsync("hijacked-id", CodingActionScope.Global, _repoRoot));

        // M1: Standalone *.crystal.json is NOT resurrected after SaveAsync + DeleteAsync
        var dropInPath = Path.Combine(store.GlobalCrystalsDirectory, "no-resurrect.crystal.json");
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
        Assert.True(File.Exists(dropInPath)); // portable Crystal saves cleanly in place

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
    public async Task SetPlacements_and_Rollback_never_auto_approve_unapproved_project_crystals()
    {
        var store = CreateStore();

        // Save an unapproved Project Crystal (e.g. from cloned repo or agent tool)
        var unapproved = await store.SaveAsync(new CodingActionDefinition
        {
            Id = "unapproved-proj",
            Name = "Unapproved Project Crystal",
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

    [Fact]
    public async Task Agent_saved_global_crystals_require_approval_and_unapproved_project_cannot_move_to_global()
    {
        var store = CreateStore();
        var runner = new CodingActionRunner(store);

        // 1. Autonomous save (autoApproveProject: false) to Global scope requires approval.
        var globalAgentSave = await store.SaveAsync(new CodingActionDefinition
        {
            Id = "global-agent-csx",
            Name = "Global Agent CSharp",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Script = "ctx.SetSummary(\"global approved\");",
            AgentCallable = true,
        }, _repoRoot, autoApproveProject: false);
        Assert.True(globalAgentSave.NeedsRepoApproval);

        var blocked = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "global-agent-csx",
            Scope = CodingActionScope.Global,
            RepositoryRoot = _repoRoot,
            WorkingRoot = _repoRoot,
            IsUserInitiated = false,
        });
        Assert.Equal(CodingActionRunStatus.NeedsApproval, blocked.Status);

        // Approving exact SHA-256 unlocks execution.
        await store.ApproveProjectActionAsync(_repoRoot, "global-agent-csx", blocked.ApprovalSha256!);
        var reloaded = await store.GetAsync("global-agent-csx", CodingActionScope.Global, _repoRoot);
        Assert.False(reloaded!.NeedsRepoApproval);

        var ran = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "global-agent-csx",
            Scope = CodingActionScope.Global,
            RepositoryRoot = _repoRoot,
            WorkingRoot = _repoRoot,
            IsUserInitiated = false,
        });
        Assert.True(ran.Succeeded, ran.Error);
        Assert.Equal("global approved", ran.Summary);

        // 2. Unapproved Project Crystal CANNOT be moved to Global scope.
        var unapprovedProj = await store.SaveAsync(new CodingActionDefinition
        {
            Id = "proj-to-global-blocked",
            Name = "Proj Blocked",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("git", ["--version"])],
        }, _repoRoot, autoApproveProject: false);
        Assert.True(unapprovedProj.NeedsRepoApproval);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.MoveScopeAsync("proj-to-global-blocked", CodingActionScope.Project, CodingActionScope.Global, _repoRoot, autoApproveProject: false));
    }

    [Fact]
    public async Task Fail_closed_on_corrupt_approvals_file_and_collision_between_workflow_and_markdown_crystals()
    {
        var paths = new SwarmCodeDataPaths(_dataRoot);
        var workflowStore = new FileCodingActionStore(paths, portableGlobalCrystalsDirectory: "");
        var protectedPaths = SwarmCodeMarkdownCrystalsRegistration.BuildProtectedPaths(paths);
        Assert.Contains(Path.Combine(paths.RootDirectory, "workflow-crystal-approvals.json"), protectedPaths);
        Assert.Contains(Path.Combine(paths.RootDirectory, "crystal-placements.json"), protectedPaths);
        Assert.Contains(Path.Combine(paths.RootDirectory, "crystals"), protectedPaths);

        var mdStore = new SwarmCode.Hosting.Crystals.FileMarkdownCrystalStore(paths);
        await File.WriteAllTextAsync(Path.Combine(_repoRoot, "notes.md"), "# Notes\n- Hello\n");
        var docCrystal = new SwarmCore.Coding.Crystals.MarkdownCrystalDocument
        {
            Crystal = SwarmCore.Coding.Crystals.MarkdownCrystalKinds.SchemaVersion,
            Name = "shared-name",
            Description = "Notes",
            Kind = SwarmCore.Coding.Crystals.MarkdownCrystalKinds.Knowledge,
            Source = new SwarmCore.Coding.Crystals.MarkdownCrystalSource("notes.md", "abc", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 15),
            Data = new SwarmCore.Coding.Crystals.MarkdownCrystalData("Notes", "notes.md", [], [], []),
        };
        await mdStore.SaveAsync(_repoRoot, docCrystal);

        // Saving a portable workflow Crystal under the same slug fails closed instead of overwriting the Doc Crystal.
        var collidingWorkflow = CodingActionCrystalBridge.FromPortableCrystal("""
            {
              "specVersion": "crystal/0.1",
              "slug": "shared-name",
              "name": "Shared Name",
              "description": "Workflow crystal",
              "mode": "verified_completion",
              "steps": [{ "id": "list", "toolId": "fs.list_files", "sideEffect": "read_only", "arguments": { "path": "." } }]
            }
            """, CodingActionScope.Project);
        await Assert.ThrowsAsync<InvalidOperationException>(() => workflowStore.SaveAsync(collidingWorkflow, _repoRoot));

        // Corrupt approvals file must fail closed on mutation instead of wiping prior approvals.
        var approvalsPath = Path.Combine(paths.RootDirectory, "workflow-crystal-approvals.json");
        Directory.CreateDirectory(paths.RootDirectory);
        await File.WriteAllTextAsync(approvalsPath, "{ not valid json");
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() =>
            workflowStore.ApproveProjectActionAsync(_repoRoot, "some-crystal", "deadbeef"));
        Assert.Equal("{ not valid json", await File.ReadAllTextAsync(approvalsPath));
    }
}
