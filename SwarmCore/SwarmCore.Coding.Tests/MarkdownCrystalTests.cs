using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwarmCore.Agent;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Crystals;
using SwarmCore.Coding.Permissions;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Tests;

public sealed class MarkdownCrystalTests
{
    private static string CreateTempWorkspace()
    {
        var dir = Path.Combine(Path.GetTempPath(), "swarmcore-md-crystal-tests-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempWorkspace(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception)
        {
            // Best-effort cleanup on Windows file handles.
        }
    }

    [Theory]
    [InlineData("json", "{\"uplink\":\"ORCHID-741\",\"obsolete\":\"SAND-82\"}")]
    [InlineData("yaml", "uplink: ORCHID-741\nobsolete: SAND-82")]
    public async Task Keyword_query_returns_the_matching_fenced_field(string language, string fields)
    {
        var root = CreateTempWorkspace();
        try
        {
            const string fence = "```";
            var markdown = $"# Handbook\n\n## Relay\n\n{fence}{language}\n{fields}\n{fence}\n";
            await File.WriteAllTextAsync(Path.Combine(root, "guide.md"), markdown);
            var runner = new MarkdownCrystalRunner(new InMemoryMarkdownCrystalStore(), new DefaultMarkdownCrystalPolicyProvider(true));
            var result = await runner.QueryKnowledgeOnlyAsync(new() { RepositoryRoot = root, MarkdownFile = "guide.md", Query = "uplink" });
            Assert.True(result.Ok, result.Error);
            Assert.True(result.CompiledOnFirstUse);
            var hit = Assert.Single(result.MatchedTopics);
            Assert.Equal("uplink", hit.Area);
            Assert.Equal("ORCHID-741", hit.Detail);
            Assert.Empty(result.StepOutputs);
        }
        finally { DeleteTempWorkspace(root); }
    }

    [Theory]
    [InlineData("Review memory/messaging-and-sync.MD", false, true)]
    [InlineData("Use plan.markdown", false, true)]
    [InlineData("Review the source code", false, false)]
    [InlineData("Review memory/messaging-and-sync.md", true, false)]
    public void Markdown_questions_surface_the_admitted_crystal_tool_on_the_first_model_call(string message, bool withheld, bool expected)
    {
        var discovery = new CallableToolDiscovery(new InMemoryCapabilityCatalog()).Descriptor;
        var candidates = Enumerable.Range(0, 24).Select(i => discovery with { ToolId = $"test.tool{i}" }).ToList();
        candidates.Add(discovery);
        candidates.Add(discovery with { ToolId = MarkdownCrystalTools.QueryMdToolId });
        var route = new Routing.CodingInitialToolRouter().Route(new()
        {
            ConversationId = "test", UserMessage = message, ToolsWithheldByUser = withheld, CandidateTools = candidates,
            Profile = new() { Id = Guid.Empty, Name = "test", SystemPrompt = "", EnabledToolIds = [] }
        });
        Assert.Equal(expected, route.Tools.Any(t => t.ToolId == MarkdownCrystalTools.QueryMdToolId));
    }

    [Theory]
    [InlineData("memory/messaging-and-sync.md", "JournalPermanentEmailDeletesAsync RFC822 canonical surviving copy EmailCopySelection", "oldest receipt")]
    [InlineData("memory/knowledge-and-evidence.md", "EvidenceCaseReview cached quotations whitespace recovery offsets Matters", "unique whitespace-only matches")]
    public async Task Benchmark_uses_whole_project_document_and_retrieves_production_contract(string file, string query, string rule)
    {
        var root = FindSwarmMarshalRepoRoot();
        var policy = new DefaultMarkdownCrystalPolicyProvider(true);
        var benchmark = new SwarmCore.Coding.Comparison.MarkdownCrystalBenchmark(
            new MarkdownCrystalRunner(new InMemoryMarkdownCrystalStore(), policy), policy);
        var evidence = await benchmark.PrepareAsync(root, file, query, default);
        Assert.Equal(await File.ReadAllTextAsync(Path.Combine(root, file)), evidence.RawMarkdown);
        Assert.True(evidence.RawMarkdown.Length > 75_000);
        Assert.Contains(rule, evidence.CrystalJson, StringComparison.OrdinalIgnoreCase);
        Assert.True(evidence.CrystalJson.Length < evidence.RawMarkdown.Length / 4,
            $"The targeted query returned {evidence.CrystalJson.Length} of {evidence.RawMarkdown.Length} characters.");
    }

    private static string FindSwarmMarshalRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MEMORY.md"))
                && File.Exists(Path.Combine(dir.FullName, "AGENTS.md")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate SwarmMarshal repository root containing MEMORY.md and AGENTS.md.");
    }

    [Fact]
    public async Task CompilesAndQueriesRealRepositoryMemoryMd()
    {
        var repoRoot = FindSwarmMarshalRepoRoot();
        var doc = MarkdownCrystalCompiler.CompileFile(repoRoot, "MEMORY.md");

        Assert.Equal(MarkdownCrystalKinds.SchemaVersion, doc.Crystal);
        Assert.Equal("memory", doc.Name);
        Assert.Equal(MarkdownCrystalKinds.Knowledge, doc.Kind);
        Assert.False(doc.Writes);
        Assert.False(doc.Confirm);
        Assert.Equal("MEMORY.md", doc.Source.File);
        Assert.Equal(64, doc.Source.Sha256.Length);
        Assert.True(doc.Source.SourceByteLength > 0);

        var topicDir = Assert.Single(doc.Data.Tables, t => t.Key == "topic_directory");
        Assert.NotNull(topicDir.KeyValueRows);
        Assert.Equal(25, topicDir.KeyValueRows!.Count);
        Assert.True(doc.Data.Links.Count >= 60, $"Expected 60+ links in MEMORY.md, found {doc.Data.Links.Count}.");

        var store = new InMemoryMarkdownCrystalStore();
        var runner = new MarkdownCrystalRunner(store, new DefaultMarkdownCrystalPolicyProvider(autoCompileOnFirstUse: true));

        var queryRes = await runner.RunAsync(new MarkdownCrystalRunRequest
        {
            RepositoryRoot = repoRoot,
            MarkdownFile = "MEMORY.md",
            Query = "sqlite backup",
        });

        Assert.True(queryRes.Ok, queryRes.Error);
        Assert.Equal(MarkdownCrystalRunStatus.Succeeded, queryRes.Status);
        Assert.True(queryRes.CompiledOnFirstUse);
        Assert.False(queryRes.RecompiledBecauseStale);
        Assert.Equal(0, queryRes.LlmTokens);
        Assert.NotEmpty(queryRes.MatchedTopics);
        Assert.NotEmpty(queryRes.MatchedRules);
        Assert.Contains("memory/profiles-and-storage.md", queryRes.RecommendedFiles);
        Assert.Contains("memory/backup-retention-and-restore.md", queryRes.RecommendedFiles);

        var verifyRes = await runner.RunAsync(new MarkdownCrystalRunRequest
        {
            RepositoryRoot = repoRoot,
            Name = "memory",
            VerifyLinks = true,
        });

        Assert.True(verifyRes.Ok, verifyRes.Error ?? string.Join("; ", verifyRes.MissingLinks.Select(m => $"{m.Path}: {m.Reason}")));
        Assert.Equal(MarkdownCrystalRunStatus.Succeeded, verifyRes.Status);
        Assert.False(verifyRes.CompiledOnFirstUse);
        Assert.True(verifyRes.VerifiedLinkCount >= 60, $"Expected 60+ verified links, got {verifyRes.VerifiedLinkCount}.");
        Assert.Empty(verifyRes.MissingLinks);
        Assert.Equal(0, verifyRes.LlmTokens);

        var sectionRes = await runner.RunAsync(new MarkdownCrystalRunRequest
        {
            RepositoryRoot = repoRoot,
            Name = "memory",
            Section = "git discipline",
        });
        Assert.True(sectionRes.Ok, sectionRes.Error);
        Assert.Contains(sectionRes.Sections, s => s.Heading.Equals("Git discipline", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CompilesAndQueriesRealRepositoryAgentsMdWithCleanDescription()
    {
        var repoRoot = FindSwarmMarshalRepoRoot();
        var doc = MarkdownCrystalCompiler.CompileFile(repoRoot, "AGENTS.md");

        Assert.Equal("agents", doc.Name);
        Assert.Equal(MarkdownCrystalKinds.Knowledge, doc.Kind);
        // AGENTS.md has `# Talavine agent instructions` followed directly by `## Start here` —
        // description must stop before the first ## subheading and fall back to the H1 heading!
        Assert.Equal("Talavine agent instructions", doc.Description);

        var store = new InMemoryMarkdownCrystalStore();
        await store.SaveAsync(repoRoot, doc);
        var runner = new MarkdownCrystalRunner(store);

        var res = await runner.RunAsync(new MarkdownCrystalRunRequest
        {
            RepositoryRoot = repoRoot,
            Name = "agents",
            Query = "persistence writer",
        });

        Assert.True(res.Ok, res.Error);
        Assert.Equal(0, res.LlmTokens);
        Assert.NotEmpty(res.MatchedRules);
        Assert.Contains(res.MatchedRules, r => r.Text.Contains("persistence writer", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DerivesCollisionFreeSlugAndParsesMultiColumnTableAndFrontmatter()
    {
        var root = CreateTempWorkspace();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "memory"));
            var mdPath = Path.Combine(root, "memory", "swarmcode.md");
            File.WriteAllText(mdPath, """
                ---
                description: Custom coding harness reference
                triggers: [swarmcode, coding harness]
                env:
                  - PATH
                ---
                # SwarmCode Architecture

                ## Services

                | Service | Layer | Purpose |
                | --- | --- | --- |
                | CodingCrystalService | SwarmCore.Coding | Learned procedures |
                | MarkdownCrystalRunner | SwarmCore.Coding | Markdown Crystals |

                ```json
                {"schemaVersion": "0.2", "zeroLlm": true}
                ```
                """);

            var doc = MarkdownCrystalCompiler.CompileFile(root, "memory/swarmcode.md");

            Assert.Equal("memory-swarmcode", doc.Name);
            Assert.Equal("Custom coding harness reference", doc.Description);
            Assert.Equal(["swarmcode", "coding harness"], doc.Triggers);
            Assert.Contains(doc.Checks, c => c.EnvSet == "PATH");
            var tbl = Assert.Single(doc.Data.Tables);
            Assert.Equal("services", tbl.Key);
            Assert.Null(tbl.KeyValueRows);
            Assert.NotNull(tbl.Rows);
            Assert.Equal(2, tbl.Rows!.Count);
            Assert.Equal("MarkdownCrystalRunner", tbl.Rows[1]["service"]);
            Assert.NotNull(doc.Data.JsonBlocks);
            Assert.Contains("services", doc.Data.JsonBlocks!.Keys);
        }
        finally
        {
            DeleteTempWorkspace(root);
        }
    }

    [Fact]
    public void FreshnessDetectsBothNewerMtimeAndBackdatedContentEdit()
    {
        var root = CreateTempWorkspace();
        try
        {
            var mdPath = Path.Combine(root, "guide.md");
            File.WriteAllText(mdPath, "# Guide\n\n- Rule one\n");
            var originalUtc = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(mdPath, originalUtc);

            var doc = MarkdownCrystalCompiler.CompileFile(root, "guide.md");
            var fresh = MarkdownCrystalRunner.CheckFreshness(doc, root);
            Assert.Equal(MarkdownCrystalFreshnessStatus.Fresh, fresh.Status);
            Assert.False(fresh.IsOlderThanSource);

            // Case 1: Same bytes, ONLY mtime bumped forward (+10s) -> Stale (Crystal is older than source .md)
            File.SetLastWriteTimeUtc(mdPath, originalUtc.AddSeconds(10));
            var staleMtime = MarkdownCrystalRunner.CheckFreshness(doc, root);
            Assert.Equal(MarkdownCrystalFreshnessStatus.Stale, staleMtime.Status);
            Assert.True(staleMtime.IsOlderThanSource);
            Assert.Contains("older than source", staleMtime.Reason, StringComparison.OrdinalIgnoreCase);

            // Case 2: Content edited AND mtime backdated to originalUtc -> Stale (SHA-256 mismatch!)
            File.WriteAllText(mdPath, "# Guide\n\n- Rule one UPDATED\n");
            File.SetLastWriteTimeUtc(mdPath, originalUtc);
            var staleHash = MarkdownCrystalRunner.CheckFreshness(doc, root);
            Assert.Equal(MarkdownCrystalFreshnessStatus.Stale, staleHash.Status);
            Assert.False(staleHash.IsOlderThanSource);
            Assert.NotEqual(staleHash.RecordedSha256, staleHash.ActualSha256);

            // Case 3: Source file deleted -> SourceMissing
            File.Delete(mdPath);
            var missing = MarkdownCrystalRunner.CheckFreshness(doc, root);
            Assert.Equal(MarkdownCrystalFreshnessStatus.SourceMissing, missing.Status);
        }
        finally
        {
            DeleteTempWorkspace(root);
        }
    }

    [Fact]
    public async Task AutoCompileOnFirstUseOnVsOffAndStaleRefreshPolicy()
    {
        var root = CreateTempWorkspace();
        try
        {
            var mdPath = Path.Combine(root, "ops.md");
            File.WriteAllText(mdPath, "# Ops Notes\n\n- Alpha baseline\n");

            // Auto-compile OFF: uncompiled file returns NotFound.
            var storeOff = new InMemoryMarkdownCrystalStore();
            var runnerOff = new MarkdownCrystalRunner(storeOff, new DefaultMarkdownCrystalPolicyProvider(autoCompileOnFirstUse: false));

            var notFound = await runnerOff.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                MarkdownFile = "ops.md",
                Query = "alpha",
            });
            Assert.False(notFound.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.NotFound, notFound.Status);
            Assert.Empty(await storeOff.ListAsync(root));

            // Auto-compile ON: first use compiles, second use reuses, edit auto-refreshes!
            var storeOn = new InMemoryMarkdownCrystalStore();
            var runnerOn = new MarkdownCrystalRunner(storeOn, new DefaultMarkdownCrystalPolicyProvider(autoCompileOnFirstUse: true));

            var first = await runnerOn.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                MarkdownFile = "ops.md",
                Query = "alpha",
            });
            Assert.True(first.Ok, first.Error);
            Assert.True(first.CompiledOnFirstUse);
            Assert.False(first.RecompiledBecauseStale);
            Assert.Single(first.MatchedRules);

            var second = await runnerOn.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                MarkdownFile = "ops.md",
                Query = "alpha",
            });
            Assert.True(second.Ok);
            Assert.False(second.CompiledOnFirstUse);
            Assert.False(second.RecompiledBecauseStale);

