using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.Context;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding;
using SwarmCore.Coding.Context;
using SwarmCore.Coding.Crystals;
using SwarmCore.Knowledge;
using Talavine.TestSupport;

namespace SwarmCore.Coding.Tests;

public sealed class CodingContextDynamicBudgetAndCrystalCoordinationTests
{
    [Fact]
    public void DynamicHeadroom_ScalesWithModelContextWindow_AndTightensAsTranscriptGrows()
    {
        var defaults = new CodingContextEngineOptions();

        // Unknown route window -> preserves configured fallback ceiling cleanly.
        var unknown = CodingContextBudgetPolicy.Compute(defaults, routeContextWindowTokens: null, estimatedUsedTokens: null);
        Assert.False(unknown.IsDynamicHeadroom);
        Assert.Equal(2_000, unknown.MaxWireTokens);

        // 32k local model, fresh conversation (~2k used): reserve=8k, free=22k -> 22k/8 = 2,750 wire tokens.
        var localFresh = CodingContextBudgetPolicy.Compute(defaults, routeContextWindowTokens: 32_768, estimatedUsedTokens: 2_000);
        Assert.True(localFresh.IsDynamicHeadroom);
        Assert.InRange(localFresh.MaxWireTokens, 2_500, 3_000);

        // Same 32k local model after a long conversation (~23.5k used, <2k free): contracts gracefully to avoid overflow.
        var localTight = CodingContextBudgetPolicy.Compute(defaults, routeContextWindowTokens: 32_768, estimatedUsedTokens: 23_500);
        Assert.True(localTight.MaxWireTokens <= 1_024);
        Assert.True(localTight.MaxWireTokens >= CodingContextBudgetPolicy.MinWireTokens);

        // 400k cloud model, fresh conversation: expands smoothly to full 32k protocol ceiling instead of freezing at 2k.
        var cloudLarge = CodingContextBudgetPolicy.Compute(defaults, routeContextWindowTokens: 400_000, estimatedUsedTokens: 8_000);
        Assert.Equal(CodingContextBudgetPolicy.ProtocolMaxWireTokens, cloudLarge.MaxWireTokens);
        Assert.True(cloudLarge.MaxSources > 10);
        Assert.True(cloudLarge.MaxMarkdownExcerptChars > 700);

        // Explicit per-request override always wins even when route window is large.
        var explicitOpts = new CodingContextEngineOptions { MaxWireTokens = 1_500, MaxTokens = 1_200, MaxSources = 6 };
        var overridden = CodingContextBudgetPolicy.Compute(explicitOpts, routeContextWindowTokens: 400_000, estimatedUsedTokens: 1_000, hasExplicitOverride: true);
        Assert.False(overridden.IsDynamicHeadroom);
        Assert.Equal(1_500, overridden.MaxWireTokens);
        Assert.Equal(6, overridden.MaxSources);
    }

