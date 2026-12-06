using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Context;
using SwarmCore.Coding.Permissions;

namespace SwarmCore.Coding.Crystals;

public sealed record CrystalsListInput(bool IncludeMarkdownFiles = true, int MaxMarkdownFiles = 100);

public sealed record CrystalsQueryMdInput(
    string? MarkdownFile = null,
    string? Name = null,
    string? Query = null,
    string? Section = null,
    bool VerifyLinks = false);

public sealed record CrystalsCompileMdInput(
    string MarkdownFile,
    string? Name = null);

public sealed record CrystalsRunInput(
    string? Name = null,
    string? MarkdownFile = null,
    string? Query = null,
    string? Section = null,
    bool VerifyLinks = false,
    IReadOnlyDictionary<string, string>? Arguments = null,
    bool RecompileIfStale = false,
    bool DryRun = false);

public sealed record CrystalsListToolResult(
    bool Success,
    string? Message,
    bool AutoCompileOnFirstUse,
    IReadOnlyList<MarkdownCrystalSummary> Crystals,
    IReadOnlyList<string> MarkdownFiles)
{
    public static CrystalsListToolResult Fail(string message)
        => new(false, message, false, [], []);
}

public sealed record CrystalsCompileToolResult(
    bool Success,
    string? Message,
    string? Name = null,
    string? SourceFile = null,
    string? Kind = null,
    bool Writes = false,
    bool Confirm = false,
    bool RequiresApproval = false,
    string? ContentSha256 = null,
    int SectionCount = 0,
    int TableCount = 0,
    int LinkCount = 0,
    int StepCount = 0,
    MarkdownCrystalFreshness? Freshness = null)
{
    public static CrystalsCompileToolResult Fail(string message) => new(false, message);
}

/// <summary>
/// Built-in <c>crystals.*</c> tools for zero-LLM Markdown Crystal compilation, freshness verification,
/// read-only Knowledge Crystal querying (<c>crystals.query_md</c>), and procedural execution (<c>crystals.run</c>).
/// </summary>
public static class MarkdownCrystalTools
{
    public const string OwnerAgentId = "coding.crystals";
    public const string ListToolId = "crystals.list";
    public const string QueryMdToolId = "crystals.query_md";
    public const string CompileMdToolId = "crystals.compile_md";
    public const string RunToolId = "crystals.run";

    public static readonly IReadOnlyList<string> AllToolIds =
    [
        ListToolId, QueryMdToolId, CompileMdToolId, RunToolId,
    ];

