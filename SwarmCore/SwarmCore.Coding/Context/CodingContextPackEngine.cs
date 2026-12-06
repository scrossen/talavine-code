using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.Context;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Crystals;
using SwarmCore.Coding.History;
using SwarmCore.Knowledge;

namespace SwarmCore.Coding.Context;

/// <summary>
/// Coding host over the shared <see cref="ContextPackEngine"/> in <c>SwarmCore.Knowledge</c>.
/// Runs live-refreshed markdown, skills, saved chats, and workspace-file retrieval lanes
/// concurrently inside a dynamic route-headroom budget with relevance Otsu gating, source
/// revalidation, and Markdown Crystal coordination.
/// </summary>
public sealed class CodingContextPackEngine(
    CodingMarkdownCache markdownCache,
    IOptions<CodingOptions> codingOptions,
    IConversationHistorySource? historySource = null,
    ILogger<CodingContextPackEngine>? logger = null,
    CodingSymbolGraphCache? symbolGraphCache = null,
    CodingGitHistoryCache? gitHistoryCache = null,
    CodingWorkingSetStore? workingSetStore = null,
    IMarkdownCrystalStore? crystalStore = null,
    IMarkdownCrystalPolicyProvider? crystalPolicy = null) : ICodingContextPackEngine
{
    private readonly CodingSymbolGraphCache _symbolGraphCache = symbolGraphCache ?? new CodingSymbolGraphCache();
    private readonly CodingGitHistoryCache _gitHistoryCache = gitHistoryCache ?? new CodingGitHistoryCache();
    private readonly CodingWorkingSetStore _workingSetStore = workingSetStore ?? new CodingWorkingSetStore();

    private static readonly IReadOnlySet<string> CodingStrictWindowExemptKinds =
        new HashSet<string>(
            ContextTemporalFilter.DefaultStrictWindowExemptKinds.Concat(
            [
                "coding-markdown",
                "coding-skill",
                "coding-chat",
                "coding-workspace-file",
                "coding-symbol-graph",
                "coding-git-history",
                "coding-working-set"
            ]),
            StringComparer.OrdinalIgnoreCase);

    public async Task<ContextPack> BuildAsync(CodingContextQueryRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var opts = request.OptionsOverride ?? codingOptions.Value.ContextEngine;
        var budget = CodingContextBudgetPolicy.Compute(
            opts,
            request.RouteContextWindowTokens,
            request.EstimatedUsedContextTokens,
            hasExplicitOverride: request.OptionsOverride is not null);
        var lanes = new List<IContextRetrievalLane>(7);
        var reviewedPaths = request.SuppliedSources
            .Where(static s => !string.IsNullOrWhiteSpace(s.Label) && s.Kind is "File" or "Folder" or "Editor")
            .Select(static s => (Label: NormalizeSuppliedPath(s.Label!), s.Kind, s.Decision))
            .ToArray();
        var excludedPaths = reviewedPaths
            .Where(static s => string.Equals(s.Decision, "Excluded", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        // Avoid double-injecting unchanged Markdown files already queried via crystals.query_md in this conversation.
        // Explicit on-demand context.search tool calls bypass this skip so the model can still search explicitly.
        var freshCrystalQueried = !string.Equals(request.Purpose, "context-search-tool", StringComparison.OrdinalIgnoreCase)
            ? _workingSetStore.GetFreshCrystalQueriedPaths(request.ConversationId, request.WorkspaceRoot, opts.MaxMarkdownFileBytes)
            : null;
        var pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool AlreadyReviewed(string path)
        {
            var normalized = NormalizeSuppliedPath(path);
            if (freshCrystalQueried is { Count: > 0 } && freshCrystalQueried.Contains(normalized))
                return true;
            return reviewedPaths.Any(s => string.Equals(s.Label, normalized, pathComparison)
                || s.Kind == "Folder" && string.Equals(s.Decision, "Excluded", StringComparison.OrdinalIgnoreCase)
                   && normalized.StartsWith(s.Label.TrimEnd('/') + "/", pathComparison));
        }
        bool IsExcluded(string path)
        {
            var normalized = NormalizeSuppliedPath(path);
            return excludedPaths.Any(s => string.Equals(s.Label, normalized, pathComparison)
                || s.Kind == "Folder" && normalized.StartsWith(s.Label.TrimEnd('/') + "/", pathComparison));
        }

        bool LaneWanted(string laneName, bool enabledFlag)
            => enabledFlag && (request.OnlyLanes is null || request.OnlyLanes.Count == 0 || request.OnlyLanes.Contains(laneName));

        // Share one live-refreshed workspace markdown corpus snapshot per attempt between
        // CodingContextTermFrequencyProvider and CodingMarkdownContextLane (zero duplicate scans).
        CodingWorkspaceCorpusSnapshot? attemptCorpus = null;
        var corpusLock = new object();
        CodingWorkspaceCorpusSnapshot GetAttemptCorpus(CancellationToken token)
        {
            var existing = Volatile.Read(ref attemptCorpus);
            if (existing is not null) return existing;
            lock (corpusLock)
            {
                attemptCorpus ??= markdownCache.GetWorkspaceCorpus(
                    request.WorkspaceRoot,
                    opts.MaxMarkdownFiles,
                    opts.MaxMarkdownFileBytes,
                    token);
                return attemptCorpus;
            }
        }

        if (LaneWanted(CodingContextLaneNames.Markdown, opts.IncludeMarkdown))
            lanes.Add(new CodingMarkdownContextLane(
                request.WorkspaceRoot,
                markdownCache,
                opts,
                AlreadyReviewed,
                GetAttemptCorpus,
                maxExcerptChars: budget.MaxMarkdownExcerptChars,
                crystalStore: crystalStore,
                crystalPolicy: crystalPolicy));
        if (LaneWanted(CodingContextLaneNames.Skills, opts.IncludeSkills))
            lanes.Add(new CodingSkillsContextLane(
                request.WorkspaceRoot,
                request.UserExtensionsDirectory ?? codingOptions.Value.UserExtensionsDirectory,
                markdownCache,
                opts, AlreadyReviewed));
        if (LaneWanted(CodingContextLaneNames.Chats, opts.IncludeChats && !request.SuppressSavedChats))
            lanes.Add(new CodingChatsContextLane(
                request.WorkspaceRoot,
                historySource,
                request.ConversationId,
                request.Unattended,
                opts));
        if (LaneWanted(CodingContextLaneNames.WorkspaceFiles, opts.IncludeWorkspaceFiles))
            lanes.Add(new CodingWorkspaceFilesContextLane(request.WorkspaceRoot, opts, AlreadyReviewed));
        if (LaneWanted(CodingContextLaneNames.SymbolGraph, opts.IncludeSymbolGraph))
            lanes.Add(new CodingSymbolGraphContextLane(request.WorkspaceRoot, _symbolGraphCache, opts, AlreadyReviewed, IsExcluded));
        if (LaneWanted(CodingContextLaneNames.GitHistory, opts.IncludeGitHistory))
            lanes.Add(new CodingGitHistoryContextLane(request.WorkspaceRoot, _gitHistoryCache, opts, IsExcluded));
        if (LaneWanted(CodingContextLaneNames.WorkingSet, opts.IncludeWorkingSet))
            lanes.Add(new CodingWorkingSetContextLane(request.WorkspaceRoot, request.ConversationId, _workingSetStore, opts, IsExcluded));

        var engine = new ContextPackEngine(
            lanes,
            freshnessProvider: new CodingContextFreshnessProvider(request.WorkspaceRoot),
            auditor: new CodingContextPackAuditor(),
            repairService: CodingContextPackRepairService.Instance,
            revalidationService: opts.RevalidateSources
                ? new CodingContextSourceRevalidationService(
                    Math.Max(opts.MaxMarkdownFileBytes, opts.MaxCodeFileBytes),
                    markdownCache,
                    _symbolGraphCache)
                : null,
            options: new ContextPackEngineOptions
            {
                StrictWindowExemptKinds = CodingStrictWindowExemptKinds,
                GroupDiversificationTagPrefixes = [ContextPackTrimmer.GroupTagPrefix, ContextPackTrimmer.ThreadTagPrefix],
                LaneDiversificationTagPrefix = ContextPackTrimmer.LaneTagPrefix,
                TermFrequencyProvider = opts.IncludeMarkdown
                    ? new CodingContextTermFrequencyProvider(GetAttemptCorpus)
                    : null,
                WireCharacterMeasurer = static p => KnowledgeContextPackFormatter.Render(p, "coding-context-pack").Length,
                EnableRelevanceOtsuCutoff = true
            },
            logger: logger);

        var maxTokens = budget.MaxTokens;
        var maxWireTokens = budget.MaxWireTokens;
        var maxSources = budget.MaxSources;
        var timeoutMs = Math.Clamp(opts.LaneTimeoutMs, 100, 60_000);
        var cleanQuery = ContextQueryAnalyzer.StripSyntheticAnnotations(request.Query);

        var packRequest = new ContextPackRequest
        {
            Purpose = request.Purpose,
            Audience = request.Audience,
            Query = cleanQuery,
            Now = request.Now,
            ProfileId = request.ProfileId,
            ConversationId = request.ConversationId,
            Policy = new ContextPolicy
            {
                MaxTokens = maxTokens,
                MaxWireTokens = maxWireTokens,
                MaxSources = maxSources,
                RetrievalLaneTimeout = TimeSpan.FromMilliseconds(timeoutMs)
            }
        };

        var pack = await engine.BuildContextPackAsync(packRequest, ct).ConfigureAwait(false);
        if (pack.Coverage.SourceValidation == "validated-pruned")
        {
            // Revalidation invalidated stale cached files; force a fresh corpus snapshot on retry.
            lock (corpusLock) { attemptCorpus = null; }
            return await engine.BuildContextPackAsync(packRequest, ct).ConfigureAwait(false);
        }
        return pack;
    }

    private static string NormalizeSuppliedPath(string raw)
    {
        var normalized = raw.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        return normalized.TrimStart('/');
    }
}

/// <summary>
/// Per-turn <see cref="IContextInjector"/> backed by <see cref="ICodingContextPackEngine"/>.
/// Contributes nothing (zero disk scans, zero tokens) when <see cref="CodingContextEngineOptions.Enabled"/>
/// or <see cref="ICodingContextEngineAvailability"/> is off, or when the user's message has no
/// substantive search tokens.
/// </summary>
public sealed class CodingContextEngineInjector(
    ICodingContextPackEngine engine,
    IOptions<CodingOptions> options,
    ICodingContextEngineAvailability? availability = null,
    IServiceScopeFactory? scopes = null,
    ActiveCodingWorkspaces? activeWorkspaces = null,
    CodingContextTurnOverrides? turnOverrides = null,
    CodingContextTelemetryStore? telemetryStore = null,
    CodingWorkingSetStore? workingSetStore = null) : IContextInjector
{
    public const string InjectorName = "codingContextEngine";
    private static readonly IReadOnlySet<string> WorkingSetOnlyLanes =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CodingContextLaneNames.WorkingSet };

    public string Name => InjectorName;

    public async Task<string?> BuildAsync(ContextInjectionRequest request, CancellationToken ct = default)
    {
        var o = options.Value;
        var routeWindowTokens = request.RouteContextWindowTokens ?? turnOverrides?.RouteContextWindowTokens(request.ConversationId);
        var resolvedBudget = CodingContextBudgetPolicy.Compute(o.ContextEngine, routeWindowTokens, request.EstimatedUsedContextTokens);
        var maxWireTokens = resolvedBudget.MaxWireTokens;
        if (turnOverrides?.TryGet(request.ConversationId, out var forced) == true)
        {
            if (!forced)
            {
                telemetryStore?.Record(CodingContextTurnTelemetry.Skipped(request.ConversationId, "disabled", "disabled", maxWireTokens));
                return null;
            }
        }
        else
        {
            if (!o.ContextEngine.Enabled)
            {
                telemetryStore?.Record(CodingContextTurnTelemetry.Skipped(request.ConversationId, "disabled", "disabled", maxWireTokens));
                return null;
            }
            if (availability is not null && !await availability.IsEnabledAsync(ct).ConfigureAwait(false))
            {
                telemetryStore?.Record(CodingContextTurnTelemetry.Skipped(request.ConversationId, "disabled", "disabled", maxWireTokens));
                return null;
            }
        }

        var rawQuery = request.AuthenticatedOriginalUserMessage ?? request.UserMessage ?? string.Empty;
        var admission = CodingContextRetrievalPolicy.Evaluate(rawQuery);
        var query = ContextQueryAnalyzer.StripSyntheticAnnotations(rawQuery).Trim();
        IReadOnlySet<string>? onlyLanes = null;

        if (!admission.ShouldRetrieve)
        {
            var canContinueWorkingSet = o.ContextEngine.IncludeWorkingSet
                && admission.ReasonCode == "conversational-ack"
                && CodingContextRetrievalPolicy.IsContinuationCommand(query)
                && workingSetStore is not null;

            if (!canContinueWorkingSet)
            {
                telemetryStore?.Record(CodingContextTurnTelemetry.Skipped(request.ConversationId, "skipped", admission.ReasonCode, maxWireTokens));
                return null;
            }

            var wsCheck = await ResolveWorkspaceAsync(request, o, ct).ConfigureAwait(false);
            if (wsCheck is null || !Directory.Exists(wsCheck.FullRoot)
                || workingSetStore!.TryGetSnapshot(request.ConversationId, wsCheck.FullRoot) is null)
            {
                telemetryStore?.Record(CodingContextTurnTelemetry.Skipped(request.ConversationId, "skipped", admission.ReasonCode, maxWireTokens));
                return null;
            }

            onlyLanes = WorkingSetOnlyLanes;
        }

        var workspace = await ResolveWorkspaceAsync(request, o, ct).ConfigureAwait(false);
        if (workspace is null || !Directory.Exists(workspace.FullRoot))
        {
            telemetryStore?.Record(CodingContextTurnTelemetry.Skipped(request.ConversationId, "skipped", "no-workspace", maxWireTokens));
            return null;
        }

        var sw = Stopwatch.StartNew();
        var pack = await engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = workspace.FullRoot,
            Query = query,
            ConversationId = request.ConversationId,
            ProfileId = request.ProfileId,
            Unattended = request.UnattendedAgentTurn,
            SuppressSavedChats = turnOverrides?.SuppressesSavedChats(request.ConversationId) == true,
            SuppliedSources = turnOverrides?.SuppliedSources(request.ConversationId) ?? [],
            OnlyLanes = onlyLanes,
            UserExtensionsDirectory = o.UserExtensionsDirectory,
            RouteContextWindowTokens = routeWindowTokens,
            EstimatedUsedContextTokens = request.EstimatedUsedContextTokens
        }, ct).ConfigureAwait(false);
        sw.Stop();

        telemetryStore?.Record(CodingContextTurnTelemetry.FromPack(
            request.ConversationId,
            pack,
            admission.ReasonCode,
            sw.Elapsed.TotalMilliseconds,
            maxWireTokens));

        if (pack.Items.Count == 0 || pack.HasBlockingAuditFailure)
            return null;

        request.CaptureWorkingContextSource?.Invoke(pack);
        foreach (var source in pack.Sources)
        {
            request.ObserveSource?.Invoke(new ContextSourceView(
                Kind: "ContextEngine:" + source.Kind,
                Key: source.RecordId,
                Label: source.Title,
                Decision: "Included",
                Characters: source.Excerpt?.Length ?? 0));
        }

        var block = KnowledgeContextPackFormatter.ToPromptBlock(pack, elementName: "coding-context-pack");
        if (request.CaptureEphemeralTurnContext is not null)
        {
            request.CaptureEphemeralTurnContext(block);
            return null;
        }

        return block;
    }

    private async Task<CodingWorkspace?> ResolveWorkspaceAsync(
        ContextInjectionRequest request,
        CodingOptions o,
        CancellationToken ct)
    {
        if (activeWorkspaces?.Get(request.ConversationId) is { } active) return active;
        if (!string.IsNullOrWhiteSpace(request.WorkspaceRoot)) return new CodingWorkspace { RepositoryRoot = request.WorkspaceRoot };
        if (scopes is null || !o.InstructionsFromWorkspaceResolver) return null;
        using var scope = scopes.CreateScope();
        return scope.ServiceProvider.GetService<ICodingWorkspaceResolver>() is { } resolver
            ? await resolver.ResolveAsync(request.ConversationId, ct).ConfigureAwait(false)
            : null;
    }
}