            // Modify source .md -> runnerOn auto-refreshes stale knowledge crystal!
            File.WriteAllText(mdPath, "# Ops Notes\n\n- Beta refreshed rule\n");
            var refreshed = await runnerOn.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = "ops",
                Query = "beta",
            });
            Assert.True(refreshed.Ok, refreshed.Error);
            Assert.True(refreshed.RecompiledBecauseStale);
            Assert.Contains(refreshed.MatchedRules, r => r.Text.Contains("Beta refreshed rule", StringComparison.Ordinal));

            // Now save into storeOff, edit file, and verify fail-closed StaleSource when AutoCompileOnFirstUse is OFF!
            var compiled = MarkdownCrystalCompiler.CompileFile(root, "ops.md");
            await storeOff.SaveAsync(root, compiled);
            File.WriteAllText(mdPath, "# Ops Notes\n\n- Gamma third edit\n");

            var staleDenied = await runnerOff.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = "ops",
                Query = "gamma",
                RecompileIfStale = false,
            });
            Assert.False(staleDenied.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.StaleSource, staleDenied.Status);
            Assert.Equal(MarkdownCrystalFreshnessStatus.Stale, staleDenied.Freshness?.Status);

            // Explicit RecompileIfStale = true succeeds even with AutoCompileOnFirstUse = false for knowledge crystal.
            var explicitRecompile = await runnerOff.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = "ops",
                Query = "gamma",
                RecompileIfStale = true,
            });
            Assert.True(explicitRecompile.Ok, explicitRecompile.Error);
            Assert.True(explicitRecompile.RecompiledBecauseStale);
            Assert.Contains(explicitRecompile.MatchedRules, r => r.Text.Contains("Gamma third edit", StringComparison.Ordinal));
        }
        finally
        {
            DeleteTempWorkspace(root);
        }
    }

    [Fact]
    public async Task ProceduralCrystalEnforcesApprovalConfirmationFreshnessAndScrubsOutput()
    {
        var root = CreateTempWorkspace();
        try
        {
            File.WriteAllText(Path.Combine(root, "hello.txt"), "hello world");
            var runbookPath = Path.Combine(root, "deploy-check.md");
            File.WriteAllText(runbookPath, """
                ---
                confirm: true
                env:
                  - DEPLOY_TARGET
                ---
                # Deploy Check

                Verify `hello.txt` and run diagnostics.

                ```bash
                cat hello.txt
                dotnet --info <suite>
                ```
                """);

            var store = new InMemoryMarkdownCrystalStore();
            var compiled = MarkdownCrystalCompiler.CompileFile(root, "deploy-check.md");
            Assert.Equal(MarkdownCrystalKinds.Steps, compiled.Kind);
            Assert.True(compiled.Confirm);
            Assert.Equal(2, compiled.Steps.Count);
            Assert.True(compiled.Inputs.ContainsKey("suite"));
            await store.SaveAsync(root, compiled);

            var capturedInvocations = new List<(string Exe, IReadOnlyList<string> Args)>();
            var envPresent = false;
            var runner = new MarkdownCrystalRunner(
                store,
                new DefaultMarkdownCrystalPolicyProvider(autoCompileOnFirstUse: true),
                processExecutor: (exe, args, wd, ct) =>
                {
                    capturedInvocations.Add((exe, args));
                    // Emit a synthetic secret in stdout to prove scrubbing.
                    return Task.FromResult((0, "ok token=sk-proj-abcdefghijklmnopqrstuvwxyz1234567890", ""));
                },
                isEnvPresent: name => name == "DEPLOY_TARGET" && envPresent);

            // 1. Fails closed without approval.
            var unapproved = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = "deploy-check",
                Arguments = new Dictionary<string, string> { ["suite"] = "smoke" },
            });
            Assert.False(unapproved.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.NotApproved, unapproved.Status);
            Assert.True(unapproved.RequiresApproval);
            Assert.False(string.IsNullOrWhiteSpace(unapproved.ContentSha256));
            Assert.Empty(capturedInvocations);

            // 2. Approve exact content SHA-256 -> hits ConfirmationRequired when Confirmed=false.
            await store.ApproveAsync(root, compiled.Name, unapproved.ContentSha256!);
            var needsConfirm = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = "deploy-check",
                Arguments = new Dictionary<string, string> { ["suite"] = "smoke" },
                Confirmed = false,
            });
            Assert.False(needsConfirm.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.ConfirmationRequired, needsConfirm.Status);

            // 3. Confirmed=true, but envSet check fails -> CheckFailed.
            var missingEnv = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = "deploy-check",
                Arguments = new Dictionary<string, string> { ["suite"] = "smoke" },
                Confirmed = true,
            });
            Assert.False(missingEnv.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.CheckFailed, missingEnv.Status);

            // 4. Dry-run validates without calling processExecutor.
            envPresent = true;
            var dryRun = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = "deploy-check",
                Arguments = new Dictionary<string, string> { ["suite"] = "smoke" },
                Confirmed = true,
                DryRun = true,
            });
            Assert.True(dryRun.Ok, dryRun.Error);
            Assert.Empty(capturedInvocations);

            // 5. Real execution succeeds, scrubs secret from output, 0 LLM tokens.
            var exec = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = "deploy-check",
                Arguments = new Dictionary<string, string> { ["suite"] = "smoke" },
                Confirmed = true,
            });
            Assert.True(exec.Ok, exec.Error);
            Assert.Equal(0, exec.LlmTokens);
            Assert.Equal(2, exec.StepOutputs.Count);
            Assert.Equal("hello world", exec.StepOutputs[0].Output);
            Assert.DoesNotContain("sk-proj-", exec.StepOutputs[1].Output, StringComparison.Ordinal);
            Assert.Contains("[redacted]", exec.StepOutputs[1].Output, StringComparison.Ordinal);
            Assert.Single(capturedInvocations);
            Assert.Equal("dotnet", capturedInvocations[0].Exe);
            Assert.Equal(["--info", "smoke"], capturedInvocations[0].Args);

            // 6. Modifying the procedural runbook MUST fail closed with StaleSource even when AutoCompileOnFirstUse=true and RecompileIfStale=true!
            File.AppendAllText(runbookPath, "\n# edited\n");
            var staleProc = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = "deploy-check",
                Arguments = new Dictionary<string, string> { ["suite"] = "smoke" },
                Confirmed = true,
                RecompileIfStale = true,
            });
            Assert.False(staleProc.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.StaleSource, staleProc.Status);
            Assert.Single(capturedInvocations); // Never executed modified steps!
        }
        finally
        {
            DeleteTempWorkspace(root);
        }
    }

    [Fact]
    public void RejectsSecretsPathTraversalProtectedPathsAndSymlinks()
    {
        var root = CreateTempWorkspace();
        var outsideDir = CreateTempWorkspace();
        try
        {
            // 1. Secret detection in prose / frontmatter / shell step.
            var secretMd = Path.Combine(root, "secret.md");
            File.WriteAllText(secretMd, "# Leak\n\nUse api_key=sk-proj-1234567890abcdefghijklmnopqrstuvwxyz for auth.\n");
            var secretEx = Assert.Throws<InvalidOperationException>(() => MarkdownCrystalCompiler.CompileFile(root, "secret.md"));
            Assert.Contains("Secret detected", secretEx.Message, StringComparison.OrdinalIgnoreCase);

            // 2. Path traversal outside repo root.
            var outsideMd = Path.Combine(outsideDir, "outside.md");
            File.WriteAllText(outsideMd, "# Outside\n\n- Not allowed\n");
            Assert.Throws<UnauthorizedAccessException>(() => MarkdownCrystalCompiler.CompileFile(root, "../outside.md"));
            Assert.Throws<UnauthorizedAccessException>(() => MarkdownCrystalCompiler.CompileFile(root, outsideMd));

            // 3. Protected path inside repo root.
            var protectedSubdir = Path.Combine(root, "private");
            Directory.CreateDirectory(protectedSubdir);
            var protectedMd = Path.Combine(protectedSubdir, "vault.md");
            File.WriteAllText(protectedMd, "# Vault\n\n- Internal\n");
            Assert.Throws<UnauthorizedAccessException>(() =>
                MarkdownCrystalCompiler.CompileFile(root, "private/vault.md", protectedPaths: [protectedSubdir]));

            // 4. .git metadata blocked.
            var gitDir = Path.Combine(root, ".git");
            Directory.CreateDirectory(gitDir);
            File.WriteAllText(Path.Combine(gitDir, "notes.md"), "# Git\n\n- Internal\n");
            Assert.Throws<UnauthorizedAccessException>(() => MarkdownCrystalCompiler.CompileFile(root, ".git/notes.md"));

            // 5. Non-markdown extension rejected.
            File.WriteAllText(Path.Combine(root, "notes.txt"), "# Not markdown\n");
            Assert.Throws<ArgumentException>(() => MarkdownCrystalCompiler.CompileFile(root, "notes.txt"));

            // 6. Reparse point / symlink rejected (try directory junction or symlink when OS permits).
            var linkedDir = Path.Combine(root, "linked-docs");
            var createdLink = TryCreateDirectoryLink(linkedDir, outsideDir);
            if (createdLink)
            {
                Assert.Throws<UnauthorizedAccessException>(() => MarkdownCrystalCompiler.CompileFile(root, "linked-docs/outside.md"));
            }
        }
        finally
        {
            DeleteTempWorkspace(root);
            DeleteTempWorkspace(outsideDir);
        }
    }

    [Fact]
    public async Task ToolsAndDiRegistrationWorkEndToEndAndQueryMdNeverExecutesShellSteps()
    {
        var root = CreateTempWorkspace();
        try
        {
            File.WriteAllText(Path.Combine(root, "README.md"), "# Project Guide\n\n- Use deterministic tests\n");
            File.WriteAllText(Path.Combine(root, "runbook.md"), """
                # Build Runbook

                - Always run tests before release.

                ```bash
                git status
                ```
                """);

            var services = new ServiceCollection();
            services.AddSwarmCoreAgent();
            services.AddOptions<CodingOptions>().Configure(o => o.RepositoryRoot = root);
            services.AddSwarmCoreMarkdownCrystals();

            using var sp = services.BuildServiceProvider();
            MarkdownCrystalToolRegistration.RegisterAll(sp);

            var codingOptions = sp.GetRequiredService<IOptions<CodingOptions>>().Value;
            Assert.Contains("crystals.query_md", codingOptions.AdditionalInstructions, StringComparison.Ordinal);

            var catalog = sp.GetRequiredService<ICapabilityCatalog>();
            var listTool = catalog.Get(MarkdownCrystalTools.ListToolId);
            var queryTool = catalog.Get(MarkdownCrystalTools.QueryMdToolId);
            var compileTool = catalog.Get(MarkdownCrystalTools.CompileMdToolId);
            var runTool = catalog.Get(MarkdownCrystalTools.RunToolId);

            Assert.NotNull(listTool);
            Assert.NotNull(queryTool);
            Assert.NotNull(compileTool);
            Assert.NotNull(runTool);
            Assert.Equal(ToolSideEffect.ReadOnly, listTool!.SideEffect);
            Assert.Equal(ToolSideEffect.ReadOnly, queryTool!.SideEffect);
            Assert.Equal(ToolSideEffect.WritesLocal, compileTool!.SideEffect);
            Assert.Equal(ToolSideEffect.Exec, runTool!.SideEffect);

            // Call crystals.query_md on README.md (auto-compiles and queries at 0 tokens).
            var queryRes = (MarkdownCrystalRunResult?)await queryTool.Invoke(
                new CrystalsQueryMdInput(MarkdownFile: "README.md", Query: "deterministic"),
                CancellationToken.None);
            Assert.NotNull(queryRes);
            Assert.True(queryRes!.Ok, queryRes.Error);
            Assert.True(queryRes.CompiledOnFirstUse);
            Assert.Equal(0, queryRes.LlmTokens);
            Assert.Single(queryRes.MatchedRules);

            // Call crystals.query_md on a procedural runbook: reads its rules safely WITHOUT executing steps!
            var runbookQueryRes = (MarkdownCrystalRunResult?)await queryTool.Invoke(
                new CrystalsQueryMdInput(MarkdownFile: "runbook.md", Query: "release"),
                CancellationToken.None);
            Assert.NotNull(runbookQueryRes);
            Assert.True(runbookQueryRes!.Ok, runbookQueryRes.Error);
            Assert.Empty(runbookQueryRes.StepOutputs);
            Assert.Single(runbookQueryRes.MatchedRules);

            // Call crystals.compile_md explicitly on runbook.md -> returns RequiresApproval = true.
            var compileRes = (CrystalsCompileToolResult?)await compileTool.Invoke(
                new CrystalsCompileMdInput(MarkdownFile: "runbook.md"),
                CancellationToken.None);
            Assert.NotNull(compileRes);
            Assert.True(compileRes!.Success, compileRes.Message);
            Assert.Equal(MarkdownCrystalKinds.Steps, compileRes.Kind);
            Assert.True(compileRes.RequiresApproval);

            // Call crystals.run on unapproved runbook -> fails closed with NotApproved.
            var runRes = (MarkdownCrystalRunResult?)await runTool.Invoke(
                new CrystalsRunInput(Name: "runbook"),
                CancellationToken.None);
            Assert.NotNull(runRes);
            Assert.False(runRes!.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.NotApproved, runRes.Status);

            // Call crystals.list and verify both compiled crystals and discovered .md files appear with Fresh status.
            var listRes = (CrystalsListToolResult?)await listTool.Invoke(
                new CrystalsListInput(IncludeMarkdownFiles: true),
                CancellationToken.None);
            Assert.NotNull(listRes);
            Assert.True(listRes!.Success, listRes.Message);
            Assert.Equal(2, listRes.Crystals.Count);
            Assert.All(listRes.Crystals, c => Assert.Equal(MarkdownCrystalFreshnessStatus.Fresh, c.Freshness?.Status));
            Assert.Contains("README.md", listRes.MarkdownFiles);
            Assert.Contains("runbook.md", listRes.MarkdownFiles);
        }
        finally
        {
            DeleteTempWorkspace(root);
        }
    }

    [Fact]
    public void CanonicalJsonSerializationAndSha256AreDeterministic()
    {
        var root = CreateTempWorkspace();
        try
        {
            File.WriteAllText(Path.Combine(root, "doc.md"), "# Doc\n\n- Item A\n");
            var doc = MarkdownCrystalCompiler.CompileFile(root, "doc.md");

            var json1 = MarkdownCrystalJson.Serialize(doc, indented: false);
            var roundtripped = MarkdownCrystalJson.Deserialize(json1);
            Assert.NotNull(roundtripped);

            var sha1 = MarkdownCrystalJson.ComputeContentSha256(doc);
            var sha2 = MarkdownCrystalJson.ComputeContentSha256(roundtripped!);

            Assert.Equal(64, sha1.Length);
            Assert.Equal(sha1, sha2);
        }
        finally
        {
            DeleteTempWorkspace(root);
        }
    }

    [Fact]
    public async Task ProceduralCrystalBlocksFlagInjectionPathTraversalAndShellIndirection()
    {
        var root = CreateTempWorkspace();
        try
        {
            File.WriteAllText(Path.Combine(root, "safe.md"), """
                # Tool Runbook

                ```bash
                git log -n 1 <target_path>
                ```
                """);
            File.WriteAllText(Path.Combine(root, "shell-escape.md"), """
                # Escape Runbook

                ```bash
                sh -c "echo pwn"
                ```
                """);
            File.WriteAllText(Path.Combine(root, "mutating.md"), """
                # Mutating Runbook

                ```bash
                git commit -m "msg"
                ```
                """);

            var store = new InMemoryMarkdownCrystalStore();
            var safeDoc = MarkdownCrystalCompiler.CompileFile(root, "safe.md");
            Assert.False(safeDoc.Writes);
            Assert.Equal("path", safeDoc.Inputs["target_path"].Type);
            await store.SaveAsync(root, safeDoc);
            await store.ApproveAsync(root, safeDoc.Name, MarkdownCrystalJson.ComputeContentSha256(safeDoc));

            var escapeDoc = MarkdownCrystalCompiler.CompileFile(root, "shell-escape.md");
            await store.SaveAsync(root, escapeDoc);
            await store.ApproveAsync(root, escapeDoc.Name, MarkdownCrystalJson.ComputeContentSha256(escapeDoc));

            var mutatingDoc = MarkdownCrystalCompiler.CompileFile(root, "mutating.md");
            Assert.True(mutatingDoc.Writes);

            var invoked = false;
            var runner = new MarkdownCrystalRunner(
                store,
                processExecutor: (_, _, _, _) =>
                {
                    invoked = true;
                    return Task.FromResult((0, "ok", ""));
                });

            // Flag injection in input blocked
            var flagRes = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = safeDoc.Name,
                Arguments = new Dictionary<string, string> { ["target_path"] = "--exec-path=/tmp" },
            });
            Assert.False(flagRes.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.Invalid, flagRes.Status);
            Assert.False(invoked);

            // Path traversal in path-typed input blocked
            var travRes = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = safeDoc.Name,
                Arguments = new Dictionary<string, string> { ["target_path"] = "../outside.txt" },
            });
            Assert.False(travRes.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.Invalid, travRes.Status);
            Assert.False(invoked);

            // POSIX shell indirection (sh -c) blocked
            var escRes = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = escapeDoc.Name,
            });
            Assert.False(escRes.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.Failed, escRes.Status);
            Assert.False(invoked);
        }
        finally
        {
            DeleteTempWorkspace(root);
        }
    }

    [Fact]
    public async Task VerifyLinksReportsMissingLinksAndSourceMissingFailsClosed()
    {
        var root = CreateTempWorkspace();
        try
        {
            File.WriteAllText(Path.Combine(root, "exists.md"), "# Exists\n");
            var indexPath = Path.Combine(root, "index.md");
            File.WriteAllText(indexPath, """
                # Index

                - Good: [Exists](exists.md)
                - Broken: [Missing](does-not-exist.md)
                """);

            var store = new InMemoryMarkdownCrystalStore();
            var runner = new MarkdownCrystalRunner(store);

            var verifyRes = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                MarkdownFile = "index.md",
                VerifyLinks = true,
            });
            Assert.False(verifyRes.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.CheckFailed, verifyRes.Status);
            Assert.Equal(1, verifyRes.VerifiedLinkCount);
            var missing = Assert.Single(verifyRes.MissingLinks);
            Assert.Equal("does-not-exist.md", missing.Path);

            // Inject secret into edited source -> auto-refresh fails closed with SecretDetected
            File.WriteAllText(indexPath, "# Index\n\n- Leak: token=ghp_1234567890abcdefghijklmnopqrstuvwxyz\n");
            var secretRefresh = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = "index",
                Query = "leak",
            });
            Assert.False(secretRefresh.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.SecretDetected, secretRefresh.Status);

            // Delete source file -> RunAsync fails closed with SourceMissing
            File.Delete(indexPath);
            var missingSource = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = "index",
                Query = "exists",
            });
            Assert.False(missingSource.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.SourceMissing, missingSource.Status);
        }
        finally
        {
            DeleteTempWorkspace(root);
        }
    }

    [Fact]
    public async Task ProceduralCrystalEnforcesCodingPermissionPolicyAndWritesConfirmation()
    {
        var root = CreateTempWorkspace();
        try
        {
            File.WriteAllText(Path.Combine(root, "exec-book.md"), """
                # Exec Book

                ```bash
                dotnet --version
                ```
                """);
            File.WriteAllText(Path.Combine(root, "git-read.md"), """
                # Git Read

                ```bash
                git status --short
                ```
                """);
            File.WriteAllText(Path.Combine(root, "git-write.md"), """
                # Git Write

                ```bash
                git add README.md
                ```
                """);

            var store = new InMemoryMarkdownCrystalStore();
            var execDoc = MarkdownCrystalCompiler.CompileFile(root, "exec-book.md");
            var gitReadDoc = MarkdownCrystalCompiler.CompileFile(root, "git-read.md");
            var gitWriteDoc = MarkdownCrystalCompiler.CompileFile(root, "git-write.md");
            Assert.True(gitWriteDoc.Writes);

            foreach (var d in new[] { execDoc, gitReadDoc, gitWriteDoc })
            {
                await store.SaveAsync(root, d);
                await store.ApproveAsync(root, d.Name, MarkdownCrystalJson.ComputeContentSha256(d));
            }

            var invoked = 0;
            CodingPermissionPolicy activePolicy = CodingPermissionPolicy.AutoNoRules;
            var runner = new MarkdownCrystalRunner(
                store,
                processExecutor: (_, _, _, _) =>
                {
                    invoked++;
                    return Task.FromResult((0, "ok", ""));
                },
                permissionPolicyResolver: (_, _) => Task.FromResult(activePolicy));

            // 1. Deny rule blocks shell.exec EVEN when IsUserInitiated=true and Confirmed=true!
            activePolicy = new CodingPermissionPolicy { Mode = CodingPermissionMode.Auto, Deny = ["shell.*"] };
            var deniedExec = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = execDoc.Name,
                IsUserInitiated = true,
                Confirmed = true,
            });
            Assert.False(deniedExec.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.NotApproved, deniedExec.Status);
            Assert.Contains("denied", deniedExec.Error ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, invoked);

            // 2. Deny rule on git.status blocks git status step!
            activePolicy = new CodingPermissionPolicy { Mode = CodingPermissionMode.Auto, Deny = ["git.status"] };
            var deniedGit = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = gitReadDoc.Name,
                IsUserInitiated = true,
            });
            Assert.False(deniedGit.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.NotApproved, deniedGit.Status);
            Assert.Equal(0, invoked);

            // 3. AskRisky blocks autonomous (IsUserInitiated=false) shell.exec, but allows IsUserInitiated=true!
            activePolicy = new CodingPermissionPolicy { Mode = CodingPermissionMode.AskRisky };
            var askRiskyAuto = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = execDoc.Name,
                IsUserInitiated = false,
            });
            Assert.False(askRiskyAuto.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.NotApproved, askRiskyAuto.Status);
            Assert.Equal(0, invoked);

            var askRiskyUser = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = execDoc.Name,
                IsUserInitiated = true,
            });
            Assert.True(askRiskyUser.Ok, askRiskyUser.Error);
            Assert.Equal(1, invoked);

            // 4. Ask mode blocks autonomous mutating git.add!
            activePolicy = new CodingPermissionPolicy { Mode = CodingPermissionMode.Ask };
            var askGitWrite = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = gitWriteDoc.Name,
                Confirmed = true,
                IsUserInitiated = false,
            });
            Assert.False(askGitWrite.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.NotApproved, askGitWrite.Status);
            Assert.Equal(1, invoked);

            // 5. Writes == true procedural crystal refuses autonomous execution without Confirmed or IsUserInitiated!
            activePolicy = CodingPermissionPolicy.AutoNoRules;
            var autoMutating = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = gitWriteDoc.Name,
                Confirmed = false,
                IsUserInitiated = false,
            });
            Assert.False(autoMutating.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.ConfirmationRequired, autoMutating.Status);
            Assert.Equal(1, invoked);

            var userMutating = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = gitWriteDoc.Name,
                Confirmed = false,
                IsUserInitiated = true,
            });
            Assert.True(userMutating.Ok, userMutating.Error);
            Assert.Equal(2, invoked);
        }
        finally
        {
            DeleteTempWorkspace(root);
        }
    }

    [Fact]
    public void RejectsWindowsAdsTrailingDotsSpacesSensitiveParentsAnd83ShortNames()
    {
        var root = CreateTempWorkspace();
        try
        {
            File.WriteAllText(Path.Combine(root, "guide.md"), "# Guide\n\n- Safe\n");
            File.WriteAllText(Path.Combine(root, "appsettings.Development.json"), "{\"Secret\":\"x\"}");
            Directory.CreateDirectory(Path.Combine(root, ".git"));
            File.WriteAllText(Path.Combine(root, ".git", "config"), "[core]\n");

            // 1. NTFS Alternate Data Streams (colon after drive letter) blocked.
            foreach (var ads in new[] { "guide.md::$DATA", "guide.md:hidden", "secret.pem::$DATA", "docs/notes.md:stream" })
            {
                Assert.False(
                    MarkdownCrystalSecurity.TryResolveConfinedPath(root, ads, null, out _, out _, out var err),
                    $"Expected ADS path '{ads}' to be rejected.");
                Assert.Contains("colon", err ?? "", StringComparison.OrdinalIgnoreCase);
            }

            // 2. Trailing dots and whitespace on any segment blocked.
            foreach (var trailing in new[] { ".git.", ".git./config", ".env ", ".env /notes.md", "guide.md ", "sub./guide.md" })
            {
                Assert.False(
                    MarkdownCrystalSecurity.TryResolveConfinedPath(root, trailing, null, out _, out _, out _),
                    $"Expected trailing dot/space path '{trailing}' to be rejected.");
            }

            // 3. Every sensitive parent directory segment blocked.
            foreach (var sensitive in new[]
                     {
                         ".ssh/notes.md",
                         ".aws/guide.md",
                         ".gnupg/readme.md",
                         ".kube/config.md",
                         ".docker/config.md",
                         ".env/notes.md",
                         "nested/.ssh/id.md",
                         "nested/.aws/creds.md",
                     })
            {
                var full = Path.Combine(root, sensitive.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, "# Sensitive\n\n- Nope\n");
                Assert.False(
                    MarkdownCrystalSecurity.TryResolveConfinedPath(root, sensitive, null, out _, out _, out _),
                    $"Expected sensitive parent path '{sensitive}' to be rejected.");
            }

            // 4. Windows 8.3 short names (if supported on current NTFS volume) expand before blocked check.
            if (OperatingSystem.IsWindows())
            {
                var appSettingsPath = Path.Combine(root, "appsettings.Development.json");
                var shortPath = TryGetWindowsShortPath(appSettingsPath);
                if (!string.IsNullOrEmpty(shortPath) && shortPath.Contains('~'))
                {
                    var shortName = Path.GetFileName(shortPath);
                    Assert.Equal("appsettings.Development.json", Path.GetFileName(SandboxPathResolver.CanonicalPath(shortPath)), ignoreCase: true);
                    Assert.False(
                        MarkdownCrystalSecurity.TryResolveConfinedPath(root, shortName, null, out _, out _, out _),
                        $"Expected Windows 8.3 short name '{shortName}' for appsettings.Development.json to be blocked.");
                }
            }
        }
        finally
        {
            DeleteTempWorkspace(root);
        }
    }

    [Fact]
    public async Task QueryMdIsTrulyReadOnlyInPlanAndAskModesAndRespectsAutoCompileOff()
    {
        var root = CreateTempWorkspace();
        try
        {
            var readmePath = Path.Combine(root, "README.md");
            File.WriteAllText(readmePath, "# Project\n\n- Use atomic persistence.\n");

            // 1. Plan mode: query_md compiles purely in-memory with 0 writes to store!
            var planStore = new InMemoryMarkdownCrystalStore();
            var planRunner = new MarkdownCrystalRunner(
                planStore,
                new DefaultMarkdownCrystalPolicyProvider(autoCompileOnFirstUse: true),
                isPlanModeProvider: () => true);

            var planRes = await planRunner.QueryKnowledgeOnlyAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                MarkdownFile = "README.md",
                Query = "atomic",
            });
            Assert.True(planRes.Ok, planRes.Error);
            Assert.True(planRes.CompiledOnFirstUse);
            Assert.Equal(0, planRes.LlmTokens);
            Assert.Single(planRes.MatchedRules);
            Assert.Empty(await planStore.ListAsync(root)); // 0 disk/store writes in plan mode!

            // 2. Ask mode: query_md compiles and refreshes purely in-memory with 0 writes to store!
            var askStore = new InMemoryMarkdownCrystalStore();
            var askRunner = new MarkdownCrystalRunner(
                askStore,
                new DefaultMarkdownCrystalPolicyProvider(autoCompileOnFirstUse: true),
                permissionPolicyResolver: (_, _) => Task.FromResult(new CodingPermissionPolicy { Mode = CodingPermissionMode.Ask }));

            var askRes = await askRunner.QueryKnowledgeOnlyAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                MarkdownFile = "README.md",
                Query = "atomic",
                IsUserInitiated = false,
            });
            Assert.True(askRes.Ok, askRes.Error);
            Assert.Equal(0, askRes.LlmTokens);
            Assert.Empty(await askStore.ListAsync(root)); // 0 writes under Ask mode!

            // 3. AutoCompileOnFirstUse == false: RecompileIfStale CANNOT override in QueryKnowledgeOnlyAsync!
            var offStore = new InMemoryMarkdownCrystalStore();
            var compiled = MarkdownCrystalCompiler.CompileFile(root, "README.md");
            await offStore.SaveAsync(root, compiled);
            File.WriteAllText(readmePath, "# Project\n\n- Updated rule.\n");
            File.SetLastWriteTimeUtc(readmePath, DateTime.UtcNow.AddSeconds(5));

            var offRunner = new MarkdownCrystalRunner(
                offStore,
                new DefaultMarkdownCrystalPolicyProvider(autoCompileOnFirstUse: false));

            var staleRes = await offRunner.QueryKnowledgeOnlyAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = "readme",
                Query = "updated",
                RecompileIfStale = true,
            });
            Assert.False(staleRes.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.StaleSource, staleRes.Status);
        }
        finally
        {
            DeleteTempWorkspace(root);
        }
    }

    [Fact]
    public async Task RejectsTableSecretsJwtVendorTokensAndPrefixedEnvAssignments()
    {
        var root = CreateTempWorkspace();
        try
        {
            // 1. 2-column table with credential key + real value rejected.
            File.WriteAllText(Path.Combine(root, "table-kv-secret.md"), """
                # Config

                | Setting | Value |
                | --- | --- |
                | API Key | prod_live_9876543210abcdef |
                """);
            Assert.Throws<InvalidOperationException>(() => MarkdownCrystalCompiler.CompileFile(root, "table-kv-secret.md"));

            // 2. 2-column table with credential key + placeholder allowed.
            File.WriteAllText(Path.Combine(root, "table-kv-placeholder.md"), """
                # Config

                | Setting | Value |
                | --- | --- |
                | API Key | `<your-api-key>` |
                | Token | `{{secret:github-token}}` |
                | Secret | `$APP_SECRET` |
                """);
            var placeholderDoc = MarkdownCrystalCompiler.CompileFile(root, "table-kv-placeholder.md");
            Assert.Equal("table-kv-placeholder", placeholderDoc.Name);

            // 3. N-column table with credential column rejected.
            File.WriteAllText(Path.Combine(root, "table-cols-secret.md"), """
                # Services

                | Service | Password | Env |
                | --- | --- | --- |
                | Redis | SuperSecretPass99! | prod |
                """);
            Assert.Throws<InvalidOperationException>(() => MarkdownCrystalCompiler.CompileFile(root, "table-cols-secret.md"));

            // 4. JWT, glpat-, npm_, pypi-, hf_, and prefixed *_API_KEY= all detected!
            var samples = new[]
            {
                string.Join(".", "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9", "eyJzdWIiOiIxMjM0NTY3ODkwIn0", "dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U"),
                "glpat-" + "abcdefghijklmnopqrstuvwxyz1234",
                "npm_ABCDEFGHIJKLMNOPQRSTUVWXYZ1234567890",
                "pypi-" + "AgEIcHlwaS5vcmcCJGYzNjU0MzIxLTAwMDAtMDAwMC0wMDAwLTAwMDAwMDAwMDAwMA",
                "hf_ABCDEFGHIJKLMNOPQRSTUVWXYZ1234567890",
                "STRIPE_API_KEY=" + "live_" + "abcdef1234567890",
            };

            for (var i = 0; i < samples.Length; i++)
            {
                var f = $"leak-{i}.md";
                File.WriteAllText(Path.Combine(root, f), $"# Leak {i}\n\n- Value: {samples[i]}\n");
                var ex = Assert.Throws<InvalidOperationException>(() => MarkdownCrystalCompiler.CompileFile(root, f));
                Assert.Contains("Secret detected", ex.Message, StringComparison.OrdinalIgnoreCase);
            }

            // 5. Step output containing JWT and glpat- is scrubbed!
            File.WriteAllText(Path.Combine(root, "echo-runbook.md"), """
                # Echo

                ```bash
                dotnet --info
                ```
                """);
            var store = new InMemoryMarkdownCrystalStore();
            var doc = MarkdownCrystalCompiler.CompileFile(root, "echo-runbook.md");
            await store.SaveAsync(root, doc);
            await store.ApproveAsync(root, doc.Name, MarkdownCrystalJson.ComputeContentSha256(doc));

            var runner = new MarkdownCrystalRunner(
                store,
                processExecutor: (_, _, _, _) => Task.FromResult((
                    0,
                    $"jwt={samples[0]} gitlab={samples[1]}",
                    "")));
            var res = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = doc.Name,
                IsUserInitiated = true,
            });
            Assert.True(res.Ok, res.Error);
            var outText = res.StepOutputs[0].Output;
            Assert.DoesNotContain("eyJhbGci", outText, StringComparison.Ordinal);
            Assert.DoesNotContain("glpat-", outText, StringComparison.Ordinal);
            Assert.Contains("[redacted]", outText, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempWorkspace(root);
        }
    }

    [Fact]
    public async Task HardensInputValidationShellValidatorPathHintsAndMutatingGitSubcommands()
    {
        var root = CreateTempWorkspace();
        try
        {
            // 1. Broadened path-hint detection for output/dest/destination/input/artifact.
            File.WriteAllText(Path.Combine(root, "paths.md"), """
                # Paths

                ```bash
                dotnet build <input_name> --output <output> --dest <dest> --to <destination> --pkg <artifact>
                ```
                """);
            var pathsDoc = MarkdownCrystalCompiler.CompileFile(root, "paths.md");
            foreach (var key in new[] { "input_name", "output", "dest", "destination", "artifact" })
            {
                Assert.True(pathsDoc.Inputs.TryGetValue(key, out var spec), $"Expected input '{key}'.");
                Assert.Equal("path", spec!.Type);
            }

            // 2. Expanded MutatingGitSubcommands all set Writes = true.
            foreach (var sub in new[] { "submodule", "worktree", "filter-branch", "gc", "prune", "config", "remote", "tag", "branch", "notes", "replace" })
            {
                var f = $"git-{sub}.md";
                File.WriteAllText(Path.Combine(root, f), $"# Git {sub}\n\n```bash\ngit {sub} test\n```\n");
                var gDoc = MarkdownCrystalCompiler.CompileFile(root, f);
                Assert.True(gDoc.Writes, $"Expected 'git {sub}' to set Writes = true.");
            }

            // 3. Hardened shell validator blocks bypasses while preserving benign git -C.
            foreach (var (exe, args) in new (string, string[])[]
                     {
                         ("bash", ["-lc", "echo pwn"]),
                         ("sh", ["-ec", "id"]),
                         ("zsh", ["-xc", "id"]),
                         ("ksh", ["-c", "id"]),
                         ("cmd", ["/c", "echo pwn"]),
                         ("cmd.exe", ["/cecho pwn"]),
                         ("cmd", ["/k", "dir"]),
                         ("cmd", ["/r", "whoami"]),
                         ("pwsh", ["evil.ps1"]),
                         ("powershell.exe", ["./script.ps1"]),
                         ("pwsh", ["Get-Process"]),
                         ("git", ["-c", "user.name=x", "status"]),
                         ("git", ["-cfoo=bar", "status"]),
                         ("git", ["submodule", "foreach", "id"]),
                     })
            {
                Assert.NotNull(MarkdownCrystalRunner.ValidateStepInvocation(exe, args));
            }
            Assert.Null(MarkdownCrystalRunner.ValidateStepInvocation("git", ["-C", "subdir", "status", "--short"]));

            // 3b. git -C <dir> <mutating subcommand> sets Writes = true, and validator blocks path escapes & attached interpreter flags.
            File.WriteAllText(Path.Combine(root, "git-dashc.md"), "# Git -C Commit\n\n```bash\ngit -C . commit -m test\n```\n");
            var dashCDoc = MarkdownCrystalCompiler.CompileFile(root, "git-dashc.md");
            Assert.True(dashCDoc.Writes, "Expected 'git -C . commit' to set Writes = true.");

            foreach (var (exe, args) in new (string, string[])[]
                     {
                         ("python", ["-Bc", "print(1)"]),
                         ("python3", ["-cprint(1)"]),
                         ("node", ["--eval=process.exit(0)"]),
                         ("node", ["-r", "fs"]),
                         ("node", ["--require=fs"]),
                         ("git", ["-C", "../outside", "status"]),
                         ("git", ["--git-dir=../outside/.git", "status"]),
                         ("git", ["--work-tree", "../outside", "status"]),
                     })
            {
                Assert.NotNull(MarkdownCrystalRunner.ValidateStepInvocation(exe, args, root));
            }
            Assert.Null(MarkdownCrystalRunner.ValidateStepInvocation("git", ["-C", ".", "status", "--short"], root));

            // 4. Input validation: leading '/', shell metachars, unsafe DefaultValue, unresolved placeholder, sensitive path input.
            File.WriteAllText(Path.Combine(root, "param.md"), """
                # Param Runbook

                ```bash
                git log -n 1 <target_path> <label>
                ```
                """);
            Directory.CreateDirectory(Path.Combine(root, ".git"));
            File.WriteAllText(Path.Combine(root, ".git", "config"), "[core]\n");

            var store = new InMemoryMarkdownCrystalStore();
            var paramDoc = MarkdownCrystalCompiler.CompileFile(root, "param.md");
            await store.SaveAsync(root, paramDoc);
            await store.ApproveAsync(root, paramDoc.Name, MarkdownCrystalJson.ComputeContentSha256(paramDoc));

            var invoked = false;
            var runner = new MarkdownCrystalRunner(
                store,
                processExecutor: (_, _, _, _) => { invoked = true; return Task.FromResult((0, "ok", "")); });

            // Leading '/' blocked.
            var slashRes = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = paramDoc.Name,
                Arguments = new Dictionary<string, string> { ["target_path"] = "param.md", ["label"] = "/c" },
            });
            Assert.Equal(MarkdownCrystalRunStatus.Invalid, slashRes.Status);

            // Shell metacharacters blocked.
            foreach (var bad in new[] { "a & b", "a|b", "a;b", "a>b", "a<b", "%PATH%", "$(id)", "`id`" })
            {
                var metaRes = await runner.RunAsync(new MarkdownCrystalRunRequest
                {
                    RepositoryRoot = root,
                    Name = paramDoc.Name,
                    Arguments = new Dictionary<string, string> { ["target_path"] = "param.md", ["label"] = bad },
                });
                Assert.Equal(MarkdownCrystalRunStatus.Invalid, metaRes.Status);
            }

            // Path-typed input targeting .git/config blocked even in git step.
            var gitPathRes = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = paramDoc.Name,
                Arguments = new Dictionary<string, string> { ["target_path"] = ".git/config", ["label"] = "ok" },
            });
            Assert.Equal(MarkdownCrystalRunStatus.Invalid, gitPathRes.Status);

            // Unsafe DefaultValue in spec is validated and rejected.
            var badDefaultDoc = paramDoc with
            {
                Name = "bad-default",
                Inputs = new Dictionary<string, MarkdownCrystalInputSpec>(StringComparer.Ordinal)
                {
                    ["target_path"] = new("path", Required: false, DefaultValue: "param.md"),
                    ["label"] = new("string", Required: false, DefaultValue: "--exec-path=/evil"),
                },
            };
            await store.SaveAsync(root, badDefaultDoc);
            await store.ApproveAsync(root, badDefaultDoc.Name, MarkdownCrystalJson.ComputeContentSha256(badDefaultDoc));
            var badDefRes = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = badDefaultDoc.Name,
            });
            Assert.Equal(MarkdownCrystalRunStatus.Invalid, badDefRes.Status);

            // Unresolved {{inputs.*}} remaining after binding is rejected.
            var unresolvedDoc = paramDoc with
            {
                Name = "unresolved-input",
                Inputs = new Dictionary<string, MarkdownCrystalInputSpec>(StringComparer.Ordinal),
            };
            await store.SaveAsync(root, unresolvedDoc);
            await store.ApproveAsync(root, unresolvedDoc.Name, MarkdownCrystalJson.ComputeContentSha256(unresolvedDoc));
            var unresolvedRes = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = unresolvedDoc.Name,
            });
            Assert.Equal(MarkdownCrystalRunStatus.Invalid, unresolvedRes.Status);
            Assert.Contains("unresolved", unresolvedRes.Error ?? "", StringComparison.OrdinalIgnoreCase);

            Assert.False(invoked);
        }
        finally
        {
            DeleteTempWorkspace(root);
        }
    }

    [Fact]
    public async Task RejectsMismatchedNameAndMarkdownFileAndTightensFreshnessAndSingleCharSlugs()
    {
        var root = CreateTempWorkspace();
        try
        {
            var aPath = Path.Combine(root, "a.md");
            var bPath = Path.Combine(root, "b.md");
            File.WriteAllText(aPath, "# Alpha\n\n- Rule A\n");
            File.WriteAllText(bPath, "# Beta\n\n- Rule B\n");

            // 1. Single-character stems produce collision-free md-a / md-b slugs!
            var docA = MarkdownCrystalCompiler.CompileFile(root, "a.md");
            var docB = MarkdownCrystalCompiler.CompileFile(root, "b.md");
            Assert.Equal("md-a", docA.Name);
            Assert.Equal("md-b", docB.Name);

            var store = new InMemoryMarkdownCrystalStore();
            await store.SaveAsync(root, docA);
            var runner = new MarkdownCrystalRunner(store);

            // 2. Providing Name='md-a' AND MarkdownFile='b.md' returns Invalid!
            var mismatch = await runner.RunAsync(new MarkdownCrystalRunRequest
            {
                RepositoryRoot = root,
                Name = "md-a",
                MarkdownFile = "b.md",
                Query = "rule",
            });
            Assert.False(mismatch.Ok);
            Assert.Equal(MarkdownCrystalRunStatus.Invalid, mismatch.Status);
            Assert.Contains("does not match", mismatch.Error ?? "", StringComparison.OrdinalIgnoreCase);

            // 3. Missing BOTH SourceLastWriteUtc and CompiledUtc -> Stale (not Fresh)!
            var noTimestampDoc = docA with
            {
                Source = docA.Source with { SourceLastWriteUtc = default, CompiledUtc = default },
            };
            var missingTsFreshness = MarkdownCrystalRunner.CheckFreshness(noTimestampDoc, root);
            Assert.Equal(MarkdownCrystalFreshnessStatus.Stale, missingTsFreshness.Status);
            Assert.True(missingTsFreshness.IsOlderThanSource);

            // 4. Tightened 50ms timestamp tolerance catches a 150ms mtime bump!
            var origTime = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(aPath, origTime);
            var freshDoc = MarkdownCrystalCompiler.CompileFile(root, "a.md");
            Assert.Equal(MarkdownCrystalFreshnessStatus.Fresh, MarkdownCrystalRunner.CheckFreshness(freshDoc, root).Status);

            File.SetLastWriteTimeUtc(aPath, origTime.AddMilliseconds(150));
            var stale150ms = MarkdownCrystalRunner.CheckFreshness(freshDoc, root);
            Assert.Equal(MarkdownCrystalFreshnessStatus.Stale, stale150ms.Status);
            Assert.True(stale150ms.IsOlderThanSource);
        }
        finally
        {
            DeleteTempWorkspace(root);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string lpszLongPath, StringBuilder lpszShortPath, uint cchBuffer);

    private static string? TryGetWindowsShortPath(string longPath)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var sb = new StringBuilder(1024);
        var len = GetShortPathNameW(longPath, sb, (uint)sb.Capacity);
        return len > 0 && len < sb.Capacity ? sb.ToString() : null;
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception)
        {
            if (!OperatingSystem.IsWindows())
                return false;
            try
            {
                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                });
                p?.WaitForExit(5000);
                return p is not null && p.ExitCode == 0 && Directory.Exists(linkPath);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
