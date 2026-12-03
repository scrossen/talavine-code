using System.Text;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.Context;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Context;
using SwarmCore.Coding.History;
using SwarmCore.Coding.Prompting;
using SwarmCore.Knowledge;

namespace SwarmCore.Coding.Tests;

public sealed class CodingContextEngineTests : IDisposable
{
    private readonly string _root;

    public CodingContextEngineTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "swarmcode-ctx-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task LiveMarkdownEdits_AndDeletions_AreReflectedImmediatelyOnNextQuery()
    {
        var docPath = WriteFile("docs/release-rules.md", """
            # Release Rules
            ## Packaging
            Label every package with marker `INITIAL-RELEASE-TAG-V1`.
            """);

        var options = Options.Create(new CodingOptions { RepositoryRoot = _root });
        var engine = new CodingContextPackEngine(new CodingMarkdownCache(), options);

        var first = await engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = _root,
            Query = "What marker is used for release packaging?"
        });

        Assert.False(first.HasBlockingAuditFailure);
        Assert.Contains(first.Items, i => i.Text.Contains("INITIAL-RELEASE-TAG-V1", StringComparison.Ordinal));
        var firstSha = Assert.Single(first.Sources).SourceVersion;
        Assert.False(string.IsNullOrWhiteSpace(firstSha));

        // Editors, restore tools and coarse filesystems can retain the previous size and mtime.
        var mtime = File.GetLastWriteTimeUtc(docPath);
        var original = await File.ReadAllTextAsync(docPath);
        await File.WriteAllTextAsync(docPath, original.Replace("INITIAL-RELEASE-TAG-V1", "UPDATED-RELEASE-TAG-V2", StringComparison.Ordinal), Encoding.UTF8);
        File.SetLastWriteTimeUtc(docPath, mtime);

        var second = await engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = _root,
            Query = "What marker is used for release packaging?"
        });

        Assert.Contains(second.Items, i => i.Text.Contains("UPDATED-RELEASE-TAG-V2", StringComparison.Ordinal));
        Assert.DoesNotContain(second.Items, i => i.Text.Contains("INITIAL-RELEASE-TAG-V1", StringComparison.Ordinal));
        Assert.NotEqual(firstSha, Assert.Single(second.Sources).SourceVersion);

        // Delete the markdown file on disk — it must disappear immediately.
        File.Delete(docPath);

        var third = await engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = _root,
            Query = "What marker is used for release packaging?"
        });

        Assert.Empty(third.Items);
        Assert.Empty(third.Sources);
    }

    [Fact]
    public async Task MultiLaneSearch_FindsMarkdownSkillsChatsAndWorkspaceFiles_WithBoundedWireBudget()
    {
        WriteFile("memory/auth-policy.md", """
            # Auth Policy
            Use PKCE loopback listener on 127.0.0.1 for desktop OAuth flows.
            """);
        WriteFile(".swarmcode/skills/oauth-debug/SKILL.md", """
            ---
            name: oauth-debug
            description: Diagnose PKCE OAuth loopback timeouts on desktop.
            ---
            # OAuth Debug Skill
            Inspect `OAuthLoopbackListener.cs` and confirm port binding uses 127.0.0.1.
            """);
        WriteFile("src/Auth/OAuthLoopbackListener.cs", "namespace Auth; public sealed class OAuthLoopbackListener { }");

        var chats = new StaticHistorySource(
        [
            new HistorySessionDocument(
                "sess-past", "Debug OAuthLoopbackListener PKCE timeout", _root,
                new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc),
                new DateTime(2026, 11, 20, 10, 15, 0, DateTimeKind.Utc),
                [new HistoryTurn(Guid.NewGuid(),
                    "Why did OAuthLoopbackListener fail with PKCE?",
                    "Binding to 127.0.0.1 with a 45s timeout fixed the hang.",
                    new DateTime(2026, 11, 20, 10, 5, 0, DateTimeKind.Utc),
                    new DateTime(2026, 11, 20, 10, 6, 0, DateTimeKind.Utc))]),
            new HistorySessionDocument(
                "sess-active", "Current active session", _root,
                new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
                new DateTime(2026, 12, 1, 10, 5, 0, DateTimeKind.Utc),
                [new HistoryTurn(Guid.NewGuid(),
                    "OAuthLoopbackListener PKCE question in active session",
                    "Should never echo current session.",
                    new DateTime(2026, 12, 1, 10, 1, 0, DateTimeKind.Utc),
                    null)])
        ]);

        var options = Options.Create(new CodingOptions
        {
            RepositoryRoot = _root,
            ContextEngine = new CodingContextEngineOptions { MaxWireTokens = 1_500 }
        });
        var engine = new CodingContextPackEngine(new CodingMarkdownCache(), options, chats);

        var pack = await engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = _root,
            Query = "How does OAuthLoopbackListener handle PKCE timeout?",
            ConversationId = "sess-active"
        });

        Assert.False(pack.HasBlockingAuditFailure);
        Assert.True(pack.WireCharacters <= 1_500 * 4);
        Assert.Contains(pack.Sources, s => s.Kind == "markdown" && s.RecordId == "memory/auth-policy.md");
        Assert.Contains(pack.Sources, s => s.Kind == "skill" && s.RecordId == "oauth-debug");
        Assert.Contains(pack.Sources, s => s.Kind == "chat" && s.RecordId == "sess-past");
        Assert.DoesNotContain(pack.Sources, s => s.Kind == "chat" && s.RecordId == "sess-active");
        Assert.Contains(pack.Sources, s => s.Kind == "workspace-file" && s.RecordId == "src/Auth/OAuthLoopbackListener.cs");
    }

    [Fact]
    public async Task ToggleOnOff_AndUnattendedChatGuard_WorkImmediately()
    {
        WriteFile("docs/deploy.md", "# Deploy\nAlways run `dotnet test` before packaging releases.");
        var chats = new StaticHistorySource(
        [
            new HistorySessionDocument(
                "sess-deploy", "Deploy packaging checklist", _root,
                new DateTime(2026, 11, 21, 9, 0, 0, DateTimeKind.Utc),
                new DateTime(2026, 11, 21, 9, 10, 0, DateTimeKind.Utc),
                [new HistoryTurn(Guid.NewGuid(), "How do we package deploy releases?", "Run dotnet test first.", DateTime.UtcNow, DateTime.UtcNow)])
        ]);

        var toggle = new SwitchableAvailability(enabled: false);
        var opts = Options.Create(new CodingOptions { RepositoryRoot = _root });
        var engine = new CodingContextPackEngine(new CodingMarkdownCache(), opts, chats);
        var injector = new CodingContextEngineInjector(engine, opts, toggle);

        var req = new ContextInjectionRequest("conv-1", "How do we package deploy releases?", Guid.NewGuid(), WorkspaceRoot: _root);

        // OFF -> zero injection.
        Assert.Null(await injector.BuildAsync(req));

        // Flip ON -> cited prompt block injected immediately without rebuilding DI.
        toggle.Enabled = true;
        var observed = new List<ContextSourceView>();
        var block = await injector.BuildAsync(req with { ObserveSource = observed.Add });
        Assert.NotNull(block);
        Assert.Contains("<coding-context-pack", block, StringComparison.Ordinal);
        Assert.Contains("docs/deploy.md", block, StringComparison.Ordinal);
        Assert.Contains(observed, o => o.Kind == "ContextEngine:chat");

        // Unattended turn -> chats excluded, markdown still allowed.
        var unattendedObserved = new List<ContextSourceView>();
        var unattendedBlock = await injector.BuildAsync(req with { UnattendedAgentTurn = true, ObserveSource = unattendedObserved.Add });
        Assert.NotNull(unattendedBlock);
        Assert.DoesNotContain(unattendedObserved, o => o.Kind == "ContextEngine:chat");
        Assert.Contains(unattendedObserved, o => o.Kind == "ContextEngine:markdown");

        // Config master switch OFF -> returns null even when runtime toggle is ON.
        var disabledOpts = Options.Create(new CodingOptions
        {
            RepositoryRoot = _root,
            ContextEngine = new CodingContextEngineOptions { Enabled = false }
        });
        var disabledInjector = new CodingContextEngineInjector(engine, disabledOpts, toggle);
        Assert.Null(await disabledInjector.BuildAsync(req));
    }

    [Fact]
    public async Task RetrievalBenchmarkRunner_MeasuresRecallPrecisionDecoysAndLiveEditFreshness()
    {
        WriteFile("docs/invoice.md", "# Invoice Export\nRequired columns: invoice_id,subtotal_cents,currency_code.\n");
        WriteFile("docs/gardening.md", "# Gardening\nWater ferns every Thursday.\n");

        var opts = Options.Create(new CodingOptions { RepositoryRoot = _root });
        var engine = new CodingContextPackEngine(new CodingMarkdownCache(), opts);

        var report = await CodingContextBenchmarkRunner.RunRetrievalAsync(
            engine,
            _root,
            "unit-test-corpus",
            [
                new CodingContextRetrievalCase(
                    "invoice-columns", "development",
                    "What columns are required for invoice export?",
                    ["docs/invoice.md"], [], ["docs/gardening.md"],
                    ExpectedSnippetSubstring: "subtotal_cents"),
                new CodingContextRetrievalCase(
                    "invoice-live-edit", "held-out",
                    "What audit header is required for invoice export?",
                    ["docs/invoice.md"], [], ["docs/gardening.md"],
                    ExpectedSnippetSubstring: "X-INVOICE-AUDIT-99",
                    LiveEditRelativePath: "docs/invoice.md",
                    LiveEditAppendText: "## Audit Header\nAlways include header `X-INVOICE-AUDIT-99`.")
            ],
            opts.Value.ContextEngine);

        Assert.True(report.AllPassed);
        Assert.Equal(2, report.Splits.Count);
        var markdown = report.ToMarkdown();
        Assert.Contains("Context Engine Retrieval & Freshness Benchmark", markdown, StringComparison.Ordinal);
        Assert.Contains("`held-out`", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AutomaticContextRespectsFileSelectionsAndProjectHistoryScope()
    {
        WriteFile("docs/orchid-retained.md", "# Orchid cutover\nThe approved release batch is SILVER_LARK_271.");
        WriteFile("docs/orchid-excluded.md", "# Orchid cutover\nThe excluded release batch is GRAY_WREN_259.");
        WriteFile("docs/orchid-secret.md", "# Orchid cutover\napi_key=\"fake-sensitive-orchid-fixture\"");
        WriteFile(".env.orchid-cutover", "ORCHID_CUTOVER=unavailable");
        var now = DateTime.UtcNow;
        var otherRoot = Path.Combine(_root, "outside", Path.GetFileName(_root));
        var chats = new StaticHistorySource([
            new("same", "Orchid cutover", _root, now, now, [new(null, "Orchid cutover plan", "LOCAL_IRIS_99", now, now)]),
            new("other", "Orchid cutover", otherRoot, now, now, [new(null, "Orchid cutover plan", "EXTERNAL_HAZEL_22", now, now)])
        ]);
        var options = Options.Create(new CodingOptions { RepositoryRoot = _root });
        var engine = new CodingContextPackEngine(new CodingMarkdownCache(), options, chats);
        var request = new CodingContextQueryRequest
        {
            WorkspaceRoot = _root,
            Query = "What is the Orchid cutover release batch?",
            SuppliedSources = [new("File", null, "docs/orchid-excluded.md", "Excluded", 0)]
        };
        var pack = await engine.BuildAsync(request);
        Assert.Contains(pack.Sources, source => source.RecordId == "docs/orchid-retained.md");
        Assert.Contains(pack.Sources, source => source.RecordId == "same");
        Assert.DoesNotContain(pack.Sources, source => source.RecordId is "docs/orchid-secret.md" or "docs/orchid-excluded.md" or "other" or ".env.orchid-cutover");

        var privatePack = await engine.BuildAsync(request with { SuppressSavedChats = true });
        Assert.DoesNotContain(privatePack.Sources, source => source.Kind == "chat");
    }

    [Fact]
    public async Task Layer1_RetrievalPolicy_SkipsGeneralKnowledgeAndAcks_WhileKeepingCodingQueriesEligible()
    {
        // Encyclopedic general knowledge -> skipped with zero engine calls.
        Assert.False(CodingContextRetrievalPolicy.Evaluate("What is the boiling point of water at sea level?").ShouldRetrieve);
        Assert.False(CodingContextRetrievalPolicy.Evaluate("How many ounces are in a pound?").ShouldRetrieve);
        Assert.False(CodingContextRetrievalPolicy.Evaluate("What is the capital of France?").ShouldRetrieve);

        // Trivial conversational acknowledgements -> skipped.
        Assert.False(CodingContextRetrievalPolicy.Evaluate("thanks").ShouldRetrieve);
        Assert.False(CodingContextRetrievalPolicy.Evaluate("sounds good!").ShouldRetrieve);
        Assert.False(CodingContextRetrievalPolicy.Evaluate("LGTM, go ahead").ShouldRetrieve);
        Assert.False(CodingContextRetrievalPolicy.Evaluate("continue").ShouldRetrieve);

        // Code anchors, file paths, quoted phrases, first-person workflow & repo terms -> always eligible.
        Assert.True(CodingContextRetrievalPolicy.Evaluate("What is the difference between CodingContextPackEngine and TalavineContextEngine?").ShouldRetrieve);
        Assert.True(CodingContextRetrievalPolicy.Evaluate("How do we package deploy releases?").ShouldRetrieve);
        Assert.True(CodingContextRetrievalPolicy.Evaluate("What token is used for release signing?").ShouldRetrieve);
        Assert.True(CodingContextRetrievalPolicy.Evaluate("Inspect docs/release-rules.md").ShouldRetrieve);
        Assert.True(CodingContextRetrievalPolicy.Evaluate("Find \"Release Signing Policy\" in the repo").ShouldRetrieve);
        Assert.True(CodingContextRetrievalPolicy.Evaluate("Explain `subtotal_cents`").ShouldRetrieve);

        // Verify the injector never even invokes ICodingContextPackEngine on skipped turns.
        var spy = new CountingContextPackEngine();
        var opts = Options.Create(new CodingOptions { RepositoryRoot = _root });
        var injector = new CodingContextEngineInjector(spy, opts);

        var skipped = await injector.BuildAsync(new ContextInjectionRequest(
            "conv-gk", "What is the boiling point of water at sea level?", Guid.NewGuid(), WorkspaceRoot: _root));
        Assert.Null(skipped);
        Assert.Equal(0, spy.Calls);

        var ackSkipped = await injector.BuildAsync(new ContextInjectionRequest(
            "conv-ack", "Thanks, sounds good!", Guid.NewGuid(), WorkspaceRoot: _root));
        Assert.Null(ackSkipped);
        Assert.Equal(0, spy.Calls);
    }

    [Fact]
    public async Task Layer2_AbsentNonceAndQuotedPhrase_FailClosed_WhileExactQuotedSubjectRanksFirst()
    {
        WriteFile("docs/noise-a.md", "# Release Point Level\nRelease token config notes and point level defaults.\n");
        WriteFile("docs/noise-b.md", "# Release Config\nRelease pipeline level notes for config verification.\n");
        WriteFile("docs/target.md", "# Café — Release Signing Policy\nUse the “Café — Release Signing Policy” checklist before shipping.\n");

        var opts = Options.Create(new CodingOptions { RepositoryRoot = _root });
        var engine = new CodingContextPackEngine(new CodingMarkdownCache(), opts);

        // Absent literal nonce must fail closed to an empty, certified pack even when other words match.
        var noncePack = await engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = _root,
            Query = "What release config token does Qlazvornith-6248 require?"
        });
        Assert.Empty(noncePack.Items);
        Assert.Empty(noncePack.Sources);
        Assert.False(noncePack.HasBlockingAuditFailure);

        // Quoted phrase with curly quotes/diacritics/dash normalization ranks the exact doc #1 and drops noise.
        var quotedPack = await engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = _root,
            Query = "Find \"Cafe - Release Signing Policy\""
        });
        Assert.False(quotedPack.HasBlockingAuditFailure);
        Assert.NotEmpty(quotedPack.Items);
        Assert.Equal("docs/target.md", quotedPack.Sources[0].RecordId);
        Assert.DoesNotContain(quotedPack.Sources, s => s.RecordId is "docs/noise-a.md" or "docs/noise-b.md");

        // Absent quoted phrase fails closed to empty.
        var missingQuotedPack = await engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = _root,
            Query = "Find \"Nonexistent Quantum Policy\""
        });
        Assert.Empty(missingQuotedPack.Items);
        Assert.Empty(missingQuotedPack.Sources);
        Assert.False(missingQuotedPack.HasBlockingAuditFailure);
    }

    [Fact]
    public async Task Layer2And3_CorpusIdfSnapshot_ReusesInvertedIndex_AndBlocksGenericWordLeaks()
    {
        // Create 8 workspace docs that all mention high-frequency words ("point", "level", "config", "default")
        // plus one doc with a rare domain term ("kestrel").
        for (var i = 1; i <= 8; i++)
        {
            WriteFile($"docs/common-{i}.md",
                $"# Common Point {i}\nDefault config point and level settings for module {i}.\n");
        }
        WriteFile("docs/kestrel-tuning.md",
            "# Kestrel Tuning\nConfigure Kestrel HTTP/2 keepalive point and level defaults.\n");

        var cache = new CodingMarkdownCache();
        var snap1 = cache.GetWorkspaceCorpus(_root, maxFiles: 100, maxFileBytes: 64 * 1024);
        var snap2 = cache.GetWorkspaceCorpus(_root, maxFiles: 100, maxFileBytes: 64 * 1024);
        Assert.Same(snap1, snap2);
        Assert.True(snap1.IsCompleteCorpus);
        Assert.Equal(9, snap1.AllSections.Count);

        var freqs = snap1.BuildTermFrequencies(["point", "level", "kestrel", "Qlazvornith"]);
        Assert.True(freqs.IsCompleteCorpus);
        Assert.True(freqs.InverseDocumentFrequency("kestrel") > freqs.InverseDocumentFrequency("point"));
        Assert.True(freqs.IsConfirmedAbsent("Qlazvornith"));

        // Truncated scan must report IsCompleteCorpus == false so absent terms are not falsely confirmed absent.
        var truncated = cache.GetWorkspaceCorpus(_root, maxFiles: 3, maxFileBytes: 64 * 1024);
        Assert.False(truncated.IsCompleteCorpus);
        Assert.False(truncated.BuildTermFrequencies(["Qlazvornith"]).IsConfirmedAbsent("Qlazvornith"));

        // Unanchored general-knowledge query hitting only ubiquitous words ("point", "level") fails closed via corpus IDF.
        var opts = Options.Create(new CodingOptions { RepositoryRoot = _root });
        var engine = new CodingContextPackEngine(cache, opts);
        var leakPack = await engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = _root,
            Query = "What is the boiling point of water at sea level?"
        });
        Assert.Empty(leakPack.Items);
        Assert.Empty(leakPack.Sources);
        Assert.False(leakPack.HasBlockingAuditFailure);

        // Rare-term coding query still ranks the rare doc #1.
        var rarePack = await engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = _root,
            Query = "How do we configure Kestrel keepalive defaults?"
        });
        Assert.False(rarePack.HasBlockingAuditFailure);
        Assert.NotEmpty(rarePack.Sources);
        Assert.Equal("docs/kestrel-tuning.md", rarePack.Sources[0].RecordId);
    }

    [Fact]
    public async Task Layer4_AuditorAndDeterministicRepair_CleanOffTopicPacks_AndKeepProvenanceDefectsFailClosed()
    {
        var auditor = new CodingContextPackAuditor();
        var repair = CodingContextPackRepairService.Instance;
        var req = new ContextPackRequest
        {
            Purpose = "coding-turn",
            Audience = "coding-agent",
            Query = "Find \"Release Signing Policy\""
        };

        // 1. Mixed pack (one grounded + one off-topic) -> auditor flags off-topic; repair prunes it cleanly.
        var mixedPack = new ContextPack
        {
            Purpose = "coding-turn",
            Audience = "coding-agent",
            Items =
            [
                new ContextItem { Id = "good", Kind = "coding-markdown", Text = "Release Signing Policy uses key V2.", Relevance = 0.9, SourceIds = ["s-good"] },
                new ContextItem { Id = "noise", Kind = "coding-markdown", Text = "Gardening schedule for Thursday ferns.", Relevance = 0.5, SourceIds = ["s-noise"] }
            ],
            Sources =
            [
                new ContextSource { Id = "s-good", Kind = "markdown", Title = "docs/release.md" },
                new ContextSource { Id = "s-noise", Kind = "markdown", Title = "docs/gardening.md" }
            ]
        };

        var mixedAudit = auditor.Audit(req, mixedPack, null);
        Assert.True(mixedAudit.ShouldAttemptRepair);
        Assert.Contains(mixedAudit.Issues, i => i.Code == "off-topic-coding-evidence" && i.ItemId == "noise");

        var repairedMixed = await repair.RepairAsync(req, mixedPack, mixedAudit);
        var postMixedAudit = auditor.Audit(req, repairedMixed, null);
        Assert.True(postMixedAudit.Passed);
        Assert.Single(repairedMixed.Items);
        Assert.Equal("good", repairedMixed.Items[0].Id);
        Assert.Single(repairedMixed.Sources);
        Assert.Equal("s-good", repairedMixed.Sources[0].Id);

        // 2. 100% off-topic pack with ZERO structural Critical defects -> deterministic cleanup empties it cleanly.
        var allOffTopic = new ContextPack
        {
            Purpose = "coding-turn",
            Audience = "coding-agent",
            Items = [new ContextItem { Id = "noise", Kind = "coding-markdown", Text = "Gardening schedule for Thursday ferns.", Relevance = 0.5, SourceIds = ["s-noise"] }],
            Sources = [new ContextSource { Id = "s-noise", Kind = "markdown", Title = "docs/gardening.md" }]
        };
        var allOffAudit = auditor.Audit(req, allOffTopic, null);
        Assert.False(allOffAudit.Passed);
        Assert.Contains(allOffAudit.Issues, i => i.Code == "missing-quoted-anchor");

        var emptied = await repair.RepairAsync(req, allOffTopic, allOffAudit);
        var postEmptiedAudit = auditor.Audit(req, emptied, null);
        Assert.Empty(emptied.Items);
        Assert.Empty(emptied.Sources);
        Assert.True(postEmptiedAudit.Passed);

        // 3. Structural/provenance Critical defect (item-without-source) MUST NOT be masked by emptying the pack.
        var brokenProvenance = new ContextPack
        {
            Purpose = "coding-turn",
            Audience = "coding-agent",
            Items = [new ContextItem { Id = "bad", Kind = "coding-markdown", Text = "Release Signing Policy", Relevance = 0.9, SourceIds = [] }],
            Sources = []
        };
        var brokenAudit = auditor.Audit(req, brokenProvenance, null);
        Assert.False(brokenAudit.Passed);
        Assert.Contains(brokenAudit.Issues, i => i.Code == "item-without-source");

        var afterRepair = await repair.RepairAsync(req, brokenProvenance, brokenAudit);
        var postBrokenAudit = auditor.Audit(req, afterRepair, null);
        Assert.False(postBrokenAudit.Passed);
        Assert.NotEmpty(afterRepair.Items);
        Assert.True((afterRepair with { Audit = postBrokenAudit }).HasBlockingAuditFailure);
    }

    [Fact]
    public async Task ContextSearchTool_FailsClosedOnBlockingAuditFailure_AndSystemPromptMentionsContextEngine()
    {
        var prompt = CodingSystemPrompt.Build(new CodingOptions { RepositoryRoot = _root });
        Assert.Contains("<coding-context-pack>", prompt, StringComparison.Ordinal);
        Assert.Contains("context.search", prompt, StringComparison.Ordinal);

        var blockedPack = new ContextPack
        {
            Purpose = "context-search-tool",
            Audience = "coding-agent",
            Items = [new ContextItem { Id = "bad", Kind = "coding-markdown", Text = "Uncertified item", Relevance = 0.9, SourceIds = ["s1"] }],
            Sources = [new ContextSource { Id = "s1", Kind = "markdown", Title = "docs/a.md" }],
            Audit = new ContextPackAuditResult { Passed = false, Score = 0.0 }
        };

        var tool = CodingContextTools.CreateSearchTool(
            new FixedPackEngine(blockedPack),
            workspaceRoot: () => _root,
            options: () => new CodingOptions { RepositoryRoot = _root });

        var raw = await tool.Invoke(new CodingContextSearchInput { Query = "test query" }, CancellationToken.None);
        var output = Assert.IsType<CodingContextSearchOutput>(raw);
        Assert.Equal("audit-blocked", output.Status);
        Assert.Empty(output.Hits);
    }

    [Fact]
    public async Task WorkspaceFilesLane_CachedDirectoryInventory_ReflectsAddedRelocatedAndDeletedFilesImmediately()
    {
        var initialPath = WriteFile("src/Payments/LedgerReconciler.cs", "namespace Payments; public sealed class LedgerReconciler { }");
        var paymentsDir = Path.GetDirectoryName(initialPath)!;
        var srcDir = Path.GetDirectoryName(paymentsDir)!;

        // Backdate directory timestamps so the first query caches them as stable warm entries.
        var stableTime = DateTime.UtcNow.AddMinutes(-5);
        Directory.SetLastWriteTimeUtc(paymentsDir, stableTime);
        Directory.SetLastWriteTimeUtc(srcDir, stableTime);
        Directory.SetLastWriteTimeUtc(_root, stableTime);

        var opts = Options.Create(new CodingOptions { RepositoryRoot = _root });
        var engine = new CodingContextPackEngine(new CodingMarkdownCache(), opts);

        async Task<ContextPack> QueryAsync(string query) => await engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = _root,
            Query = query,
            OnlyLanes = new HashSet<string>([CodingContextLaneNames.WorkspaceFiles], StringComparer.OrdinalIgnoreCase)
        });

        // Cold query populates the directory cache; second query exercises the warm cached path.
        var cold = await QueryAsync("Inspect LedgerReconciler");
        Assert.Contains(cold.Sources, s => s.RecordId == "src/Payments/LedgerReconciler.cs");

        var warm = await QueryAsync("Inspect LedgerReconciler");
        Assert.Contains(warm.Sources, s => s.RecordId == "src/Payments/LedgerReconciler.cs");

        // 1. Newly added file in a previously cached directory is detected immediately.
        var addedPath = WriteFile("src/Payments/LedgerRetryPolicy.cs", "namespace Payments; public sealed class LedgerRetryPolicy { }");
        var afterAdd = await QueryAsync("Inspect LedgerRetryPolicy and LedgerReconciler");
        Assert.Contains(afterAdd.Sources, s => s.RecordId == "src/Payments/LedgerReconciler.cs");
        Assert.Contains(afterAdd.Sources, s => s.RecordId == "src/Payments/LedgerRetryPolicy.cs");

        // 2. Relocated file appears at its new location and disappears from its old location immediately.
        var accountingDir = Path.Combine(srcDir, "Accounting");
        Directory.CreateDirectory(accountingDir);
        var relocatedPath = Path.Combine(accountingDir, "LedgerReconciler.cs");
        File.Move(initialPath, relocatedPath);

        var afterMove = await QueryAsync("Inspect LedgerReconciler");
        Assert.Contains(afterMove.Sources, s => s.RecordId == "src/Accounting/LedgerReconciler.cs");
        Assert.DoesNotContain(afterMove.Sources, s => s.RecordId == "src/Payments/LedgerReconciler.cs");

        // 3. Deleted files are never returned — even if a directory's mtime appears unchanged.
        Directory.SetLastWriteTimeUtc(accountingDir, stableTime);
        var warmAccounting = await QueryAsync("Inspect LedgerReconciler");
        Assert.Contains(warmAccounting.Sources, s => s.RecordId == "src/Accounting/LedgerReconciler.cs");

        File.Delete(relocatedPath);
        Directory.SetLastWriteTimeUtc(accountingDir, stableTime); // simulate coarse/unchanged dir mtime
        File.Delete(addedPath);

        var afterDelete = await QueryAsync("Inspect LedgerReconciler and LedgerRetryPolicy");
        Assert.DoesNotContain(afterDelete.Sources, s => s.RecordId == "src/Accounting/LedgerReconciler.cs");
        Assert.DoesNotContain(afterDelete.Sources, s => s.RecordId == "src/Payments/LedgerRetryPolicy.cs");
        Assert.Empty(afterDelete.Items);
    }

    [Fact]
    public async Task SkillMarkdown_WithYamlFrontmatter_ProducesSingleCohesiveSectionWithBody()
    {
        var skillPath = WriteFile(".swarmcode/skills/release-audit/SKILL.md", """
            ---
            name: release-audit
            description: Verify release checksums and artifact manifests.
            ---
            # Release Audit
            Run the manifest verifier and confirm every SHA-256 digest matches before tagging.
            """);

        var cache = new CodingMarkdownCache();
        var cached = cache.GetOrRefreshFile(skillPath, "skill:release-audit/SKILL.md", maxFileBytes: 64 * 1024);
        Assert.NotNull(cached);

        var section = Assert.Single(cached.Sections);
        Assert.Equal("Release Audit", section.Heading);
        Assert.Equal(1, section.StartLine);
        Assert.Equal(6, section.EndLine);
        Assert.Contains("Verify release checksums and artifact manifests.", section.Content, StringComparison.Ordinal);
        Assert.Contains("Run the manifest verifier and confirm every SHA-256 digest matches", section.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("---", section.Content, StringComparison.Ordinal);

        // Bare heading preamble followed by a subheading also keeps frontmatter folded cleanly with no split section.
        var nestedSkillPath = WriteFile(".swarmcode/skills/manifest-check/SKILL.md", """
            ---
            name: manifest-check
            description: Validate artifact manifest schema.
            ---
            # Manifest Check
            ## Procedure
            Check every entry in `manifest.json` against the checksum table.
            """);
        var nestedCached = cache.GetOrRefreshFile(nestedSkillPath, "skill:manifest-check/SKILL.md", maxFileBytes: 64 * 1024);
        Assert.NotNull(nestedCached);
        var nestedSection = Assert.Single(nestedCached.Sections);
        Assert.Equal("Manifest Check > Procedure", nestedSection.Heading);
        Assert.Equal(1, nestedSection.StartLine);
        Assert.Contains("Validate artifact manifest schema.", nestedSection.Content, StringComparison.Ordinal);
        Assert.Contains("manifest.json", nestedSection.Content, StringComparison.Ordinal);

        // End-to-end engine retrieval emits a single cohesive skill item containing the body instructions.
        var opts = Options.Create(new CodingOptions { RepositoryRoot = _root });
        var engine = new CodingContextPackEngine(cache, opts);
        var pack = await engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = _root,
            Query = "How do we verify release checksums and manifest digest?"
        });

        Assert.False(pack.HasBlockingAuditFailure);
        var skillSource = Assert.Single(pack.Sources, s => s.Kind == "skill" && s.RecordId == "release-audit");
        var skillItem = Assert.Single(pack.Items, i => i.Kind == "coding-skill" && i.SourceIds.Contains(skillSource.Id));
        Assert.Contains("manifest verifier", skillItem.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MarkdownLane_CapsNumberedBoilerplateSiblings_AllowingDistinctDocsAndSkillsToSurface()
    {
        for (var i = 1; i <= 36; i++)
        {
            WriteFile($"docs/notes/entry-{i:D3}.md",
                $"# Deployment Pipeline Note {i:D3}\nStandard routine deployment pipeline health probes summary for batch {i:D3}. All probes nominal.\n");
        }

        WriteFile("docs/notes/rollback-runbook.md", """
            # Rollback Runbook
            When deployment pipeline health probes degrade, drain active traffic and execute `scripts/rollback-release.ps1` before restoring the previous image.
            """);

        WriteFile(".swarmcode/skills/pipeline-rollback/SKILL.md", """
            ---
            name: pipeline-rollback
            description: Safe deployment pipeline health probe rollback procedure.
            ---
            # Pipeline Rollback
            Confirm traffic drain completes before switching the deployment image back.
            """);

        var cache = new CodingMarkdownCache();
        var engineOpts = new CodingContextEngineOptions { MaxSources = 12, MaxWireTokens = 3_000 };
        var opts = Options.Create(new CodingOptions { RepositoryRoot = _root, ContextEngine = engineOpts });
        var engine = new CodingContextPackEngine(cache, opts);

        // Directly verify CodingMarkdownContextLane caps the 36 boilerplate siblings to at most 2
        // even on a broad query where every boilerplate sibling matches strongly.
        var lane = new CodingMarkdownContextLane(_root, cache, engineOpts);
        var laneItems = new List<ContextItem>();
        var laneSources = new List<ContextSource>();
        var laneRequest = new ContextPackRequest
        {
            Purpose = "coding-turn",
            Audience = "coding-agent",
            Query = "deployment pipeline health probes summary"
        };
        var laneCtx = new ContextLaneExecutionContext(
            laneRequest,
            new ContextQueryPlan(),
            DateTimeOffset.UtcNow,
            [],
            [],
            laneItems,
            laneSources,
            static _ => { },
            static _ => { },
            cache.GetWorkspaceCorpus(_root, engineOpts.MaxMarkdownFiles, engineOpts.MaxMarkdownFileBytes)
                .BuildTermFrequencies(["deployment", "pipeline", "health", "probes", "summary"]));
        await lane.CollectAsync(laneCtx);

        var boilerplateCount = laneSources.Count(s => s.RecordId is not null && s.RecordId.StartsWith("docs/notes/entry-", StringComparison.Ordinal));
        Assert.Equal(2, boilerplateCount);
        Assert.Contains(laneSources, s => s.RecordId == "docs/notes/rollback-runbook.md");

        // End-to-end pack surfaces both the distinct operational doc and the cohesive skill without boilerplate flooding.
        var pack = await engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = _root,
            Query = "How do we handle deployment pipeline health probes rollback?"
        });

        Assert.False(pack.HasBlockingAuditFailure);
        Assert.True(pack.Sources.Count(s => s.RecordId is not null && s.RecordId.StartsWith("docs/notes/entry-", StringComparison.Ordinal)) <= 2);
        Assert.Contains(pack.Sources, s => s.Kind == "markdown" && s.RecordId == "docs/notes/rollback-runbook.md");
        Assert.Single(pack.Sources, s => s.Kind == "skill" && s.RecordId == "pipeline-rollback");
    }

    [Fact]
    public async Task WorkspaceFilesLane_ConcurrentReadsAndMutations_NeverThrowOrReturnDeletedFilesAfterDelete()
    {
        var anchorPath = WriteFile("src/Concurrent/WorkerAnchor.cs", "namespace Concurrent; public sealed class WorkerAnchor { }");
        var concurrentDir = Path.GetDirectoryName(anchorPath)!;
        var stableTime = DateTime.UtcNow.AddMinutes(-5);
        Directory.SetLastWriteTimeUtc(concurrentDir, stableTime);
        Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(concurrentDir)!, stableTime);
        Directory.SetLastWriteTimeUtc(_root, stableTime);

        var opts = Options.Create(new CodingOptions { RepositoryRoot = _root });
        var engine = new CodingContextPackEngine(new CodingMarkdownCache(), opts);
        var onlyWorkspaceFiles = new HashSet<string>([CodingContextLaneNames.WorkspaceFiles], StringComparer.OrdinalIgnoreCase);

        // Prime warm cache before concurrent mutations begin.
        var primed = await engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = _root,
            Query = "Inspect WorkerAnchor",
            OnlyLanes = onlyWorkspaceFiles
        });
        Assert.Contains(primed.Sources, s => s.RecordId == "src/Concurrent/WorkerAnchor.cs");

        var deletedRelPaths = new List<string>();
        var mutatorDone = false;

        var mutator = Task.Run(() =>
        {
            for (var i = 0; i < 12; i++)
            {
                var created = WriteFile($"src/Concurrent/WorkerJob{i}.cs", $"namespace Concurrent; public sealed class WorkerJob{i} {{ }}");
                var renamed = Path.Combine(concurrentDir, $"WorkerRenamed{i}.cs");
                File.Move(created, renamed);
                deletedRelPaths.Add($"src/Concurrent/WorkerJob{i}.cs");
                deletedRelPaths.Add($"src/Concurrent/WorkerRenamed{i}.cs");
                File.Delete(renamed);
            }
            Volatile.Write(ref mutatorDone, true);
        });

        var readers = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            var iterations = 0;
            while (!Volatile.Read(ref mutatorDone) || iterations < 4)
            {
                var pack = await engine.BuildAsync(new CodingContextQueryRequest
                {
                    WorkspaceRoot = _root,
                    Query = "Inspect WorkerAnchor WorkerJob WorkerRenamed",
                    OnlyLanes = onlyWorkspaceFiles
                });
                Assert.False(pack.HasBlockingAuditFailure);
                iterations++;
            }
        })).ToArray();

        await Task.WhenAll(readers.Append(mutator));

        // After all deletions complete, concurrent post-delete queries must never emit any deleted file.
        var postDeletePacks = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = _root,
            Query = "Inspect WorkerAnchor WorkerJob WorkerRenamed",
            OnlyLanes = onlyWorkspaceFiles
        })));

        foreach (var pack in postDeletePacks)
        {
            Assert.Contains(pack.Sources, s => s.RecordId == "src/Concurrent/WorkerAnchor.cs");
            foreach (var deletedRel in deletedRelPaths)
            {
                Assert.DoesNotContain(pack.Sources, s => string.Equals(s.RecordId, deletedRel, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    [Fact]
    public void MarkdownFrontmatter_EdgeCases_PreserveHorizontalRulesUnclosedFencesCrlfAndBlockScalars()
    {
        var cache = new CodingMarkdownCache();

        // 1. Horizontal-rule-delimited markdown with prose must NOT be stripped or truncated.
        var hrPath = WriteFile("docs/hr-prose.md",
            "---\nNote: Keep this\nReal paragraph text here\n---\n# After Rule\nBody text after rule.\n");
        var hrCached = cache.GetOrRefreshFile(hrPath, "docs/hr-prose.md", maxFileBytes: 64 * 1024);
        Assert.NotNull(hrCached);
        var hrCombined = string.Join("\n", hrCached.Sections.Select(static s => s.Content));
        Assert.Contains("Note: Keep this", hrCombined, StringComparison.Ordinal);
        Assert.Contains("Real paragraph text here", hrCombined, StringComparison.Ordinal);
        Assert.Contains("Body text after rule.", hrCombined, StringComparison.Ordinal);

        // 2. Unclosed `---` at line 0 parses normally without losing content.
        var unclosedPath = WriteFile("docs/unclosed-rule.md",
            "---\nname: orphan\n# Section Title\nStill kept intact.\n");
        var unclosedCached = cache.GetOrRefreshFile(unclosedPath, "docs/unclosed-rule.md", maxFileBytes: 64 * 1024);
        Assert.NotNull(unclosedCached);
        var unclosedCombined = string.Join("\n", unclosedCached.Sections.Select(static s => s.Content));
        Assert.Contains("name: orphan", unclosedCombined, StringComparison.Ordinal);
        Assert.Contains("Still kept intact.", unclosedCombined, StringComparison.Ordinal);

        // 3. CRLF (\r\n) YAML frontmatter parses into 1 cohesive section containing both metadata and body.
        var crlfPath = WriteFile("docs/crlf-skill.md",
            "---\r\nname: crlf-audit\r\ndescription: Validate CRLF frontmatter handling.\r\n---\r\n# CRLF Audit\r\nCheck line endings cleanly.\r\n");
        var crlfCached = cache.GetOrRefreshFile(crlfPath, "docs/crlf-skill.md", maxFileBytes: 64 * 1024);
        Assert.NotNull(crlfCached);
        var crlfSection = Assert.Single(crlfCached.Sections);
        Assert.Equal("CRLF Audit", crlfSection.Heading);
        Assert.Equal(1, crlfSection.StartLine);
        Assert.Contains("Validate CRLF frontmatter handling.", crlfSection.Content, StringComparison.Ordinal);
        Assert.Contains("Check line endings cleanly.", crlfSection.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("---", crlfSection.Content, StringComparison.Ordinal);

        // 4. YAML block scalar `title: >-` must NOT set heading to `>-`.
        var blockScalarPath = WriteFile("docs/block-scalar.md",
            "---\ntitle: >-\n  Multiline Scalar Heading\n---\nBody instructions without a markdown heading.\n");
        var blockScalarCached = cache.GetOrRefreshFile(blockScalarPath, "docs/block-scalar.md", maxFileBytes: 64 * 1024);
        Assert.NotNull(blockScalarCached);
        var blockScalarSection = Assert.Single(blockScalarCached.Sections);
        Assert.NotEqual(">-", blockScalarSection.Heading);
        Assert.Equal("block-scalar", blockScalarSection.Heading);
        Assert.Contains("Body instructions without a markdown heading.", blockScalarSection.Content, StringComparison.Ordinal);

        // 5. Indented `   ---` on line 0 is not YAML frontmatter and retains full content.
        var indentedPath = WriteFile("docs/indented-rule.md",
            "   ---\nname: indented-doc\n---\n# Indented\nBody content preserved.\n");
        var indentedCached = cache.GetOrRefreshFile(indentedPath, "docs/indented-rule.md", maxFileBytes: 64 * 1024);
        Assert.NotNull(indentedCached);
        var indentedCombined = string.Join("\n", indentedCached.Sections.Select(static s => s.Content));
        Assert.Contains("name: indented-doc", indentedCombined, StringComparison.Ordinal);
        Assert.Contains("Body content preserved.", indentedCombined, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MarkdownLane_DistinctDocsSharingFrontmatterHeadingPrefixAndOpeningSentence_AreAllRetained()
    {
        const string sharedFrontmatter = """
            ---
            owner: platform-engineering
            category: production-operations
            review_cycle: quarterly
            ---
            """;
        const string sharedOpening =
            "This operational reference describes the standard configuration and verification workflow for production services.";

        var distinctBodies = new (string File, string Suffix, string UniqueDetail)[]
        {
            ("caching.md", "Distributed Cache Invalidation", "Configure Redis keyspace TTL eviction policies and verify cache stampede locks."),
            ("queues.md", "Background Queue Partitioning", "Size worker concurrency per dead-letter partition and monitor poison message replay."),
            ("tls.md", "Automated Certificate Rotation", "Renew mTLS leaf certificates 14 days before expiry and reload ingress listeners."),
            ("ratelimits.md", "Adaptive Token Bucket Quotas", "Enforce per-tenant burst ceilings at the API gateway and emit Retry-After headers.")
        };

        foreach (var (file, suffix, detail) in distinctBodies)
        {
            WriteFile($"docs/guides/{file}",
                $"{sharedFrontmatter}\n# Platform Operations Configuration Guide — {suffix}\n{sharedOpening}\n{detail}\n");
        }

        var cache = new CodingMarkdownCache();
        var engineOpts = new CodingContextEngineOptions { MaxSources = 12, MaxWireTokens = 4_000 };
        var lane = new CodingMarkdownContextLane(_root, cache, engineOpts);
        var laneItems = new List<ContextItem>();
        var laneSources = new List<ContextSource>();
        var laneRequest = new ContextPackRequest
        {
            Purpose = "coding-turn",
            Audience = "coding-agent",
            Query = "Platform Operations Configuration Guide production services"
        };
        var laneCtx = new ContextLaneExecutionContext(
            laneRequest,
            new ContextQueryPlan(),
            DateTimeOffset.UtcNow,
            [],
            [],
            laneItems,
            laneSources,
            static _ => { },
            static _ => { },
            cache.GetWorkspaceCorpus(_root, engineOpts.MaxMarkdownFiles, engineOpts.MaxMarkdownFileBytes)
                .BuildTermFrequencies(["Platform", "Operations", "Configuration", "Guide", "production", "services"]));

        await lane.CollectAsync(laneCtx);

        foreach (var (file, _, _) in distinctBodies)
        {
            Assert.Contains(laneSources, s => s.RecordId == $"docs/guides/{file}");
        }
        Assert.Equal(4, laneSources.Count);
    }

    private sealed class CountingContextPackEngine : ICodingContextPackEngine
    {
        public int Calls { get; private set; }
        public Task<ContextPack> BuildAsync(CodingContextQueryRequest request, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new ContextPack { Purpose = request.Purpose, Audience = request.Audience });
        }
    }

    private sealed class FixedPackEngine(ContextPack pack) : ICodingContextPackEngine
    {
        public Task<ContextPack> BuildAsync(CodingContextQueryRequest request, CancellationToken ct = default)
            => Task.FromResult(pack);
    }

    private string WriteFile(string relativePath, string content)
    {
        var full = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Encoding.UTF8);
        return full;
    }

    private sealed class StaticHistorySource(IReadOnlyList<HistorySessionDocument> sessions) : IConversationHistorySource
    {
        public Task<IReadOnlyList<HistorySessionDocument>> LoadAsync(HistoryScope scope, CancellationToken ct = default)
            => Task.FromResult(sessions);
    }

    private sealed class SwitchableAvailability(bool enabled) : ICodingContextEngineAvailability
    {
        public bool Enabled { get; set; } = enabled;
        public ValueTask<bool> IsEnabledAsync(CancellationToken ct = default) => ValueTask.FromResult(Enabled);
    }
}