    [Fact]
    public async Task OverflowManifest_SurfacesOmittedRelevantDocs_WhileStayingInsideWireBudget()
    {
        using var repo = TestTempDirectory.Create("ctx-overflow-manifest");
        var docsDir = Path.Combine(repo.Path, "docs");
        Directory.CreateDirectory(docsDir);

        // Numeric-only differences intentionally collapse as boilerplate. Use independent specs.
        string[] stages = ["decode", "balance", "reconcile", "replay", "snapshot", "validate", "compact", "publish"];
        foreach (var stage in stages)
        {
            var body = $"# ZephyrPipeline {stage} spec\n\n"
                + $"- ZephyrPipeline stage {stage} validates ledger checksums, retry backoff, and quarantine handling. "
                + string.Join(' ', Enumerable.Range(1, 60).Select(k => $"ZephyrPipeline rule {stage}.{k} enforces deterministic checkpoint state."));
            await File.WriteAllTextAsync(Path.Combine(docsDir, $"zephyr-{stage}.md"), body);
        }

        var codingOpts = Options.Create(new CodingOptions { RepositoryRoot = repo.Path });
        var engine = new CodingContextPackEngine(new CodingMarkdownCache(), codingOpts);

        // Tight wire budget forces genuine high-relevance docs to be omitted -> must appear in OverflowManifest.
        var pack = await engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = repo.Path,
            Query = "How does ZephyrPipeline validate ledger checksums and quarantine handling?",
            OptionsOverride = new CodingContextEngineOptions
            {
                MaxWireTokens = 600,
                MaxTokens = 450,
                MaxSources = 8,
                IncludeChats = false,
                IncludeSkills = false,
                IncludeWorkspaceFiles = false,
                IncludeSymbolGraph = false,
                IncludeGitHistory = false,
                IncludeWorkingSet = false,
            }
        });

        Assert.NotEmpty(pack.Items);
        Assert.True(pack.WireCharacters <= pack.Policy.MaxWireTokens * 4);
        Assert.NotEmpty(pack.OverflowManifest);

        var rendered = KnowledgeContextPackFormatter.ToPromptBlock(pack, "coding-context-pack");
        Assert.True(rendered.Length <= pack.Policy.MaxWireTokens * 4);
        Assert.Contains("crystals.query_md", rendered, StringComparison.Ordinal);
        foreach (var omitted in pack.OverflowManifest)
        {
            Assert.DoesNotContain(pack.Items, item => item.Id == omitted.Id);
            Assert.Contains(omitted.Path!, rendered, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task CrystalAndContextEngine_DeduplicateFreshQueriedMarkdown_AndResumeAfterDiskEdit()
    {
        using var repo = TestTempDirectory.Create("ctx-crystal-dedup");
        var docsDir = Path.Combine(repo.Path, "docs");
        Directory.CreateDirectory(docsDir);
        var docPath = Path.Combine(docsDir, "quasar-sync.md");
        await File.WriteAllTextAsync(docPath,
            "# Quasar Sync Contract\n\n"
            + "- QuasarSyncReconciler uses tombstone epoch 42 to prevent ghost resurrection across peers.\n");

        var workingSet = new CodingWorkingSetStore();
        var crystalStore = new InMemoryMarkdownCrystalStore();
        var crystalPolicy = new DefaultMarkdownCrystalPolicyProvider(autoCompileOnFirstUse: true);
        var crystalRunner = new MarkdownCrystalRunner(crystalStore, crystalPolicy);
        var codingOpts = Options.Create(new CodingOptions { RepositoryRoot = repo.Path });
        var contextEngine = new CodingContextPackEngine(
            new CodingMarkdownCache(),
            codingOpts,
            workingSetStore: workingSet,
            crystalStore: crystalStore,
            crystalPolicy: crystalPolicy);

        const string conversationId = "conv-crystal-sync";
        const string query = "What epoch does QuasarSyncReconciler use to prevent ghost resurrection?";

        // 1. Before any crystal query: Context Engine retrieves the markdown doc normally.
        var beforePack = await contextEngine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = repo.Path,
            Query = query,
            ConversationId = conversationId,
            RouteContextWindowTokens = 200_000,
            EstimatedUsedContextTokens = 2_000,
            OnlyLanes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CodingContextLaneNames.Markdown }
        });
        Assert.Contains(beforePack.Items, i => i.Text.Contains("QuasarSyncReconciler", StringComparison.Ordinal));

        // 2. Model queries docs/quasar-sync.md via crystals.query_md -> recorded with live SHA-256 in WorkingSetStore.
        var crystalResult = await crystalRunner.QueryKnowledgeOnlyAsync(new MarkdownCrystalRunRequest
        {
            RepositoryRoot = repo.Path,
            MarkdownFile = "docs/quasar-sync.md",
            Query = query,
            PersistIfCompiled = true
        });
        Assert.True(crystalResult.Ok);
        Assert.Equal("docs/quasar-sync.md", crystalResult.SourceFile);
        workingSet.RecordCrystalQuery(conversationId, repo.Path, crystalResult.SourceFile);

        // 3. Next automatic turn in the same conversation: unchanged file is NOT double-injected!
        var dedupPack = await contextEngine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = repo.Path,
            Query = query,
            ConversationId = conversationId,
            Purpose = "coding-turn",
            RouteContextWindowTokens = 200_000,
            OnlyLanes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CodingContextLaneNames.Markdown }
        });
        Assert.Empty(dedupPack.Items);

        // 4. Explicit context.search tool call still finds it (and annotates fresh crystal availability!).
        var explicitSearchPack = await contextEngine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = repo.Path,
            Query = query,
            ConversationId = conversationId,
            Purpose = "context-search-tool",
            RouteContextWindowTokens = 200_000,
            OnlyLanes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CodingContextLaneNames.Markdown }
        });
        Assert.Contains(explicitSearchPack.Items, i =>
            i.Text.Contains("crystal:available", StringComparison.Ordinal)
            && i.Tags.Contains("crystal-backed", StringComparer.OrdinalIgnoreCase));

        // 5. File is edited on disk -> SHA-256 changes -> automatic Context Engine immediately surfaces fresh content again!
        await File.WriteAllTextAsync(docPath,
            "# Quasar Sync Contract\n\n"
            + "- QuasarSyncReconciler uses tombstone epoch 99 to prevent ghost resurrection across peers.\n");

        var updatedPack = await contextEngine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = repo.Path,
            Query = query,
            ConversationId = conversationId,
            Purpose = "coding-turn",
            RouteContextWindowTokens = 200_000,
            OnlyLanes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CodingContextLaneNames.Markdown }
        });
        Assert.Contains(updatedPack.Items, i => i.Text.Contains("epoch 99", StringComparison.Ordinal));
    }
}