    public static IReadOnlyList<ToolDescriptor> Create(
        IMarkdownCrystalStore store,
        MarkdownCrystalRunner runner,
        IMarkdownCrystalPolicyProvider policy,
        Func<string?> getRepositoryRoot,
        CodingWorkingSetStore? workingSetStore = null) =>
    [
        ToolDescriptor.Create<CrystalsListInput, CrystalsListToolResult>(
            ListToolId, OwnerAgentId,
            "List compiled Markdown Crystals for the active repository (with live freshness status against their source .md files) and optionally discover workspace Markdown files ready for zero-token querying.",
            ToolCostClass.Trivial, ToolSideEffect.ReadOnly,
            async (input, ct) =>
            {
                var repo = getRepositoryRoot();
                if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
                    return CrystalsListToolResult.Fail("No active repository root is open.");

                var summaries = await store.ListAsync(repo, ct).ConfigureAwait(false);
                var enriched = new List<MarkdownCrystalSummary>(summaries.Count);
                foreach (var s in summaries)
                {
                    var doc = await store.GetByNameAsync(repo, s.Name, ct).ConfigureAwait(false);
                    var freshness = doc is not null
                        ? MarkdownCrystalRunner.CheckFreshness(doc, repo, policy.ProtectedPaths)
                        : null;
                    enriched.Add(s with { Freshness = freshness });
                }

                var maxMd = Math.Clamp(input.MaxMarkdownFiles <= 0 ? 100 : input.MaxMarkdownFiles, 1, 500);
                var mdFiles = input.IncludeMarkdownFiles
                    ? await store.DiscoverMarkdownFilesAsync(repo, maxMd, ct).ConfigureAwait(false)
                    : [];

                var msg = $"Found {enriched.Count} compiled Crystal(s) and {mdFiles.Count} Markdown file(s).";
                return new CrystalsListToolResult(true, msg, policy.AutoCompileOnFirstUse, enriched, mdFiles);
            },
            keywords: ["crystal", "crystals", "markdown", "list", "memory", "docs", "freshness"]),

        ToolDescriptor.Create<CrystalsQueryMdInput, MarkdownCrystalRunResult>(
            QueryMdToolId, OwnerAgentId,
            "Strictly read-only zero-token query against any workspace Markdown file (e.g. MEMORY.md, AGENTS.md, memory/*.md, docs/*.md) or compiled Knowledge Crystal. "
            + "Automatically compiles on first use (when enabled) and automatically refreshes when the source .md file is newer or modified. "
            + "Supports keyword `query`, `section` lookup, `verifyLinks: true`, or document overview. Never executes shell steps or writes repo files.",
            ToolCostClass.Trivial, ToolSideEffect.ReadOnly,
            async (input, ct) =>
            {
                var repo = getRepositoryRoot();
                if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
                {
                    return new MarkdownCrystalRunResult
                    {
                        Ok = false,
                        Status = MarkdownCrystalRunStatus.Invalid,
                        Error = "No active repository root is open.",
                    };
                }

                var runResult = await runner.QueryKnowledgeOnlyAsync(new MarkdownCrystalRunRequest
                {
                    RepositoryRoot = repo,
                    Name = input.Name,
                    MarkdownFile = input.MarkdownFile,
                    Query = input.Query,
                    Section = input.Section,
                    VerifyLinks = input.VerifyLinks,
                    RecompileIfStale = false,
                    PersistIfCompiled = true,
                    IsUserInitiated = false,
                    Confirmed = false,
                }, ct).ConfigureAwait(false);

                if (runResult.Ok && !string.IsNullOrWhiteSpace(runResult.SourceFile))
                {
                    var conversationId = AsyncLocalCurrentTurnContextAccessor.Ambient?.ConversationId;
                    workingSetStore?.RecordCrystalQuery(conversationId, repo, runResult.SourceFile);
                }

                return runResult;
            },
            keywords: ["crystal", "markdown", "query", "memory", "agents", "docs", "links", "section", "lookup"]),

        ToolDescriptor.Create<CrystalsCompileMdInput, CrystalsCompileToolResult>(
            CompileMdToolId, OwnerAgentId,
            "Deterministically compile or recompile a workspace Markdown file (.md/.markdown) into a validated, zero-secret Markdown Crystal (Knowledge Crystal or procedural Steps Crystal) at 0 LLM tokens.",
            ToolCostClass.Cheap, ToolSideEffect.WritesLocal,
            async (input, ct) =>
            {
                var repo = getRepositoryRoot();
                if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
                    return CrystalsCompileToolResult.Fail("No active repository root is open.");
                if (string.IsNullOrWhiteSpace(input.MarkdownFile))
                    return CrystalsCompileToolResult.Fail("markdownFile is required.");

                try
                {
                    var doc = MarkdownCrystalCompiler.CompileFile(repo, input.MarkdownFile, input.Name, policy.ProtectedPaths);
                    var saved = await store.SaveAsync(repo, doc, ct).ConfigureAwait(false);
                    var sha = MarkdownCrystalJson.ComputeContentSha256(saved);
                    var freshness = MarkdownCrystalRunner.CheckFreshness(saved, repo, policy.ProtectedPaths);
                    var requiresApproval = string.Equals(saved.Kind, MarkdownCrystalKinds.Steps, StringComparison.OrdinalIgnoreCase)
                        && !await store.IsApprovedAsync(repo, saved.Name, sha, ct).ConfigureAwait(false);
                    var approvalNote = requiresApproval ? " Approval is required before running procedural steps." : "";

                    return new CrystalsCompileToolResult(
                        Success: true,
                        Message: $"Compiled '{saved.Source.File}' into {saved.Kind} Crystal '{saved.Name}' ({saved.Data.Sections.Count} sections, {saved.Data.Tables.Count} tables, {saved.Data.Links.Count} links, {saved.Steps.Count} steps).{approvalNote}",
                        Name: saved.Name,
                        SourceFile: saved.Source.File,
                        Kind: saved.Kind,
                        Writes: saved.Writes,
                        Confirm: saved.Confirm,
                        RequiresApproval: requiresApproval,
                        ContentSha256: sha,
                        SectionCount: saved.Data.Sections.Count,
                        TableCount: saved.Data.Tables.Count,
                        LinkCount: saved.Data.Links.Count,
                        StepCount: saved.Steps.Count,
                        Freshness: freshness);
                }
                catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                {
                    return CrystalsCompileToolResult.Fail(ex.Message);
                }
            },
            keywords: ["crystal", "compile", "markdown", "runbook", "knowledge"]),

        ToolDescriptor.Create<CrystalsRunInput, MarkdownCrystalRunResult>(
            RunToolId, OwnerAgentId,
            "Run a compiled Markdown Crystal (Knowledge Crystal or approved procedural Steps Crystal) with mandatory source freshness verification before execution.",
            ToolCostClass.Moderate, ToolSideEffect.Exec,
            async (input, ct) =>
            {
                var repo = getRepositoryRoot();
                if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
                {
                    return new MarkdownCrystalRunResult
                    {
                        Ok = false,
                        Status = MarkdownCrystalRunStatus.Invalid,
                        Error = "No active repository root is open.",
                    };
                }

                return await runner.RunAsync(new MarkdownCrystalRunRequest
                {
                    RepositoryRoot = repo,
                    Name = input.Name,
                    MarkdownFile = input.MarkdownFile,
                    Query = input.Query,
                    Section = input.Section,
                    VerifyLinks = input.VerifyLinks,
                    Arguments = input.Arguments,
                    RecompileIfStale = input.RecompileIfStale,
                    DryRun = input.DryRun,
                    // Autonomous tool calls never self-confirm confirm=true procedural crystals.
                    Confirmed = false,
                    IsUserInitiated = false,
                }, ct).ConfigureAwait(false);
            },
            keywords: ["crystal", "run", "execute", "procedure", "markdown", "verify"]),
    ];
}

