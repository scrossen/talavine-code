using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.Context;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.History;
using SwarmCore.Knowledge;

namespace SwarmCore.Coding.Context;

/// <summary>
/// Coding host over the shared <see cref="ContextPackEngine"/> in <c>SwarmCore.Knowledge</c>.
/// Runs live-refreshed markdown, skills, saved chats, and workspace-file retrieval lanes
/// concurrently inside a measured wire-token budget with source revalidation.
/// </summary>
public sealed class CodingContextPackEngine(
    CodingMarkdownCache markdownCache,
    IOptions<CodingOptions> codingOptions,
    IConversationHistorySource? historySource = null,
    ILogger<CodingContextPackEngine>? logger = null) : ICodingContextPackEngine
{
    private static readonly IReadOnlySet<string> CodingStrictWindowExemptKinds =
        new HashSet<string>(
            ContextTemporalFilter.DefaultStrictWindowExemptKinds.Concat(
            [
                "coding-markdown",
                "coding-skill",
                "coding-chat",
                "coding-workspace-file"
            ]),
            StringComparer.OrdinalIgnoreCase);

    public async Task<ContextPack> BuildAsync(CodingContextQueryRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var opts = request.OptionsOverride ?? codingOptions.Value.ContextEngine;
        var lanes = new List<IContextRetrievalLane>(4);
        var reviewedPaths = request.SuppliedSources.Where(s => s.Label is not null && s.Kind is "File" or "Folder" or "Editor").ToArray();
        var pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool AlreadyReviewed(string path) => reviewedPaths.Any(s => string.Equals(s.Label, path, pathComparison)
            || s.Kind == "Folder" && s.Decision == "Excluded" && path.StartsWith(s.Label!.TrimEnd('/') + "/", pathComparison));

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
            lanes.Add(new CodingMarkdownContextLane(request.WorkspaceRoot, markdownCache, opts, AlreadyReviewed, GetAttemptCorpus));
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

        var engine = new ContextPackEngine(
            lanes,
            freshnessProvider: new CodingContextFreshnessProvider(request.WorkspaceRoot),
            auditor: new CodingContextPackAuditor(),
            repairService: CodingContextPackRepairService.Instance,
            revalidationService: opts.RevalidateSources
                ? new CodingContextSourceRevalidationService(opts.MaxMarkdownFileBytes, markdownCache)
                : null,
            options: new ContextPackEngineOptions
            {
                StrictWindowExemptKinds = CodingStrictWindowExemptKinds,
                GroupDiversificationTagPrefixes = [ContextPackTrimmer.GroupTagPrefix, ContextPackTrimmer.ThreadTagPrefix],
                LaneDiversificationTagPrefix = ContextPackTrimmer.LaneTagPrefix,
                TermFrequencyProvider = opts.IncludeMarkdown
                    ? new CodingContextTermFrequencyProvider(GetAttemptCorpus)
                    : null,
                WireCharacterMeasurer = static p => KnowledgeContextPackFormatter.Render(p, "coding-context-pack").Length
            },
            logger: logger);

        var maxTokens = Math.Clamp(opts.MaxTokens, 200, 16_000);
        var maxWireTokens = Math.Clamp(opts.MaxWireTokens, 256, 32_000);
        var maxSources = Math.Clamp(opts.MaxSources, 1, 32);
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
    CodingContextTurnOverrides? turnOverrides = null) : IContextInjector
{
    public const string InjectorName = "codingContextEngine";

    public string Name => InjectorName;

    public async Task<string?> BuildAsync(ContextInjectionRequest request, CancellationToken ct = default)
    {
        var o = options.Value;
        if (turnOverrides?.TryGet(request.ConversationId, out var forced) == true)
        {
            if (!forced) return null;
        }
        else
        {
            if (!o.ContextEngine.Enabled) return null;
            if (availability is not null && !await availability.IsEnabledAsync(ct).ConfigureAwait(false))
                return null;
        }

        var rawQuery = request.AuthenticatedOriginalUserMessage ?? request.UserMessage ?? string.Empty;
        var admission = CodingContextRetrievalPolicy.Evaluate(rawQuery);
        if (!admission.ShouldRetrieve)
            return null;

        var query = ContextQueryAnalyzer.StripSyntheticAnnotations(rawQuery).Trim();

        var workspace = await ResolveWorkspaceAsync(request, o, ct).ConfigureAwait(false);
        if (workspace is null || !Directory.Exists(workspace.FullRoot))
            return null;

        var pack = await engine.BuildAsync(new CodingContextQueryRequest
        {
            WorkspaceRoot = workspace.FullRoot,
            Query = query,
            ConversationId = request.ConversationId,
            ProfileId = request.ProfileId,
            Unattended = request.UnattendedAgentTurn,
            SuppressSavedChats = turnOverrides?.SuppressesSavedChats(request.ConversationId) == true,
            SuppliedSources = turnOverrides?.SuppliedSources(request.ConversationId) ?? [],
            UserExtensionsDirectory = o.UserExtensionsDirectory
        }, ct).ConfigureAwait(false);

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

    /// <summary>Optional lane filter: coding-markdown, coding-skills, coding-chats, coding-workspace-files.</summary>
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
                        RevalidateSources = o.ContextEngine.RevalidateSources,
                        MaxMarkdownFiles = o.ContextEngine.MaxMarkdownFiles,
                        MaxMarkdownFileBytes = o.ContextEngine.MaxMarkdownFileBytes,
                        MaxChatSessions = o.ContextEngine.MaxChatSessions,
                        MaxWorkspaceFiles = o.ContextEngine.MaxWorkspaceFiles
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
                    UserExtensionsDirectory = o.UserExtensionsDirectory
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
