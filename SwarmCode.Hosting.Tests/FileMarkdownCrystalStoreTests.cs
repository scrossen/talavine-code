using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SwarmCode.Hosting.Crystals;
using SwarmCore.Coding.Crystals;
using SwarmCore.Coding.Permissions;
using Xunit;

namespace SwarmCode.Hosting.Tests;

public sealed class FileMarkdownCrystalStoreTests : IDisposable
{
    private readonly string _dataRoot = Directory.CreateTempSubdirectory("md-crystal-data-").FullName;
    private readonly string _repoRoot = Directory.CreateTempSubdirectory("md-crystal-repo-").FullName;

    [Fact]
    public async Task Repeated_same_size_same_timestamp_edits_refresh_only_the_changed_persisted_guides()
    {
        var stamp = DateTime.UtcNow.AddHours(-1);
        const int guideCount = 24;
        for (var generation = 0; generation < 4; generation++)
        {
            var runner = new MarkdownCrystalRunner(new FileMarkdownCrystalStore(_dataRoot),
                new DefaultMarkdownCrystalPolicyProvider(true));
            for (var guide = 0; guide < guideCount; guide++)
            {
                var file = $"guide-{guide:D2}.md";
                var epoch = guide % 2 == 0 ? generation : 0;
                var value = $"relay-{guide:D2}-{epoch}";
                if (generation == 0 || guide % 2 == 0)
                {
                    var path = Path.Combine(_repoRoot, file);
                    await File.WriteAllTextAsync(path, $"# Build guide\n\n```yaml\nuplink: {value}\n```\n");
                    File.SetLastWriteTimeUtc(path, stamp);
                }
                var result = await runner.QueryKnowledgeOnlyAsync(new MarkdownCrystalRunRequest
                {
                    RepositoryRoot = _repoRoot, MarkdownFile = file, Query = "uplink", PersistIfCompiled = true,
                });
                Assert.True(result.Ok, result.Error);
                Assert.Equal(value, Assert.Single(result.MatchedTopics).Detail);
                Assert.Equal(generation == 0, result.CompiledOnFirstUse);
                Assert.Equal(generation > 0 && guide % 2 == 0, result.RecompiledBecauseStale);
                Assert.Equal(0, result.LlmTokens);
            }
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_dataRoot, recursive: true); } catch { }
        try { Directory.Delete(_repoRoot, recursive: true); } catch { }
    }

    [Fact]
    public async Task Saves_reloads_lists_skips_malformed_and_deletes_crystals()
    {
        var store = new FileMarkdownCrystalStore(_dataRoot);
        var memoryPath = Path.Combine(_repoRoot, "MEMORY.md");
        await File.WriteAllTextAsync(memoryPath, """
            # Workspace Memory

            | Area | Reference |
            | --- | --- |
            | Persistence | [Storage](docs/storage.md) |
            """);
        Directory.CreateDirectory(Path.Combine(_repoRoot, "docs"));
        await File.WriteAllTextAsync(Path.Combine(_repoRoot, "docs", "storage.md"), "# Storage\n\nDetails.");

        var changedCount = 0;
        store.Changed += () => changedCount++;

        var compiled = MarkdownCrystalCompiler.CompileFile(_repoRoot, "MEMORY.md");
        var saved = await store.SaveAsync(_repoRoot, compiled);

        var crystalFile = Path.Combine(_repoRoot, ".crystals", "memory.crystal.json");
        Assert.True(File.Exists(crystalFile));
        Assert.Equal("memory", saved.Name);
        Assert.Equal(1, changedCount);

        // Drop a malformed file into .crystals/ to ensure ListAsync skips it gracefully.
        await File.WriteAllTextAsync(Path.Combine(_repoRoot, ".crystals", "broken.crystal.json"), "{ not valid json");

        var loaded = await store.GetByNameAsync(_repoRoot, "memory");
        Assert.NotNull(loaded);
        Assert.Equal("MEMORY.md", loaded!.Source.File);
        Assert.Equal(compiled.Source.Sha256, loaded.Source.Sha256);

        var bySource = await store.FindBySourceFileAsync(_repoRoot, "MEMORY.md");
        Assert.NotNull(bySource);
        Assert.Equal("memory", bySource!.Name);

        var listed = await store.ListAsync(_repoRoot);
        var summary = Assert.Single(listed);
        Assert.Equal("memory", summary.Name);
        Assert.True(summary.IsApproved); // read-only knowledge crystal
        Assert.NotNull(summary.Freshness);
        Assert.Equal(MarkdownCrystalFreshnessStatus.Fresh, summary.Freshness!.Status);

        Assert.True(await store.DeleteAsync(_repoRoot, "memory"));
        Assert.False(File.Exists(crystalFile));
        Assert.Equal(2, changedCount);
        Assert.Empty(await store.ListAsync(_repoRoot));
        Assert.False(await store.DeleteAsync(_repoRoot, "memory"));
    }

    [Fact]
    public async Task Legacy_v02_crystal_without_sourceLastWriteUtc_loads_cleanly_and_detects_staleness()
    {
        var store = new FileMarkdownCrystalStore(_dataRoot);
        var memoryPath = Path.Combine(_repoRoot, "MEMORY.md");
        var mdText = "# Workspace memory\n\n| Area | Ref |\n| --- | --- |\n| Auth | [Auth](docs/auth.md) |\n";
        await File.WriteAllTextAsync(memoryPath, mdText);

        var mdBytes = await File.ReadAllBytesAsync(memoryPath);
        var mdSha = Convert.ToHexString(SHA256.HashData(mdBytes)).ToLowerInvariant();

        var crystalsDir = Path.Combine(_repoRoot, ".crystals");
        Directory.CreateDirectory(crystalsDir);
        var legacyJson = $$"""
            {
              "crystal": "0.2",
              "name": "memory",
              "description": "Legacy Node v2 CLI crystal",
              "source": {
                "file": "MEMORY.md",
                "sha256": "{{mdSha}}"
              },
              "data": {
                "kind": "knowledge",
                "title": "Workspace memory",
                "sourceFile": "MEMORY.md",
                "tableKeys": ["topic_directory"],
                "topic_directory": {
                  "Auth": "[Auth](docs/auth.md)"
                },
                "sections": [
                  { "id": "workspace_memory", "heading": "Workspace memory", "level": 1, "items": ["Overview"] }
                ],
                "links": [
                  { "label": "Auth", "path": "docs/auth.md", "section": "Topic directory" }
                ]
              },
              "writes": false,
              "confirm": false
            }
            """;
        var crystalPath = Path.Combine(crystalsDir, "memory.crystal.json");
        await File.WriteAllTextAsync(crystalPath, legacyJson);

        // Pin crystal mtime in the past, source mtime in the future to verify timestamp fallback uses File.GetLastWriteTimeUtc(crystalPath).
        var oldTime = DateTime.UtcNow.AddMinutes(-10);
        File.SetLastWriteTimeUtc(crystalPath, oldTime);
        File.SetLastWriteTimeUtc(memoryPath, oldTime);

        var loaded = await store.GetByNameAsync(_repoRoot, "memory");
        Assert.NotNull(loaded);
        Assert.Equal(default, loaded!.Source.SourceLastWriteUtc);
        Assert.NotEqual(default, loaded.Source.CompiledUtc);
        Assert.Single(loaded.Data.Tables);
        Assert.Equal(MarkdownCrystalFreshnessStatus.Fresh, MarkdownCrystalRunner.CheckFreshness(loaded, _repoRoot).Status);

        // Touch the .md file to a newer timestamp (even with same content) -> detected as Stale!
        File.SetLastWriteTimeUtc(memoryPath, DateTime.UtcNow.AddMinutes(1));
        var stale = MarkdownCrystalRunner.CheckFreshness(loaded, _repoRoot);
        Assert.Equal(MarkdownCrystalFreshnessStatus.Stale, stale.Status);
        Assert.True(stale.IsOlderThanSource);
    }

    [Fact]
    public async Task Approval_pins_exact_sha256_and_revokes_on_mismatch()
    {
        var store = new FileMarkdownCrystalStore(_dataRoot);
        var shaV1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var shaV2 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        Assert.False(await store.IsApprovedAsync(_repoRoot, "release-check", shaV1));

        var changedCount = 0;
        store.Changed += () => changedCount++;

        await store.ApproveAsync(_repoRoot, "release-check", shaV1);
        Assert.Equal(1, changedCount);
        Assert.True(File.Exists(store.ApprovalsFilePath));
        Assert.True(await store.IsApprovedAsync(_repoRoot, "release-check", shaV1));
        Assert.False(await store.IsApprovedAsync(_repoRoot, "release-check", shaV2));

        // Re-approving v2 replaces v1 cleanly.
        await store.ApproveAsync(_repoRoot, "release-check", shaV2);
        Assert.False(await store.IsApprovedAsync(_repoRoot, "release-check", shaV1));
        Assert.True(await store.IsApprovedAsync(_repoRoot, "release-check", shaV2));
    }

    [Fact]
    public async Task Discovers_markdown_files_in_priority_order_and_skips_ignored_and_reparse_paths()
    {
        var store = new FileMarkdownCrystalStore(_dataRoot);

        // Root files
        await File.WriteAllTextAsync(Path.Combine(_repoRoot, "ZEBRA.md"), "# Zebra");
        await File.WriteAllTextAsync(Path.Combine(_repoRoot, "README.md"), "# Readme");
        await File.WriteAllTextAsync(Path.Combine(_repoRoot, "STYLE_GUIDE.md"), "# Style");
        await File.WriteAllTextAsync(Path.Combine(_repoRoot, "AGENTS.md"), "# Agents");
        await File.WriteAllTextAsync(Path.Combine(_repoRoot, "MEMORY.md"), "# Memory");

        // Priority folders
        foreach (var rel in new[]
                 {
                     "memory/storage.md",
                     "docs/architecture.md",
                     "agent-recipes/deploy.md",
                     "skills/triage.md",
                     "sub/notes.md",
                 })
        {
            var full = Path.Combine(_repoRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, "# Doc");
        }

        // Skipped folders
        foreach (var skipped in new[]
                 {
                     ".git/COMMIT.md",
                     ".crystals/notes.md",
                     ".vs/info.md",
                     ".vscode/notes.md",
                     "bin/Debug/readme.md",
                     "obj/Debug/readme.md",
                     "node_modules/pkg/README.md",
                     "artifacts/report.md",
                     "TestResults/summary.md",
                 })
        {
            var full = Path.Combine(_repoRoot, skipped.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, "# Ignored");
        }

        // Optional symlink / junction check (skip if OS denies unprivileged symlink creation)
        var outsideDir = Directory.CreateTempSubdirectory("md-outside-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(outsideDir, "secret.md"), "# Outside");
            var linkDir = Path.Combine(_repoRoot, "linked-docs");
            var createdLink = false;
            try
            {
                Directory.CreateSymbolicLink(linkDir, outsideDir);
                createdLink = true;
            }
            catch (Exception) { /* symlink privilege not available on this runner */ }

            var discovered = await store.DiscoverMarkdownFilesAsync(_repoRoot);

            Assert.Equal(
                [
                    "MEMORY.md",
                    "AGENTS.md",
                    "STYLE_GUIDE.md",
                    "README.md",
                    "ZEBRA.md",
                    "memory/storage.md",
                    "docs/architecture.md",
                    "agent-recipes/deploy.md",
                    "skills/triage.md",
                    "sub/notes.md",
                ],
                discovered);

            if (createdLink)
                Assert.DoesNotContain(discovered, p => p.StartsWith("linked-docs/", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(outsideDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AppPreferences_AutoCompileMarkdownCrystalsOnFirstUse_defaults_true_and_toggles_live()
    {
        var paths = new SwarmCodeDataPaths(_dataRoot);
        var prefs = new AppPreferencesStore(paths);
        var policy = new AppPreferencesMarkdownCrystalPolicyProvider(prefs);

        Assert.True(prefs.Current.AutoCompileMarkdownCrystalsOnFirstUse);
        Assert.True(policy.AutoCompileOnFirstUse);

        prefs.Update(p => p.AutoCompileMarkdownCrystalsOnFirstUse = false);
        Assert.False(prefs.Current.AutoCompileMarkdownCrystalsOnFirstUse);
        Assert.False(policy.AutoCompileOnFirstUse);

        prefs.Update(p => p.AutoCompileMarkdownCrystalsOnFirstUse = true);
        Assert.True(policy.AutoCompileOnFirstUse);
    }

    [Fact]
    public async Task Query_tool_compiles_then_reuses_persisted_crystal_and_refreshes_on_same_stat_edit()
    {
        var path = Path.Combine(_repoRoot, "guide.md");
        var source = "# Handbook\n\n| Route | Dock |\n| --- | --- |\n| Granite | DOCK-81 |\n";
        await File.WriteAllTextAsync(path, source);
        var stamp = File.GetLastWriteTimeUtc(path);
        async Task<MarkdownCrystalRunResult> Query(bool autoCompile)
        {
            // Reopen the file store on each invocation to rule out a process-local cache hit.
            var store = new FileMarkdownCrystalStore(_dataRoot);
            var policy = new DefaultMarkdownCrystalPolicyProvider(autoCompile);
            var tool = MarkdownCrystalTools.Create(store, new MarkdownCrystalRunner(store, policy), policy,
                () => _repoRoot).Single(tool => tool.ToolId == MarkdownCrystalTools.QueryMdToolId);
            return Assert.IsType<MarkdownCrystalRunResult>(await tool.Invoke(
                new CrystalsQueryMdInput(MarkdownFile: "guide.md", Query: "Granite"), default));
        }

        Assert.False((await Query(false)).Ok);
        var cold = await Query(true);
        Assert.True(cold.CompiledOnFirstUse);
        var warm = await Query(false);
        Assert.True(warm.Ok, warm.Error);
        Assert.False(warm.CompiledOnFirstUse || warm.RecompiledBecauseStale);
        Assert.Equal(cold.ContentSha256, warm.ContentSha256);
        Assert.Equal("DOCK-81", Assert.Single(warm.MatchedTopics).Detail);
        await File.WriteAllTextAsync(path, source.Replace("81", "72"));
        File.SetLastWriteTimeUtc(path, stamp);
        Assert.Equal(MarkdownCrystalRunStatus.StaleSource, (await Query(false)).Status);
        var fresh = await Query(true);
        Assert.True(fresh.RecompiledBecauseStale);
        Assert.NotEqual(cold.ContentSha256, fresh.ContentSha256);
        Assert.Equal("DOCK-72", Assert.Single(fresh.MatchedTopics).Detail);
        Assert.All(new[] {cold, warm, fresh}, r => Assert.Equal(0, r.LlmTokens));
        File.Delete(path);
        Assert.False((await Query(true)).Ok);
    }

    [Fact]
    public async Task Runner_with_file_store_enforces_first_use_compile_freshness_and_procedural_stale_refusal()
    {
        var paths = new SwarmCodeDataPaths(_dataRoot);
        var prefs = new AppPreferencesStore(paths);
        var store = new FileMarkdownCrystalStore(paths);
        var policy = new AppPreferencesMarkdownCrystalPolicyProvider(prefs);
        var runner = new MarkdownCrystalRunner(store, policy);

        // 1. First-use auto-compile ON creates .crystals/memory.crystal.json and answers at 0 tokens.
        var memoryPath = Path.Combine(_repoRoot, "MEMORY.md");
        await File.WriteAllTextAsync(memoryPath, """
            # Project Memory

            | Topic | Guide |
            | --- | --- |
            | Caching | [Cache Guide](docs/cache.md) |
            """);
        Directory.CreateDirectory(Path.Combine(_repoRoot, "docs"));
        await File.WriteAllTextAsync(Path.Combine(_repoRoot, "docs", "cache.md"), "# Cache Guide\n\nUse LRU.");

        var firstRun = await runner.RunAsync(new MarkdownCrystalRunRequest
        {
            RepositoryRoot = _repoRoot,
            MarkdownFile = "MEMORY.md",
            Query = "caching",
        });

        Assert.True(firstRun.Ok);
        Assert.Equal(MarkdownCrystalRunStatus.Succeeded, firstRun.Status);
        Assert.True(firstRun.CompiledOnFirstUse);
        Assert.Equal(0, firstRun.LlmTokens);
        Assert.True(File.Exists(Path.Combine(_repoRoot, ".crystals", "memory.crystal.json")));
        Assert.Contains("docs/cache.md", firstRun.RecommendedFiles);

        // 2. Editing the .md file (content + newer mtime) makes CheckFreshness report Stale with IsOlderThanSource = true.
        var compiledBeforeEdit = await store.GetByNameAsync(_repoRoot, "memory");
        Assert.NotNull(compiledBeforeEdit);

        await File.WriteAllTextAsync(memoryPath, """
            # Project Memory

            | Topic | Guide |
            | --- | --- |
            | Caching | [Cache Guide](docs/cache.md) |
            | Queues | [Queue Guide](docs/queues.md) |
            """);
        File.SetLastWriteTimeUtc(memoryPath, DateTime.UtcNow.AddSeconds(5));

        var staleCheck = MarkdownCrystalRunner.CheckFreshness(compiledBeforeEdit!, _repoRoot);
        Assert.Equal(MarkdownCrystalFreshnessStatus.Stale, staleCheck.Status);
        Assert.True(staleCheck.IsOlderThanSource);

        // 3. Auto-compile OFF refuses the stale crystal with StaleSource (never silently runs an older crystal).
        prefs.Update(p => p.AutoCompileMarkdownCrystalsOnFirstUse = false);
        var refused = await runner.RunAsync(new MarkdownCrystalRunRequest
        {
            RepositoryRoot = _repoRoot,
            Name = "memory",
            Query = "caching",
        });
        Assert.False(refused.Ok);
        Assert.Equal(MarkdownCrystalRunStatus.StaleSource, refused.Status);
        Assert.NotNull(refused.Freshness);
        Assert.Equal(MarkdownCrystalFreshnessStatus.Stale, refused.Freshness!.Status);

        // 4. Procedural .md crystal refuses stale crystal with StaleSource EVEN when auto-compile is ON.
        prefs.Update(p => p.AutoCompileMarkdownCrystalsOnFirstUse = true);
        var runbookPath = Path.Combine(_repoRoot, "runbook.md");
        await File.WriteAllTextAsync(runbookPath, """
            # Check Status

            ```bash
            git status --short
            ```
            """);

        var compiledRunbook = MarkdownCrystalCompiler.CompileFile(_repoRoot, "runbook.md");
        Assert.Equal(MarkdownCrystalKinds.Steps, compiledRunbook.Kind);
        await store.SaveAsync(_repoRoot, compiledRunbook);
        await store.ApproveAsync(_repoRoot, compiledRunbook.Name, MarkdownCrystalJson.ComputeContentSha256(compiledRunbook));

        // Modify the procedural runbook on disk after compiling & approving.
        await File.WriteAllTextAsync(runbookPath, """
            # Check Status Updated

            ```bash
            git status --short --branch
            ```
            """);
        File.SetLastWriteTimeUtc(runbookPath, DateTime.UtcNow.AddSeconds(5));

        var proceduralRefused = await runner.RunAsync(new MarkdownCrystalRunRequest
        {
            RepositoryRoot = _repoRoot,
            Name = compiledRunbook.Name,
            DryRun = true,
        });
        Assert.False(proceduralRefused.Ok);
        Assert.Equal(MarkdownCrystalRunStatus.StaleSource, proceduralRefused.Status);
    }

    [Fact]
    public void AddSwarmCodeMarkdownCrystals_registers_store_policy_and_runner_in_DI()
    {
        var paths = new SwarmCodeDataPaths(_dataRoot);
        var services = new ServiceCollection();
        services.AddSingleton(paths);
        services.AddSingleton<AppPreferencesStore>();
        services.AddSwarmCodeMarkdownCrystals(paths);

        using var sp = services.BuildServiceProvider();
        Assert.IsType<FileMarkdownCrystalStore>(sp.GetRequiredService<IMarkdownCrystalStore>());
        var policy = Assert.IsType<AppPreferencesMarkdownCrystalPolicyProvider>(sp.GetRequiredService<IMarkdownCrystalPolicyProvider>());
        Assert.NotNull(sp.GetRequiredService<MarkdownCrystalRunner>());

        // Host protected paths are always populated from SwarmCodeDataPaths even without SandboxOptions.
        Assert.Contains(paths.SecretsDbPath, policy.ProtectedPaths);
        Assert.Contains(paths.PreferencesPath, policy.ProtectedPaths);
        Assert.Contains(Path.Combine(paths.RootDirectory, "crystal-approvals.json"), policy.ProtectedPaths);
    }

    [Fact]
    public async Task ApproveAsync_fails_closed_on_corrupt_approvals_file_preserving_existing_data()
    {
        var store = new FileMarkdownCrystalStore(_dataRoot);
        var sha1 = new string('a', 64);

        // 1. Malformed JSON in crystal-approvals.json -> ApproveAsync throws and preserves file!
        var corruptContent = "{ \"approvals\": [ broken json";
        await File.WriteAllTextAsync(store.ApprovalsFilePath, corruptContent);

        Assert.False(await store.IsApprovedAsync(_repoRoot, "release-check", sha1));
        await Assert.ThrowsAnyAsync<Exception>(() => store.ApproveAsync(_repoRoot, "release-check", sha1));
        Assert.Equal(corruptContent, await File.ReadAllTextAsync(store.ApprovalsFilePath));

        // 2. Non-array 'approvals' property -> ApproveAsync throws InvalidDataException and preserves file!
        var badSchema = """{"approvals": "not-an-array"}""";
        await File.WriteAllTextAsync(store.ApprovalsFilePath, badSchema);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ApproveAsync(_repoRoot, "release-check", sha1));
        Assert.Equal(badSchema, await File.ReadAllTextAsync(store.ApprovalsFilePath));
    }

    [Fact]
    public async Task ListAsync_and_GetByNameAsync_enforce_filename_match_skip_secrets_and_malformed_legacy_types()
    {
        var store = new FileMarkdownCrystalStore(_dataRoot);
        var mdPath = Path.Combine(_repoRoot, "GUIDE.md");
        await File.WriteAllTextAsync(mdPath, "# Guide\n\n- Keep things clean.\n");
        var mdSha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(mdPath))).ToLowerInvariant();

        var crystalsDir = Path.Combine(_repoRoot, ".crystals");
        Directory.CreateDirectory(crystalsDir);

        // 1. Decoy file whose filename ('decoy') does NOT match inner 'name' ('target') is ignored by BOTH ListAsync and GetByNameAsync!
        var decoyJson = $$"""
            {
              "crystal": "0.2",
              "name": "target",
              "description": "Decoy crystal",
              "kind": "knowledge",
              "source": { "file": "GUIDE.md", "sha256": "{{mdSha}}" },
              "data": { "title": "Guide", "sourceFile": "GUIDE.md", "sections": [], "tables": [], "links": [] }
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(crystalsDir, "decoy.crystal.json"), decoyJson);

        Assert.Null(await store.GetByNameAsync(_repoRoot, "target"));
        Assert.Null(await store.GetByNameAsync(_repoRoot, "decoy"));

        // 2. Tampered file containing a secret in description is skipped by ListAsync (never surfaces raw secret text)!
        var secretJson = $$"""
            {
              "crystal": "0.2",
              "name": "tampered",
              "description": "Use token ghp_1234567890abcdefghijklmnopqrstuvwxyz",
              "kind": "knowledge",
              "source": { "file": "GUIDE.md", "sha256": "{{mdSha}}" },
              "data": { "title": "Guide", "sourceFile": "GUIDE.md", "sections": [], "tables": [], "links": [] }
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(crystalsDir, "tampered.crystal.json"), secretJson);

        // 3. Malformed legacy JSON types ('writes': 'true', 'level': 'high') are skipped cleanly without crashing ListAsync!
        var malformedLegacyJson = $$"""
            {
              "crystal": "0.2",
              "name": "badtypes",
              "description": "Malformed legacy types",
              "source": { "file": "GUIDE.md", "sha256": "{{mdSha}}", "sourceByteLength": "not-a-number" },
              "writes": "true",
              "data": { "title": "Guide", "sourceFile": "GUIDE.md", "sections": [{ "id": "s", "heading": "H", "level": "high", "items": ["x"] }], "tables": [], "links": [] }
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(crystalsDir, "badtypes.crystal.json"), malformedLegacyJson);

        var listed = await store.ListAsync(_repoRoot);
        Assert.Empty(listed);
    }

    [Fact]
    public async Task Di_wired_runner_compiles_in_memory_under_Ask_mode_without_disk_writes()
    {
        var paths = new SwarmCodeDataPaths(_dataRoot);
        var services = new ServiceCollection();
        services.AddSingleton(paths);
        services.AddSingleton<AppPreferencesStore>();
        services.AddSwarmCodeMarkdownCrystals(paths);

        using var sp = services.BuildServiceProvider();
        var prefs = sp.GetRequiredService<AppPreferencesStore>();
        prefs.Update(p =>
        {
            p.AutoCompileMarkdownCrystalsOnFirstUse = true;
            p.SetMode(CodingPermissionMode.Ask);
        });

        await File.WriteAllTextAsync(Path.Combine(_repoRoot, "README.md"), "# Demo\n\n- Zero-write query under Ask mode.\n");

        var runner = sp.GetRequiredService<MarkdownCrystalRunner>();
        var res = await runner.QueryKnowledgeOnlyAsync(new MarkdownCrystalRunRequest
        {
            RepositoryRoot = _repoRoot,
            MarkdownFile = "README.md",
            Query = "zero-write",
            IsUserInitiated = false,
        });

        Assert.True(res.Ok, res.Error);
        Assert.Equal(0, res.LlmTokens);
        Assert.Single(res.MatchedRules);
        Assert.False(Directory.Exists(Path.Combine(_repoRoot, ".crystals")));
    }
}