public static class MarkdownCrystalPrompts
{
    public const string Guidance = """
        Markdown Crystals (zero-token repo documentation & runbook lookup):
        - When answering a question about a named .md or .markdown file — or when the injected `<coding-context-pack>` lists omitted `.md` matches in its headroom manifest — call `crystals.query_md` with its markdownFile and focused search terms. Treat injected `<coding-context-pack>` excerpts as starting pointers: use them directly for simple factual lookups, but when implementing or reproducing exact code/contract behavior, verify the complete contract via `crystals.query_md` or read the cited source file directly instead of guessing from a clipped excerpt.
        - `crystals.query_md` is strictly read-only, compiles on first use automatically, and re-verifies source SHA-256 and modification timestamps on every run (auto-refreshing whenever the `.md` changed).
        - Use `crystals.list` to see compiled Crystals, their freshness status, and discoverable Markdown files; use `crystals.compile_md` to compile explicitly and `crystals.run` to run approved procedural runbook Crystals.
        """;
}

/// <summary>Publishes <c>crystals.*</c> tools to <see cref="ICapabilityCatalog"/>.</summary>
public sealed class MarkdownCrystalToolRegistration(IServiceProvider services)
    : IHostedService, SwarmCore.Abstractions.IRuntimeCapabilityRegistration
{
    /// <summary>For hosts that do not run hosted services. Safe to call repeatedly.</summary>
    public static void RegisterAll(IServiceProvider services)
    {
        if (services.GetService<IMarkdownCrystalStore>() is not { } store
            || services.GetService<MarkdownCrystalRunner>() is not { } runner)
            return;

        var policy = services.GetService<IMarkdownCrystalPolicyProvider>()
            ?? new DefaultMarkdownCrystalPolicyProvider(autoCompileOnFirstUse: true);
        var turns = services.GetService<ICurrentTurnContextAccessor>();
        var workspaces = services.GetService<ActiveCodingWorkspaces>();
        var coding = services.GetService<IOptions<CodingOptions>>();
        var workingSet = services.GetService<CodingWorkingSetStore>();
        var catalog = services.GetRequiredService<ICapabilityCatalog>();

        string? ResolveRepo()
        {
            var sid = turns?.Current?.ConversationId;
            return turns?.Current?.WorkspaceRoot
                ?? (!string.IsNullOrEmpty(sid) ? workspaces?.Get(sid)?.RepositoryRoot : null)
                ?? coding?.Value.RepositoryRoot;
        }

        foreach (var tool in MarkdownCrystalTools.Create(store, runner, policy, ResolveRepo, workingSet))
            catalog.Register(tool);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        RegisterAll(services);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public static class MarkdownCrystalServiceCollectionExtensions
{
    public static IServiceCollection AddSwarmCoreMarkdownCrystals(
        this IServiceCollection services,
        Action<MarkdownCrystalOptions>? configure = null)
    {
        services.AddOptions<MarkdownCrystalOptions>();
        if (configure is not null) services.Configure(configure);

        services.TryAddSingleton<Comparison.MarkdownCrystalBenchmark>();
        services.TryAddSingleton<IMarkdownCrystalStore, InMemoryMarkdownCrystalStore>();
        services.TryAddSingleton<IMarkdownCrystalPolicyProvider, DefaultMarkdownCrystalPolicyProvider>();
        services.TryAddSingleton<MarkdownCrystalRunner>(sp => new MarkdownCrystalRunner(
            sp.GetRequiredService<IMarkdownCrystalStore>(),
            sp.GetRequiredService<IMarkdownCrystalPolicyProvider>(),
            ambientPermissionPolicyProvider: CreateAmbientPermissionPolicyProvider(sp),
            isPlanModeProvider: CreatePlanModeProvider(sp)));

        if (!services.Any(d => d.ImplementationType == typeof(MarkdownCrystalToolRegistration)))
            services.AddHostedService<MarkdownCrystalToolRegistration>();

        services.PostConfigure<CodingOptions>(coding =>
        {
            if (string.IsNullOrWhiteSpace(coding.AdditionalInstructions)
                || !coding.AdditionalInstructions.Contains("Markdown Crystals", StringComparison.Ordinal))
            {
                coding.AdditionalInstructions = string.IsNullOrWhiteSpace(coding.AdditionalInstructions)
                    ? MarkdownCrystalPrompts.Guidance
                    : coding.AdditionalInstructions.Trim() + Environment.NewLine + Environment.NewLine + MarkdownCrystalPrompts.Guidance;
            }
        });

        return services;
    }

    public static Func<CodingPermissionPolicy?> CreateAmbientPermissionPolicyProvider(IServiceProvider services) => () =>
    {
        var turns = services.GetService<ICurrentTurnContextAccessor>();
        var cid = turns?.Current?.ConversationId ?? AsyncLocalCurrentTurnContextAccessor.Ambient?.ConversationId;
        if (string.IsNullOrEmpty(cid)) return null;
        return services.GetService<ActiveCodingPermissions>()?.Get(cid)
            ?? services.GetService<ActiveCodingWorkspaces>()?.BridgePermissions(cid);
    };

    public static Func<bool> CreatePlanModeProvider(IServiceProvider services) => () =>
    {
        var turns = services.GetService<ICurrentTurnContextAccessor>();
        var cid = turns?.Current?.ConversationId ?? AsyncLocalCurrentTurnContextAccessor.Ambient?.ConversationId;
        if (string.IsNullOrEmpty(cid)) return false;
        return services.GetService<ActiveCodingWorkspaces>()?.IsPlanTurn(cid) == true;
    };
}