public sealed record CodingContextSearchInput
{
    /// <summary>Question or keywords to search across markdown docs, skills, saved chats, and workspace files.</summary>
    public string Query { get; init; } = string.Empty;

    /// <summary>Optional lane filter: coding-markdown, coding-skills, coding-chats, coding-workspace-files, coding-symbol-graph, coding-git-history, coding-working-set.</summary>
    public IReadOnlyList<string>? Lanes { get; init; }

    /// <summary>Optional maximum sources (1..20).</summary>
    public int? MaxSources { get; init; }
}

public sealed record CodingContextSearchHit(
    string Kind,
    string Title,
    string? Path,
    double Relevance,
    string Excerpt,
    string? SourceVersion);

public sealed record CodingContextSearchOutput(
    bool Enabled,
    string Status,
    int EstimatedTokens,
    int WireCharacters,
    IReadOnlyList<CodingContextSearchHit> Hits,
    IReadOnlyList<ContextLaneAttempt> Lanes,
    string Message);

/// <summary>
/// Explicit read-only <c>context.search</c> tool over <see cref="ICodingContextPackEngine"/> so
/// agents can search live-refreshed markdown docs, skills, past chats, and workspace files on demand.
/// </summary>
public static class CodingContextTools
{
    public const string SearchToolId = "context.search";
    public static IReadOnlyList<string> ToolIds { get; } = [SearchToolId];

    public static ToolDescriptor CreateSearchTool(
        ICodingContextPackEngine engine,
        Func<string?> workspaceRoot,
        Func<CodingOptions> options,
        ICodingContextEngineAvailability? availability = null,
        CodingContextTurnOverrides? turnOverrides = null,
        string ownerAgentId = "coding")
        => ToolDescriptor.Create<CodingContextSearchInput, CodingContextSearchOutput>(
            SearchToolId,
            ownerAgentId,
            "Search live-refreshed repository markdown files, discovered skills (SKILL.md), past chats, and workspace files using the shared SwarmCore Context Engine.",
            ToolCostClass.Cheap,
            ToolSideEffect.ReadOnly,
            async (input, ct) =>
            {
                var o = options();
                var turnConversationId = AsyncLocalCurrentTurnContextAccessor.Ambient?.ConversationId;
                bool enabled;
                if (turnOverrides?.TryGet(turnConversationId, out var forced) == true)
                    enabled = forced;
                else
                    enabled = o.ContextEngine.Enabled
                              && (availability is null || await availability.IsEnabledAsync(ct).ConfigureAwait(false));
                if (!enabled)
                    return new CodingContextSearchOutput(false, "disabled", 0, 0, [], [], "Context engine is turned off.");

                var query = (input.Query ?? string.Empty).Trim();
                if (query.Length == 0)
                    return new CodingContextSearchOutput(true, "empty-query", 0, 0, [], [], "Provide a non-empty query.");

                var root = workspaceRoot();
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                    return new CodingContextSearchOutput(true, "no-workspace", 0, 0, [], [], "No workspace is open.");

                var overrideOpts = input.MaxSources is { } maxSources
                    ? new CodingContextEngineOptions
                    {
                        Enabled = o.ContextEngine.Enabled,
                        MaxTokens = o.ContextEngine.MaxTokens,
                        MaxWireTokens = o.ContextEngine.MaxWireTokens,
                        MaxSources = Math.Clamp(maxSources, 1, 20),
                        LaneTimeoutMs = o.ContextEngine.LaneTimeoutMs,
                        IncludeMarkdown = o.ContextEngine.IncludeMarkdown,
                        IncludeSkills = o.ContextEngine.IncludeSkills,
                        IncludeChats = o.ContextEngine.IncludeChats,
                        IncludeWorkspaceFiles = o.ContextEngine.IncludeWorkspaceFiles,
                        IncludeSymbolGraph = o.ContextEngine.IncludeSymbolGraph,
                        IncludeGitHistory = o.ContextEngine.IncludeGitHistory,
                        IncludeWorkingSet = o.ContextEngine.IncludeWorkingSet,
                        RevalidateSources = o.ContextEngine.RevalidateSources,
                        MaxMarkdownFiles = o.ContextEngine.MaxMarkdownFiles,
                        MaxMarkdownFileBytes = o.ContextEngine.MaxMarkdownFileBytes,
                        MaxChatSessions = o.ContextEngine.MaxChatSessions,
                        MaxWorkspaceFiles = o.ContextEngine.MaxWorkspaceFiles,
                        MaxCodeFiles = o.ContextEngine.MaxCodeFiles,
                        MaxCodeFileBytes = o.ContextEngine.MaxCodeFileBytes,
                        MaxGitCommits = o.ContextEngine.MaxGitCommits
                    }
                    : null;

                var laneFilter = input.Lanes is { Count: > 0 }
                    ? new HashSet<string>(input.Lanes.Where(static l => !string.IsNullOrWhiteSpace(l)), StringComparer.OrdinalIgnoreCase)
                    : null;

                var pack = await engine.BuildAsync(new CodingContextQueryRequest
                {
                    WorkspaceRoot = root,
                    Query = query,
                    ConversationId = turnConversationId,
                    SuppressSavedChats = turnOverrides?.SuppressesSavedChats(turnConversationId) == true,
                    SuppliedSources = turnOverrides?.SuppliedSources(turnConversationId) ?? [],
                    Purpose = "context-search-tool",
                    OnlyLanes = laneFilter,
                    OptionsOverride = overrideOpts,
                    UserExtensionsDirectory = o.UserExtensionsDirectory,
                    RouteContextWindowTokens = turnOverrides?.RouteContextWindowTokens(turnConversationId)
                }, ct).ConfigureAwait(false);

                if (pack.HasBlockingAuditFailure)
                {
                    return new CodingContextSearchOutput(
                        true,
                        "audit-blocked",
                        0,
                        0,
                        [],
                        pack.Coverage.Attempts,
                        "Context pack failed grounding/provenance audit and was withheld.");
                }

                var sourcesById = pack.Sources.ToDictionary(static s => s.Id, StringComparer.Ordinal);
                var hits = pack.Items.Select(item =>
                {
                    var src = item.SourceIds.Select(id => sourcesById.TryGetValue(id, out var s) ? s : null).FirstOrDefault(static s => s is not null);
                    return new CodingContextSearchHit(
                        src?.Kind ?? item.Kind,
                        src?.Title ?? item.Id,
                        src?.RecordId,
                        Math.Round(item.Relevance, 3),
                        item.Text,
                        src?.SourceVersion);
                }).ToArray();

                return new CodingContextSearchOutput(
                    true,
                    pack.Coverage.Status,
                    pack.EstimatedTokens,
                    pack.WireCharacters,
                    hits,
                    pack.Coverage.Attempts,
                    hits.Length == 0 ? "No matching context found." : $"Found {hits.Length} grounded item(s) across {pack.Sources.Count} source(s).");
            });
}
