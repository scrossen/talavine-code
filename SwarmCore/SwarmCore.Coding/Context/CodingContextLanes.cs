using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Context;
using SwarmCore.Coding.Crystals;
using SwarmCore.Coding.Extensions;
using SwarmCore.Coding.History;
using SwarmCore.Coding.Prompting;
using SwarmCore.Knowledge;

namespace SwarmCore.Coding.Context;

/// <summary>Stable lane identifiers used by <see cref="CodingContextPackEngine"/> and A/B benchmarks.</summary>
public static class CodingContextLaneNames
{
    public const string Markdown = "coding-markdown";
    public const string Skills = "coding-skills";
    public const string Chats = "coding-chats";
    public const string WorkspaceFiles = "coding-workspace-files";
    public const string SymbolGraph = "coding-symbol-graph";
    public const string GitHistory = "coding-git-history";
    public const string WorkingSet = "coding-working-set";
}

/// <summary>Deterministic workspace scope IDs for <see cref="ContextSource.AccountId"/>.</summary>
internal static class CodingWorkspaceScopeId
{
    public static Guid ForWorkspace(string workspaceRoot)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            normalized = normalized.ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("coding-workspace:" + normalized));
        return new Guid(hash.AsSpan(0, 16));
    }
}

/// <summary>
/// Workspace-level <see cref="IContextTermFrequencyProvider"/> backed by the live-refreshed
/// <see cref="CodingWorkspaceCorpusSnapshot"/> so <see cref="ContextPackEngine"/>,
/// <see cref="ContextPackTrimmer"/>, every coding retrieval lane, and <see cref="CodingContextPackAuditor"/>
/// share exact repository corpus IDF statistics without extra disk walks.
/// </summary>
public sealed class CodingContextTermFrequencyProvider(
    Func<CancellationToken, CodingWorkspaceCorpusSnapshot> getCorpus) : IContextTermFrequencyProvider
{
    public Task<ContextTermFrequencies> GetTermFrequenciesAsync(
        ContextPackRequest request,
        IReadOnlyCollection<string> terms,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var corpus = getCorpus(ct);
        return Task.FromResult(corpus.BuildTermFrequencies(terms));
    }
}

/// <summary>
/// Phase 1 lane searching live-refreshed repository markdown files (<c>MEMORY.md</c>,
/// <c>memory/*.md</c>, <c>docs/*.md</c>, <c>agent-recipes/*.md</c>, <c>README.md</c>, etc.).
/// Any edit, creation, or deletion on disk is reflected on the very next query.
/// </summary>
public sealed class CodingMarkdownContextLane(
    string workspaceRoot,
    CodingMarkdownCache cache,
    CodingContextEngineOptions options,
    Func<string, bool>? isReviewed = null,
    Func<CancellationToken, CodingWorkspaceCorpusSnapshot>? getCorpus = null,
    int maxExcerptChars = 700,
    IMarkdownCrystalStore? crystalStore = null,
    IMarkdownCrystalPolicyProvider? crystalPolicy = null) : IContextRetrievalLane
{
    private const int MaxBoilerplateSiblings = 2;
    private readonly int _maxExcerptChars = Math.Clamp(maxExcerptChars, 400, 4_000);

    public string Name => CodingContextLaneNames.Markdown;
    public int Phase => 1;
    public int Order => 1;

    public async Task CollectAsync(ContextLaneExecutionContext context, CancellationToken ct = default)
    {
        var corpus = getCorpus is not null
            ? getCorpus(ct)
            : cache.GetWorkspaceCorpus(
                workspaceRoot,
                options.MaxMarkdownFiles,
                options.MaxMarkdownFileBytes,
                ct);
        if (corpus.AllSections.Count == 0) return;

        // Discover any already-compiled fresh Knowledge Crystals so Context Engine coordinates
        // seamlessly with Crystals (no recompilation on the hot retrieval path; fail-safe on errors).
        var freshCrystalPaths = await LoadFreshCrystalSourcePathsAsync(ct).ConfigureAwait(false);

        var cleanQuery = ContextQueryAnalyzer.StripSyntheticAnnotations(context.Request.Query);
        var anchors = ContextQueryAnalyzer.ExtractStrictAnchors(cleanQuery);
        var workspaceId = CodingWorkspaceScopeId.ForWorkspace(workspaceRoot);
        var batches = BuildAnchorBatches(cleanQuery, anchors, corpus, context.TermFrequencies);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var boilerplateSiblings = new Dictionary<string, int>(StringComparer.Ordinal);

        await ContextRetrievalFusion.AdmitRoundRobinAsync(
            batches,
            laneCap: 12,
            allowFallbackWhenPrimaryEmpty: true,
            async (query, hit, _, token) =>
            {
                var sec = hit.Section;
                var itemId = $"md:{sec.RelativePath}#L{sec.StartLine}-{sec.EndLine}";
                if (!seen.Add(itemId) || isReviewed?.Invoke(sec.RelativePath) == true) return false;

                var siblingKey = BuildBoilerplateSiblingKey(sec);
                if (siblingKey is not null
                    && boilerplateSiblings.TryGetValue(siblingKey, out var siblingCount)
                    && siblingCount >= MaxBoilerplateSiblings)
                {
                    return false;
                }

                if (PromptEvidence.ContainsCredential(sec.Content)
                    || !await PromptEvidence.MayNameAsync(workspaceRoot, sec.RelativePath, token).ConfigureAwait(false))
                {
                    return false;
                }

                if (siblingKey is not null)
                    boilerplateSiblings[siblingKey] = boilerplateSiblings.GetValueOrDefault(siblingKey) + 1;

                var hasFreshCrystal = freshCrystalPaths.Contains(sec.RelativePath);
                var sourceId = $"md-src:{sec.RelativePath}#L{sec.StartLine}-{sec.EndLine}";
                var excerpt = Clip(sec.Content, 360);
                context.Sources.Add(new ContextSource
                {
                    Id = sourceId,
                    Kind = "markdown",
                    Title = $"{sec.RelativePath} — {sec.Heading}",
                    AccountId = workspaceId,
                    RecordId = sec.RelativePath,
                    Uri = sec.FullPath,
                    ObservedAt = sec.LastWriteUtc,
                    SourceVersion = sec.FileSha256,
                    Excerpt = excerpt
                });

                var tags = new List<string> { ContextPackTrimmer.GroupTagPrefix + "md:" + sec.RelativePath, "lane:markdown" };
                if (hasFreshCrystal) tags.Add("crystal-backed");
                if (hit.ExactPhraseMatch || ContextQueryAnalyzer.MatchesAnyQuotedPhrase(sec.Content, anchors.QuotedPhrases)
                    || ContextQueryAnalyzer.MatchesAnyQuotedPhrase(sec.Heading, anchors.QuotedPhrases))
                {
                    tags.Add("exact-phrase-match");
                }

                var headerTag = hasFreshCrystal
                    ? $"[{sec.RelativePath}#L{sec.StartLine}-L{sec.EndLine} | {sec.Heading} | crystal:available]"
                    : $"[{sec.RelativePath}#L{sec.StartLine}-L{sec.EndLine} | {sec.Heading}]";

                context.Items.Add(new ContextItem
                {
                    Id = itemId,
                    Kind = "coding-markdown",
                    Text = $"{headerTag}\n{Clip(sec.Content, _maxExcerptChars)}",
                    Relevance = hit.Score,
                    Confidence = hit.HeadingMatch || hit.ExactPhraseMatch ? 0.92 : 0.82,
                    ObservedAt = sec.LastWriteUtc,
                    IsUserConfirmed = false,
                    IsActionable = false,
                    SourceIds = [sourceId],
                    Tags = tags
                });
                return true;
            },
            ct: ct).ConfigureAwait(false);
    }

    private async Task<HashSet<string>> LoadFreshCrystalSourcePathsAsync(CancellationToken ct)
    {
        var comparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var set = new HashSet<string>(comparer);
        if (crystalStore is null) return set;

        try
        {
            var summaries = await crystalStore.ListAsync(workspaceRoot, ct).ConfigureAwait(false);
            if (summaries.Count == 0) return set;
            var protectedPaths = crystalPolicy?.ProtectedPaths;
            foreach (var summary in summaries)
            {
                if (string.IsNullOrWhiteSpace(summary.SourceFile)) continue;
                var doc = await crystalStore.GetByNameAsync(workspaceRoot, summary.Name, ct).ConfigureAwait(false);
                if (doc is null) continue;
                var freshness = MarkdownCrystalRunner.CheckFreshness(doc, workspaceRoot, protectedPaths);
                if (freshness.Status == MarkdownCrystalFreshnessStatus.Fresh)
                    set.Add(summary.SourceFile.Replace('\\', '/').TrimStart('/'));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // Crystal metadata enrichment is strictly advisory; never block markdown retrieval.
        }
        return set;
    }

    private static string? BuildBoilerplateSiblingKey(MarkdownSectionEntry sec)
    {
        var lastSlash = sec.RelativePath.LastIndexOf('/');
        var parentDir = lastSlash >= 0 ? sec.RelativePath[..lastSlash] : string.Empty;

        var headingSig = NormalizeBoilerplateText(sec.Heading);
        var bodySig = NormalizeBoilerplateText(sec.Content);
        if (headingSig.Length == 0 && bodySig.Length == 0)
            return null;

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(headingSig + "\n" + bodySig)));
        return $"{parentDir.ToLowerInvariant()}\0{hash}";
    }

    private static string NormalizeBoilerplateText(ReadOnlySpan<char> text)
    {
        var sb = new StringBuilder(text.Length);
        var pendingSpace = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsDigit(ch)) continue;
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    private static IReadOnlyList<RoundRobinQueryBatch<string, MarkdownSearchHit>> BuildAnchorBatches(
        string query,
        ContextQueryAnchors anchors,
        CodingWorkspaceCorpusSnapshot corpus,
        ContextTermFrequencies? termFrequencies)
    {
        var batches = new List<RoundRobinQueryBatch<string, MarkdownSearchHit>>();

        // Quoted phrases execute first as literal phrase queries ahead of broader token matching.
        foreach (var quoted in anchors.QuotedPhrases)
        {
            var phraseQuery = $"\"{quoted}\"";
            var hits = CodingMarkdownCache.Search(corpus, phraseQuery, limit: 64, termFrequencies);
            if (hits.Count > 0)
                batches.Add(new RoundRobinQueryBatch<string, MarkdownSearchHit>(phraseQuery, hits, IsFallback: false));
        }

        if (anchors.HasQuotedOnlyAnchors)
            return batches;

        batches.Add(new RoundRobinQueryBatch<string, MarkdownSearchHit>(
            query,
            CodingMarkdownCache.Search(corpus, query, limit: 128, termFrequencies),
            IsFallback: false));

        var specificTerms = ContextQueryAnalyzer.BuildSpecificEvidenceTerms(query, []);
        foreach (var anchor in ContextQueryAnalyzer.BuildAnchoredQuestionQueries(query, specificTerms).Take(4))
        {
            var isFallback = anchor.StartsWith(ContextQueryAnalyzer.AnyTermQueryMarker, StringComparison.Ordinal);
            var cleaned = isFallback
                ? anchor[ContextQueryAnalyzer.AnyTermQueryMarker.Length..]
                : anchor;
            if (string.IsNullOrWhiteSpace(cleaned)
                || string.Equals(cleaned.Trim(), query.Trim(), StringComparison.OrdinalIgnoreCase)
                || batches.Any(b => string.Equals(b.Query.Trim(), cleaned.Trim(), StringComparison.OrdinalIgnoreCase)))
                continue;
            var hits = CodingMarkdownCache.Search(corpus, cleaned, limit: 48, termFrequencies);
            if (hits.Count > 0)
                batches.Add(new RoundRobinQueryBatch<string, MarkdownSearchHit>(cleaned, hits, IsFallback: isFallback));
        }

        return batches;
    }

    private static string Clip(string text, int maxChars)
        => text.Length <= maxChars ? text : text[..maxChars].TrimEnd() + " ...";
}

/// <summary>
/// Phase 1 lane searching discovered <c>SKILL.md</c> skills across user and repository roots
/// (<c>~/.swarmcode/skills/</c>, <c>.swarmcode/skills/</c>, <c>.claude/skills/</c>, <c>.agents/skills/</c>),
/// re-checking file modification timestamps so skill edits appear immediately.
/// </summary>
public sealed class CodingSkillsContextLane(
    string workspaceRoot,
    string? userExtensionsDirectory,
    CodingMarkdownCache cache,
    CodingContextEngineOptions options,
    Func<string, bool>? isReviewed = null) : IContextRetrievalLane
{
    public string Name => CodingContextLaneNames.Skills;
    public int Phase => 1;
    public int Order => 2;

    public Task CollectAsync(ContextLaneExecutionContext context, CancellationToken ct = default)
    {
        var skills = CodingSkillCatalog.Discover(workspaceRoot, userExtensionsDirectory);
        if (skills.Count == 0) return Task.CompletedTask;

        var cachedFiles = new List<(CodingSkill Skill, CachedMarkdownFile File)>(skills.Count);
        foreach (var skill in skills)
        {
            ct.ThrowIfCancellationRequested();
            var workspacePath = Path.GetRelativePath(workspaceRoot, skill.SkillFilePath).Replace('\\', '/');
            if (isReviewed?.Invoke(workspacePath) == true) continue;
            var rel = $"skill:{skill.Name}/SKILL.md";
            var file = cache.GetOrRefreshFile(skill.SkillFilePath, rel, options.MaxMarkdownFileBytes);
            if (file is not null) cachedFiles.Add((skill, file));
        }
        if (cachedFiles.Count == 0) return Task.CompletedTask;

        var cleanQuery = ContextQueryAnalyzer.StripSyntheticAnnotations(context.Request.Query);
        var anchors = ContextQueryAnalyzer.ExtractStrictAnchors(cleanQuery);
        var byPath = cachedFiles.ToDictionary(static x => x.File.RelativePath, static x => x.Skill, StringComparer.Ordinal);
        var skillFiles = cachedFiles.Select(static x => x.File).ToArray();
        var hits = CodingMarkdownCache.Search(skillFiles, cleanQuery, limit: 8, context.TermFrequencies);
        var workspaceId = CodingWorkspaceScopeId.ForWorkspace(workspaceRoot);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var hit in hits)
        {
            var sec = hit.Section;
            if (!byPath.TryGetValue(sec.RelativePath, out var skill) || PromptEvidence.ContainsCredential(skill.Description)
                || PromptEvidence.ContainsCredential(sec.Content)) continue;
            var itemId = $"skill:{skill.Name}#L{sec.StartLine}-{sec.EndLine}";
            if (!seen.Add(itemId)) continue;

            var sourceId = $"skill-src:{skill.Name}#L{sec.StartLine}-{sec.EndLine}";
            context.Sources.Add(new ContextSource
            {
                Id = sourceId,
                Kind = "skill",
                Title = $"Skill {skill.Name} ({skill.Description})",
                AccountId = workspaceId,
                RecordId = skill.Name,
                Uri = skill.SkillFilePath,
                ObservedAt = sec.LastWriteUtc,
                SourceVersion = sec.FileSha256,
                Excerpt = sec.Content.Length <= 320 ? sec.Content : sec.Content[..320].TrimEnd() + " ..."
            });

            var tags = new List<string> { ContextPackTrimmer.GroupTagPrefix + "skill:" + skill.Name, "lane:skills" };
            if (hit.ExactPhraseMatch || ContextQueryAnalyzer.MatchesAnyQuotedPhrase(sec.Content, anchors.QuotedPhrases))
                tags.Add("exact-phrase-match");

            context.Items.Add(new ContextItem
            {
                Id = itemId,
                Kind = "coding-skill",
                Text = $"[Skill: {skill.Name} — {skill.Description} | {sec.Heading}]\n{(sec.Content.Length <= 650 ? sec.Content : sec.Content[..650].TrimEnd() + " ...")}",
                Relevance = Math.Clamp(hit.Score + 0.04, 0.20, 0.98),
                Confidence = 0.90,
                ObservedAt = sec.LastWriteUtc,
                SourceIds = [sourceId],
                Tags = tags
            });
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Phase 1 lane searching saved coding chat sessions via <see cref="IConversationHistorySource"/>.
/// Skipped on unattended turns, excludes the currently active conversation to avoid self-echo,
/// and skips host-authored continuation prompts.
/// </summary>
public sealed class CodingChatsContextLane(
    string workspaceRoot,
    IConversationHistorySource? historySource,
    string? activeConversationId,
    bool unattended,
    CodingContextEngineOptions options) : IContextRetrievalLane
{
    public string Name => CodingContextLaneNames.Chats;
    public int Phase => 1;
    public int Order => 3;

    public async Task CollectAsync(ContextLaneExecutionContext context, CancellationToken ct = default)
    {
        if (unattended || historySource is null) return;

        var cleanQuery = ContextQueryAnalyzer.StripSyntheticAnnotations(context.Request.Query);
        var anchors = ContextQueryAnalyzer.ExtractStrictAnchors(cleanQuery);
        var queryTerms = CodingMarkdownCache.Tokenize(cleanQuery)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (queryTerms.Length == 0 && anchors.QuotedPhrases.Count == 0) return;

        var sessions = await historySource.LoadAsync(new HistoryScope(Project: workspaceRoot) { ExcludeTemporary = true }, ct).ConfigureAwait(false);
        if (sessions.Count == 0) return;

        var workspaceId = CodingWorkspaceScopeId.ForWorkspace(workspaceRoot);
        var bounded = sessions
            .Where(s => Path.IsPathFullyQualified(s.Project) && CodingWorkspaceScopeId.ForWorkspace(s.Project) == workspaceId
                        && !string.Equals(s.Id, activeConversationId, StringComparison.OrdinalIgnoreCase))
            .Take(Math.Clamp(options.MaxChatSessions, 1, 500))
            .ToArray();
        if (bounded.Length == 0) return;

        var hasCorpusIdf = context.TermFrequencies?.HasCorpus == true && queryTerms.Length > 0;
        var avgIdf = hasCorpusIdf
            ? Math.Max(0.1, queryTerms.Average(t => context.TermFrequencies!.InverseDocumentFrequency(t)))
            : 1.0;

        var minTerms = queryTerms.Length >= 3 ? 2 : 1;
        var candidates = new List<(HistorySessionDocument Session, HistoryTurn? Turn, string Snippet, double Score, int Matched, bool ExactPhrase)>();

        foreach (var session in bounded)
        {
            ct.ThrowIfCancellationRequested();
            var titleTokens = new HashSet<string>(CodingMarkdownCache.Tokenize(session.Title), StringComparer.OrdinalIgnoreCase);
            var titleMatchesQuote = anchors.QuotedPhrases.Count > 0
                && ContextQueryAnalyzer.MatchesAnyQuotedPhrase(session.Title, anchors.QuotedPhrases);

            HistoryTurn? bestTurn = null;
            var bestScore = 0.0;
            var bestMatched = 0;
            var bestSnippet = string.Empty;
            var bestExactPhrase = false;

            foreach (var turn in session.Turns)
            {
                if (turn.IsContinuation) continue;
                var combined = string.IsNullOrWhiteSpace(turn.AssistantText)
                    ? turn.UserText
                    : turn.UserText + "\n" + turn.AssistantText;
                var turnTokens = new HashSet<string>(CodingMarkdownCache.Tokenize(combined), StringComparer.OrdinalIgnoreCase);
                var matchesQuote = titleMatchesQuote
                    || (anchors.QuotedPhrases.Count > 0 && ContextQueryAnalyzer.MatchesAnyQuotedPhrase(combined, anchors.QuotedPhrases));

                var matched = 0;
                var weight = 0.0;
                foreach (var term in queryTerms)
                {
                    var inTitle = titleTokens.Contains(term);
                    var inTurn = turnTokens.Contains(term)
                                 || (term.Length >= 5 && turnTokens.Any(t => t.StartsWith(term, StringComparison.OrdinalIgnoreCase)));
                    if (!inTitle && !inTurn) continue;
                    matched++;
                    var idfFactor = hasCorpusIdf
                        ? Math.Clamp(context.TermFrequencies!.InverseDocumentFrequency(term) / avgIdf, 0.35, 2.5)
                        : 1.0;
                    weight += ((inTitle ? 1.8 : 0.0) + (inTurn ? 1.0 : 0.0) + (CodingMarkdownCache.IsCodeLikeIdentifier(term) ? 0.6 : 0.0)) * idfFactor;
                }

                if (!matchesQuote && matched < minTerms) continue;
                if (matchesQuote) weight += 4.0;
                var coverage = queryTerms.Length == 0 ? 1.0 : (double)matched / queryTerms.Length;
                var score = matchesQuote
                    ? Math.Clamp(0.68 + (0.26 * (1.0 - Math.Exp(-weight / 4.5))), 0.68, 0.94)
                    : Math.Clamp(0.24 + (0.44 * coverage) + (0.28 * (1.0 - Math.Exp(-weight / 4.0))), 0.20, 0.94);
                if (score > bestScore)
                {
                    var reply = string.IsNullOrWhiteSpace(turn.AssistantText)
                        ? ""
                        : "\nReply: " + Clip(turn.AssistantText.Trim(), 360);
                    var snippet = $"Asked: {Clip(turn.UserText.Trim(), 240)}{reply}";
                    if (PromptEvidence.ContainsCredential(snippet)) continue;
                    bestScore = score;
                    bestMatched = matched;
                    bestTurn = turn;
                    bestSnippet = snippet;
                    bestExactPhrase = matchesQuote;
                }
            }

            if (bestTurn is null)
            {
                // Title-only match fallback when every query term or a quoted phrase appears in the session title.
                var titleMatched = queryTerms.Count(titleTokens.Contains);
                if ((titleMatchesQuote || titleMatched >= minTerms) && !PromptEvidence.ContainsCredential(session.Title))
                {
                    bestMatched = titleMatched;
                    bestExactPhrase = titleMatchesQuote;
                    bestScore = titleMatchesQuote
                        ? 0.82
                        : Math.Clamp(0.30 + (0.45 * titleMatched / Math.Max(1, queryTerms.Length)), 0.25, 0.80);
                    bestSnippet = $"Session title: {session.Title}";
                }
            }

            if (bestScore > 0)
                candidates.Add((session, bestTurn, bestSnippet, bestScore, bestMatched, bestExactPhrase));
        }

        foreach (var hit in candidates
                     .OrderByDescending(static c => c.ExactPhrase)
                     .ThenByDescending(static c => c.Score)
                     .ThenByDescending(static c => c.Matched)
                     .ThenByDescending(static c => c.Session.LastActivityUtc)
                     .Take(8))
        {
            var observed = new DateTimeOffset(DateTime.SpecifyKind(
                hit.Turn?.CreatedUtc ?? hit.Session.LastActivityUtc, DateTimeKind.Utc));
            var turnKey = hit.Turn?.Id?.ToString("N") ?? "title";
            var itemId = $"chat:{hit.Session.Id}:{turnKey}";
            var sourceId = $"chat-src:{hit.Session.Id}:{turnKey}";

            context.Sources.Add(new ContextSource
            {
                Id = sourceId,
                Kind = "chat",
                Title = $"Chat \"{hit.Session.Title}\" ({hit.Session.ProjectName})",
                AccountId = workspaceId,
                RecordId = hit.Session.Id,
                ObservedAt = observed,
                Excerpt = Clip(hit.Snippet, 320)
            });

            var tags = new List<string> { ContextPackTrimmer.GroupTagPrefix + "chat:" + hit.Session.Id, "lane:chats" };
            if (hit.ExactPhrase) tags.Add("exact-phrase-match");

            context.Items.Add(new ContextItem
            {
                Id = itemId,
                Kind = "coding-chat",
                Text = $"[Past chat: {hit.Session.Title} ({observed:yyyy-MM-dd})]\n{hit.Snippet}",
                Relevance = hit.Score,
                Confidence = 0.78,
                ObservedAt = observed,
                SourceIds = [sourceId],
                Tags = tags
            });
        }
    }

    private static string Clip(string text, int maxChars)
        => text.Length <= maxChars ? text : text[..maxChars].TrimEnd() + " ...";
}

/// <summary>
/// Phase 1 lane surfacing matching non-markdown repository file paths (code, config, scripts)
/// so agents jump straight to the right files without burning exploratory <c>code.glob</c> turns.
/// </summary>
public sealed class CodingWorkspaceFilesContextLane(
    string workspaceRoot,
    CodingContextEngineOptions options,
    Func<string, bool>? isReviewed = null) : IContextRetrievalLane
{
    private static readonly Regex ExplicitPathPattern = new(
        @"(?:^|[\s(\[""'`])(?<path>[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)+\.[A-Za-z0-9]{1,8})\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".vscode", ".build", ".local", ".tmp", ".release", ".dotnet",
        "bin", "obj", "node_modules", "packages", "TestResults", "Agent Handoff",
        "artifacts", "logs", "dist", "out"
    };

    private static readonly WorkspaceDirectoryCache DirectoryCache = new();

    internal static void ClearDirectoryCache() => DirectoryCache.Clear();

    internal static void EvictParentDirectory(string filePath) => DirectoryCache.EvictParentOf(filePath);

    public string Name => CodingContextLaneNames.WorkspaceFiles;
    public int Phase => 1;
    public int Order => 4;

    public async Task CollectAsync(ContextLaneExecutionContext context, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return;

        var cleanQuery = ContextQueryAnalyzer.StripSyntheticAnnotations(context.Request.Query);
        var anchors = ContextQueryAnalyzer.ExtractStrictAnchors(cleanQuery);
        var queryTerms = CodingMarkdownCache.Tokenize(cleanQuery)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (queryTerms.Length == 0 && anchors.QuotedPhrases.Count == 0) return;

        var hasCorpusIdf = context.TermFrequencies?.HasCorpus == true && queryTerms.Length > 0;
        var avgIdf = hasCorpusIdf
            ? Math.Max(0.1, queryTerms.Average(t => context.TermFrequencies!.InverseDocumentFrequency(t)))
            : 1.0;

        var eligibleTerms = queryTerms.Where(static t => t.Length >= 3).ToArray();
        var termIdfFactors = new double[eligibleTerms.Length];
        var termIsCodeLike = new bool[eligibleTerms.Length];
        for (var i = 0; i < eligibleTerms.Length; i++)
        {
            var term = eligibleTerms[i];
            termIdfFactors[i] = hasCorpusIdf
                ? Math.Clamp(context.TermFrequencies!.InverseDocumentFrequency(term) / avgIdf, 0.4, 2.5)
                : 1.0;
            termIsCodeLike[i] = CodingMarkdownCache.IsCodeLikeIdentifier(term);
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var hits = new List<(string RelativePath, string FullPath, double Score, int Matched)>();
        var seenRel = new HashSet<string>(
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal);

        // O(1) fast path: probe any explicit relative file paths named directly in the query.
        var rootPrefix = root + Path.DirectorySeparatorChar;
        var pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        foreach (Match match in ExplicitPathPattern.Matches(cleanQuery))
        {
            var candidateRel = match.Groups["path"].Value.Replace('\\', '/').TrimStart('/');
            if (candidateRel.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                || candidateRel.Contains("..", StringComparison.Ordinal)
                || isReviewed?.Invoke(candidateRel) == true
                || !seenRel.Add(candidateRel))
                continue;

            var candidateFull = Path.GetFullPath(Path.Combine(root, candidateRel));
            if (!candidateFull.StartsWith(rootPrefix, pathComparison)) continue;

            try
            {
                var info = new FileInfo(candidateFull);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                hits.Add((candidateRel, candidateFull, 0.96, Math.Max(2, queryTerms.Length)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var scanned = 0;
        var visitedDirs = 0;
        var maxFiles = Math.Clamp(options.MaxWorkspaceFiles, 100, 20_000);
        var maxDirs = Math.Max(maxFiles, 4_096);
        var hasQuotedPhrases = anchors.QuotedPhrases.Count > 0;
        var termInRelPrefix = new bool[eligibleTerms.Length];
        var queue = new Queue<(string Dir, string RelPrefix, int Depth)>();
        queue.Enqueue((root, string.Empty, 0));

        while (queue.Count > 0 && scanned < maxFiles && visitedDirs < maxDirs)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, relPrefix, depth) = queue.Dequeue();
            visitedDirs++;

            var listing = DirectoryCache.GetOrRefresh(dir, IgnoredDirectories, checkReparsePoint: depth > 0);
            if (listing is null) continue;

            var anyTermInRelPrefix = false;
            if (relPrefix.Length > 0)
            {
                for (var i = 0; i < eligibleTerms.Length; i++)
                {
                    var present = relPrefix.Contains(eligibleTerms[i], StringComparison.OrdinalIgnoreCase);
                    termInRelPrefix[i] = present;
                    if (present) anyTermInRelPrefix = true;
                }
            }
            else
            {
                Array.Clear(termInRelPrefix);
            }

            foreach (var rawFileName in listing.NonMdFileNames)
            {
                if (scanned >= maxFiles) break;
                scanned++;

                if (!hasQuotedPhrases && !anyTermInRelPrefix)
                {
                    var anyInFile = false;
                    for (var i = 0; i < eligibleTerms.Length; i++)
                    {
                        if (rawFileName.Contains(eligibleTerms[i], StringComparison.OrdinalIgnoreCase))
                        {
                            anyInFile = true;
                            break;
                        }
                    }
                    if (!anyInFile) continue;
                }

                var rel = relPrefix.Length == 0 ? rawFileName : string.Concat(relPrefix, "/", rawFileName);
                if (isReviewed?.Invoke(rel) == true || seenRel.Contains(rel)) continue;
                var fileName = Path.GetFileNameWithoutExtension(rawFileName);

                var matched = 0;
                var score = 0.0;
                var exactFileName = false;
                var matchesQuote = hasQuotedPhrases
                    && ContextQueryAnalyzer.MatchesAnyQuotedPhrase(rel, anchors.QuotedPhrases);
                if (matchesQuote)
                {
                    exactFileName = true;
                    score += 4.5;
                }

                for (var i = 0; i < eligibleTerms.Length; i++)
                {
                    var term = eligibleTerms[i];
                    var inFile = fileName.Contains(term, StringComparison.OrdinalIgnoreCase);
                    var inPath = !inFile && (termInRelPrefix[i] || rawFileName.Contains(term, StringComparison.OrdinalIgnoreCase));
                    if (!inFile && !inPath) continue;

                    matched++;
                    var idfFactor = termIdfFactors[i];
                    if (string.Equals(fileName, term, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(rawFileName, term, StringComparison.OrdinalIgnoreCase))
                    {
                        exactFileName = true;
                        score += 3.0 * idfFactor;
                    }
                    else
                    {
                        score += (inFile ? 1.8 : 0.9) * idfFactor;
                    }
                    if (termIsCodeLike[i])
                        score += 0.8 * idfFactor;
                }

                if (matched == 0 && !matchesQuote) continue;
                if (!matchesQuote && queryTerms.Length >= 3 && matched < 2 && !exactFileName) continue;

                seenRel.Add(rel);
                var coverage = queryTerms.Length == 0 ? 1.0 : (double)matched / queryTerms.Length;
                var normalized = Math.Clamp(0.25 + (0.35 * coverage) + (0.32 * (1.0 - Math.Exp(-score / 3.5))), 0.25, 0.95);
                hits.Add((rel, Path.Combine(dir, rawFileName), normalized, matched));
            }

            if (depth >= 8 || scanned >= maxFiles) continue;
            foreach (var subName in listing.SubdirNames)
            {
                var subRel = relPrefix.Length == 0 ? subName : string.Concat(relPrefix, "/", subName);
                queue.Enqueue((Path.Combine(dir, subName), subRel, depth + 1));
            }
        }

        var workspaceId = CodingWorkspaceScopeId.ForWorkspace(workspaceRoot);
        var admitted = 0;
        foreach (var hit in hits
                     .OrderByDescending(static h => h.Score)
                     .ThenByDescending(static h => h.Matched)
                     .ThenBy(static h => h.RelativePath, StringComparer.Ordinal)
                     .Take(32))
        {
            DateTimeOffset lastWriteUtc;
            try
            {
                var info = new FileInfo(hit.FullPath);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    DirectoryCache.EvictParentOf(hit.FullPath);
                    continue;
                }
                lastWriteUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DirectoryCache.EvictParentOf(hit.FullPath);
                continue;
            }

            if (!await PromptEvidence.MayNameAsync(root, hit.RelativePath, ct).ConfigureAwait(false)) continue;
            var (_, decision) = await PromptEvidence.ReadAsync(root, hit.RelativePath, ct).ConfigureAwait(false);
            if (decision is "Withheld" or "Unavailable")
            {
                if (decision == "Unavailable")
                    DirectoryCache.EvictParentOf(hit.FullPath);
                continue;
            }

            var itemId = $"file:{hit.RelativePath}";
            var sourceId = $"file-src:{hit.RelativePath}";
            context.Sources.Add(new ContextSource
            {
                Id = sourceId,
                Kind = "workspace-file",
                Title = hit.RelativePath,
                AccountId = workspaceId,
                RecordId = hit.RelativePath,
                Uri = hit.FullPath,
                ObservedAt = lastWriteUtc,
                Excerpt = $"Workspace file path matching query: {hit.RelativePath}"
            });

            context.Items.Add(new ContextItem
            {
                Id = itemId,
                Kind = "coding-workspace-file",
                Text = $"[Workspace file: {hit.RelativePath}] Path matches query terms; inspect with fs.read_file before editing.",
                Relevance = hit.Score,
                Confidence = 0.85,
                ObservedAt = lastWriteUtc,
                SourceIds = [sourceId],
                Tags = [ContextPackTrimmer.GroupTagPrefix + "file:" + hit.RelativePath, "lane:workspace-files"]
            });
            if (++admitted == 8) break;
        }
    }

    private sealed class WorkspaceDirectoryCache
    {
        private const int MaxEntries = 20_000;
        private static readonly TimeSpan StabilityWindow = TimeSpan.FromMilliseconds(250);

        private static readonly StringComparer PathComparer =
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;

        private readonly ConcurrentDictionary<string, Entry> _entries = new(PathComparer);
        private int _approximateCount;
        private int _evicting;

        internal sealed class Entry(
            DateTime lastWriteUtc,
            bool isStable,
            string[] nonMdFileNames,
            string[] subdirNames,
            long accessedTicks)
        {
            public DateTime LastWriteUtc { get; } = lastWriteUtc;
            public bool IsStable { get; } = isStable;
            public string[] NonMdFileNames { get; } = nonMdFileNames;
            public string[] SubdirNames { get; } = subdirNames;
            private long _lastAccessedTicks = accessedTicks;

            public long LastAccessedTicks => Volatile.Read(ref _lastAccessedTicks);
            public void Touch(long nowTicks) => Volatile.Write(ref _lastAccessedTicks, nowTicks);
        }

        public Entry? GetOrRefresh(string dir, HashSet<string> ignoredDirectories, bool checkReparsePoint)
        {
            DateTime dirMtime;
            try
            {
                var dirInfo = new DirectoryInfo(dir);
                if (!dirInfo.Exists || (checkReparsePoint && (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0))
                {
                    RemoveKey(dir);
                    return null;
                }
                dirMtime = dirInfo.LastWriteTimeUtc;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RemoveKey(dir);
                return null;
            }

            var nowUtc = DateTime.UtcNow;
            if (_entries.TryGetValue(dir, out var cached)
                && cached.LastWriteUtc == dirMtime
                && cached.IsStable)
            {
                cached.Touch(nowUtc.Ticks);
                return cached;
            }

            var nonMdFiles = new List<string>();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    if (file.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) continue;
                    var name = Path.GetFileName(file);
                    if (!string.IsNullOrEmpty(name))
                        nonMdFiles.Add(name);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RemoveKey(dir);
                return null;
            }

            var subdirs = new List<string>();
            var subdirsEnumerated = true;
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (string.IsNullOrEmpty(name) || ignoredDirectories.Contains(name) || name[0] == '.')
                        continue;
                    try
                    {
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }
                    subdirs.Add(name);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                subdirsEnumerated = false;
            }

            nonMdFiles.Sort(StringComparer.Ordinal);
            subdirs.Sort(StringComparer.Ordinal);

            // Mark stable only once the directory mtime is safely older than coarse OS timer ticks
            // and both files and subdirectories were enumerated without error.
            var isStable = subdirsEnumerated && (nowUtc - dirMtime) >= StabilityWindow;
            var fresh = new Entry(
                dirMtime,
                isStable,
                nonMdFiles.Count == 0 ? [] : nonMdFiles.ToArray(),
                subdirs.Count == 0 ? [] : subdirs.ToArray(),
                nowUtc.Ticks);

            if (!subdirsEnumerated)
            {
                RemoveKey(dir);
                return fresh;
            }

            if (cached is not null && cached.SubdirNames.Length > 0)
            {
                var currentSet = subdirs.Count == 0
                    ? null
                    : new HashSet<string>(subdirs, PathComparer);
                foreach (var oldSub in cached.SubdirNames)
                {
                    if (currentSet is null || !currentSet.Contains(oldSub))
                        RemoveKey(Path.Combine(dir, oldSub));
                }
            }

            if (_entries.TryAdd(dir, fresh))
            {
                if (Interlocked.Increment(ref _approximateCount) > MaxEntries)
                    TrimOldest();
            }
            else
            {
                _entries[dir] = fresh;
            }

            return fresh;
        }

        public void EvictParentOf(string filePath)
        {
            var parent = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(parent))
                RemoveKey(parent);
        }

        public void Clear()
        {
            _entries.Clear();
            Volatile.Write(ref _approximateCount, 0);
        }

        private void RemoveKey(string key)
        {
            if (_entries.TryRemove(key, out _))
                Interlocked.Decrement(ref _approximateCount);
        }

        private void TrimOldest()
        {
            if (Interlocked.CompareExchange(ref _evicting, 1, 0) != 0)
                return;
            try
            {
                var count = _entries.Count;
                Volatile.Write(ref _approximateCount, count);
                var excess = count - (MaxEntries * 3 / 4);
                if (excess <= 0) return;

                foreach (var kv in _entries
                             .OrderBy(static pair => pair.Value.LastAccessedTicks)
                             .Take(excess))
                {
                    if (_entries.TryRemove(kv))
                        Interlocked.Decrement(ref _approximateCount);
                }
            }
            finally
            {
                Volatile.Write(ref _evicting, 0);
            }
        }
    }
}

/// <summary>Reports live workspace freshness for coverage and gap accounting.</summary>
public sealed class CodingContextFreshnessProvider(string workspaceRoot) : IContextCollectionFreshnessProvider
{
    public Task<ContextCollectionFreshnessReport> GetFreshnessAsync(
        ContextPackRequest request,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        var exists = !string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot);
        var collections = new[]
        {
            new ContextCollectionFreshness
            {
                AccountId = exists ? CodingWorkspaceScopeId.ForWorkspace(workspaceRoot) : Guid.Empty,
                LastSyncAt = exists ? now : null,
                Status = exists ? "fresh" : "unavailable"
            }
        };
        return Task.FromResult(new ContextCollectionFreshnessReport(collections));
    }
}

/// <summary>
/// Revalidates file-backed <see cref="ContextSource"/> entries (<c>markdown</c>, <c>skill</c>,
/// <c>workspace-file</c>) against live disk existence and SHA-256 <see cref="ContextSource.SourceVersion"/>
/// so deleted or mid-flight-modified files are never returned as stale evidence.
/// </summary>
public sealed class CodingContextSourceRevalidationService(
    long maxFileBytes,
    CodingMarkdownCache? markdownCache = null,
    CodingSymbolGraphCache? symbolGraphCache = null) : IContextSourceRevalidationService
{
    public Task<ContextPack> RevalidateAsync(ContextPack pack, CancellationToken ct = default)
    {
        if (pack.Items.Count == 0 && pack.Sources.Count == 0)
            return Task.FromResult(pack with { Coverage = pack.Coverage with { SourceValidation = "validated" } });

        var invalidSourceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in pack.Sources)
        {
            ct.ThrowIfCancellationRequested();
            if (source.Kind is not ("markdown" or "skill" or "workspace-file" or "code-symbol"))
                continue;

            if (string.IsNullOrWhiteSpace(source.Uri))
            {
                invalidSourceIds.Add(source.Id);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(source.SourceVersion))
            {
                var liveSha = CodingMarkdownCache.TryComputeLiveSha256(source.Uri, maxFileBytes);
                if (!string.Equals(liveSha, source.SourceVersion, StringComparison.OrdinalIgnoreCase))
                {
                    invalidSourceIds.Add(source.Id);
                    markdownCache?.Invalidate(source.Uri, source.SourceVersion);
                    symbolGraphCache?.Invalidate(source.Uri, source.SourceVersion);
                }
            }
            else if (!IsValidLiveFile(source.Uri))
            {
                invalidSourceIds.Add(source.Id);
                if (source.Kind == "workspace-file")
                    CodingWorkspaceFilesContextLane.EvictParentDirectory(source.Uri);
            }
        }

        if (invalidSourceIds.Count == 0)
            return Task.FromResult(pack with { Coverage = pack.Coverage with { SourceValidation = "validated" } });

        var keptItems = pack.Items
            .Where(item => item.SourceIds.Count > 0 && item.SourceIds.All(id => !invalidSourceIds.Contains(id)))
            .ToArray();
        var usedIds = keptItems.SelectMany(static i => i.SourceIds).ToHashSet(StringComparer.Ordinal);
        var keptSources = pack.Sources.Where(s => usedIds.Contains(s.Id)).ToArray();

        return Task.FromResult(pack with
        {
            Items = keptItems,
            Sources = keptSources,
            EstimatedTokens = ContextPackTrimmer.EstimateTokens(keptItems.Sum(static i => i.Text.Length)),
            Coverage = pack.Coverage with
            {
                SourceValidation = "validated-pruned",
                Gaps = pack.Coverage.Gaps.Append("stale-source-pruned").Distinct(StringComparer.Ordinal).ToArray()
            }
        });
    }

    private static bool IsValidLiveFile(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath)) return false;
            return (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>
/// Deterministic structural, provenance, quoted-phrase, strict-anchor, and corpus-IDF auditor
/// tailored for coding context packs. Pairs with <see cref="DeterministicContextPackRepairService"/>
/// to remove off-topic noise cleanly while keeping structural/provenance Critical defects fail-closed
/// and avoiding email/billing-specific false positives.
/// </summary>
public sealed class CodingContextPackAuditor : IContextPackAuditService
{
    public ContextPackAuditResult Audit(ContextPackRequest request, ContextPack pack)
        => Audit(request, pack, termFrequencies: null);

    public ContextPackAuditResult Audit(
        ContextPackRequest request,
        ContextPack pack,
        ContextTermFrequencies? termFrequencies)
    {
        var issues = new List<ContextPackAuditIssue>();
        var sourceById = new Dictionary<string, ContextSource>(StringComparer.OrdinalIgnoreCase);

        foreach (var source in pack.Sources)
        {
            if (string.IsNullOrWhiteSpace(source.Id))
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "source-missing-id",
                    Severity = ContextPackAuditSeverity.Critical,
                    Message = "A coding context source has no id."
                });
                continue;
            }
            if (!sourceById.TryAdd(source.Id, source))
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "duplicate-source-id",
                    Severity = ContextPackAuditSeverity.Critical,
                    Message = "The coding context pack contains duplicate source ids.",
                    SourceId = source.Id
                });
            }
        }

        var itemIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referencedSourceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in pack.Items)
        {
            if (string.IsNullOrWhiteSpace(item.Id))
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "item-missing-id",
                    Severity = ContextPackAuditSeverity.Critical,
                    Message = "A coding context item has no id."
                });
                continue;
            }
            if (!itemIds.Add(item.Id))
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "duplicate-item-id",
                    Severity = ContextPackAuditSeverity.Critical,
                    Message = "The coding context pack contains duplicate item ids.",
                    ItemId = item.Id
                });
            }

            var validSourceIds = item.SourceIds.Where(static id => !string.IsNullOrWhiteSpace(id)).ToArray();
            if (validSourceIds.Length == 0)
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "item-without-source",
                    Severity = ContextPackAuditSeverity.Critical,
                    Message = "A coding context item has no source provenance.",
                    ItemId = item.Id,
                    SuggestedAction = "remove-item"
                });
                continue;
            }

            if (item.SourceIds.Any(static id => string.IsNullOrWhiteSpace(id)))
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "invalid-item-source",
                    Severity = ContextPackAuditSeverity.Critical,
                    Message = "A coding context item contains an empty source reference.",
                    ItemId = item.Id
                });
            }

            foreach (var dupSource in validSourceIds
                         .GroupBy(static id => id, StringComparer.OrdinalIgnoreCase)
                         .Where(static g => g.Count() > 1))
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "duplicate-item-source",
                    Severity = ContextPackAuditSeverity.Critical,
                    Message = "A coding context item references the same source more than once.",
                    ItemId = item.Id,
                    SourceId = dupSource.Key
                });
            }

            foreach (var sourceId in validSourceIds)
            {
                referencedSourceIds.Add(sourceId);
                if (!sourceById.ContainsKey(sourceId))
                {
                    issues.Add(new ContextPackAuditIssue
                    {
                        Code = "missing-source",
                        Severity = ContextPackAuditSeverity.Critical,
                        Message = "A coding context item references a missing source.",
                        ItemId = item.Id,
                        SourceId = sourceId
                    });
                }
            }
        }

        if (pack.Items.Count == 0 && pack.Sources.Count > 0)
        {
            issues.Add(new ContextPackAuditIssue
            {
                Code = "orphan-sources-without-items",
                Severity = ContextPackAuditSeverity.Critical,
                Message = "The coding context pack has unreferenced source metadata without any items."
            });
        }

        foreach (var source in pack.Sources)
        {
            if (!string.IsNullOrWhiteSpace(source.Id) && !referencedSourceIds.Contains(source.Id))
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "unused-source",
                    Severity = ContextPackAuditSeverity.Info,
                    Message = "A coding context source is not referenced by any item.",
                    SourceId = source.Id
                });
            }
        }

        var cleanQuery = ContextQueryAnalyzer.StripSyntheticAnnotations(request.Query);
        var anchors = ContextQueryAnalyzer.ExtractStrictAnchors(cleanQuery);
        var groundingTerms = ContextQueryAnalyzer.BuildQueryGroundingTerms(cleanQuery);
        var codingTokens = CodingMarkdownCache.Tokenize(cleanQuery)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (pack.Items.Count > 0)
        {
            AuditCodingGrounding(
                anchors,
                groundingTerms,
                codingTokens,
                termFrequencies,
                sourceById,
                pack,
                issues);

            if (request.Policy.MaxTokens > 0
                && pack.EstimatedTokens >= request.Policy.MaxTokens * 0.95
                && issues.Any(static i => i.Severity >= ContextPackAuditSeverity.Warning))
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "budget-saturated-with-issues",
                    Severity = ContextPackAuditSeverity.Warning,
                    Message = "The coding context pack is near its token budget while audit issues are present."
                });
            }
        }

        var score = ComputeScore(issues);
        var hasCritical = issues.Any(static i => i.Severity == ContextPackAuditSeverity.Critical);
        var passed = score >= 0.82 && !hasCritical;
        var shouldAttemptRepair = pack.Items.Count > 0
            && (issues.Any(static i => i.SuggestedAction is "remove-item" or "demote-item")
                || issues.Any(static i => i.Severity >= ContextPackAuditSeverity.Major)
                || score < 0.74);

        return new ContextPackAuditResult
        {
            Score = Math.Round(score, 3),
            Passed = passed,
            ShouldAttemptRepair = shouldAttemptRepair,
            Issues = issues,
            Signals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["itemCount"] = pack.Items.Count.ToString(),
                ["sourceCount"] = pack.Sources.Count.ToString(),
                ["corpusIdf"] = (termFrequencies?.HasCorpus == true).ToString()
            }
        };
    }

    private static void AuditCodingGrounding(
        ContextQueryAnchors anchors,
        IReadOnlySet<string> groundingTerms,
        IReadOnlySet<string> codingTokens,
        ContextTermFrequencies? termFrequencies,
        IReadOnlyDictionary<string, ContextSource> sourceById,
        ContextPack pack,
        List<ContextPackAuditIssue> issues)
    {
        var flaggedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var itemTexts = new string[pack.Items.Count];
        for (var i = 0; i < pack.Items.Count; i++)
            itemTexts[i] = BuildItemAndSourceText(pack.Items[i], sourceById);

        void FlagOffTopic(ContextItem item, ContextPackAuditSeverity severity, string message)
        {
            if (string.IsNullOrWhiteSpace(item.Id) || !flaggedIds.Add(item.Id)) return;
            issues.Add(new ContextPackAuditIssue
            {
                Code = "off-topic-coding-evidence",
                Severity = severity,
                Message = message,
                ItemId = item.Id,
                SuggestedAction = "remove-item"
            });
        }

        // 1. Strict quoted-phrase grounding.
        if (anchors.QuotedPhrases.Count > 0)
        {
            var matchedQuoted = 0;
            for (var i = 0; i < pack.Items.Count; i++)
            {
                if (ContextQueryAnalyzer.MatchesAnyQuotedPhrase(itemTexts[i], anchors.QuotedPhrases))
                    matchedQuoted++;
            }

            if (matchedQuoted == 0)
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "missing-quoted-anchor",
                    Severity = ContextPackAuditSeverity.Critical,
                    Message = "None of the retrieved coding items match the query's quoted phrase anchor."
                });
                foreach (var item in pack.Items)
                    FlagOffTopic(item, ContextPackAuditSeverity.Critical, "Item does not match the required quoted phrase anchor.");
                return;
            }

            if (anchors.HasQuotedOnlyAnchors)
            {
                for (var i = 0; i < pack.Items.Count; i++)
                {
                    if (!ContextQueryAnalyzer.MatchesAnyQuotedPhrase(itemTexts[i], anchors.QuotedPhrases))
                        FlagOffTopic(pack.Items[i], ContextPackAuditSeverity.Major, "Item does not match the query's quoted phrase anchor.");
                }
            }
        }
        // 2. Strict code-identifier / literal nonce / named-entity anchor grounding.
        else if (anchors.HasStrictNamedAnchors)
        {
            var matchedAnchor = 0;
            for (var i = 0; i < pack.Items.Count; i++)
            {
                if (ContextQueryAnalyzer.MatchesStrictAnchor(itemTexts[i], anchors)
                    || ContextQueryAnalyzer.MatchesAnyDistinctivePhrase(itemTexts[i], anchors.DistinctivePhrases))
                {
                    matchedAnchor++;
                }
            }

            if (matchedAnchor == 0)
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "ungrounded-query-anchor",
                    Severity = ContextPackAuditSeverity.Critical,
                    Message = "None of the retrieved coding items match the query's literal identifier or named anchor."
                });
                foreach (var item in pack.Items)
                    FlagOffTopic(item, ContextPackAuditSeverity.Critical, "Item does not ground any literal identifier or named anchor in the query.");
                return;
            }
        }

        // 3. Unanchored multi-term corpus-IDF grounding (blocks generic-word / general-knowledge leaks).
        //    Applies corpus IDF weighting once the workspace has enough sections (>= 5) for DF
        //    ratios to be meaningful, and scopes multi-term coverage to text-bearing items
        //    (markdown, skills, chats) so short path-only workspace-file hits are not penalized
        //    for omitting prose words from their filenames.
        var idfTerms = groundingTerms.Count > 0 ? groundingTerms : codingTokens;
        var textBearingItems = pack.Items
            .Select((item, index) => (Item: item, Index: index))
            .Where(static x => !x.Item.Kind.Equals("coding-workspace-file", StringComparison.OrdinalIgnoreCase)
                               && !x.Item.Kind.Equals("coding-symbol-graph", StringComparison.OrdinalIgnoreCase)
                               && !x.Item.Kind.Equals("coding-git-history", StringComparison.OrdinalIgnoreCase)
                               && !x.Item.Kind.Equals("coding-working-set", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (!anchors.HasStrictNamedAnchors && idfTerms.Count >= 3 && textBearingItems.Length > 0)
        {
            var hasMeaningfulCorpusIdf = termFrequencies is { HasCorpus: true, TotalDocuments: >= 5 };
            if (hasMeaningfulCorpusIdf)
            {
                var groundedCount = 0;
                foreach (var (item, index) in textBearingItems)
                {
                    var text = itemTexts[index];
                    var coverage = ContextQueryAnalyzer.ComputeIdfCoverage(text, idfTerms, termFrequencies);
                    var hasPhrase = ContextQueryAnalyzer.MatchesAnyDistinctivePhrase(text, anchors.DistinctivePhrases);
                    if (hasPhrase || coverage.CoverageRatio >= 0.45)
                    {
                        groundedCount++;
                    }
                    else
                    {
                        FlagOffTopic(item, ContextPackAuditSeverity.Major,
                            "Item matches only common workspace words and fails corpus-IDF grounding.");
                    }
                }

                if (groundedCount == 0 && textBearingItems.Length == pack.Items.Count)
                {
                    issues.Add(new ContextPackAuditIssue
                    {
                        Code = "low-query-grounding",
                        Severity = ContextPackAuditSeverity.Critical,
                        Message = "No coding context item achieves sufficient corpus-IDF grounding for the query."
                    });
                }
            }
            else if (idfTerms.Count >= 5)
            {
                var anyGrounded = false;
                foreach (var (_, index) in textBearingItems)
                {
                    var text = itemTexts[index];
                    if (ContextQueryAnalyzer.MatchesAnyDistinctivePhrase(text, anchors.DistinctivePhrases)
                        || ContextQueryAnalyzer.ComputeIdfCoverage(text, idfTerms, null).CoverageRatio >= 0.50)
                    {
                        anyGrounded = true;
                        break;
                    }
                }
                if (!anyGrounded)
                {
                    issues.Add(new ContextPackAuditIssue
                    {
                        Code = "low-query-grounding",
                        Severity = ContextPackAuditSeverity.Critical,
                        Message = "No coding context item matches a distinctive phrase or at least half of the query's content terms."
                    });
                    foreach (var (item, _) in textBearingItems)
                        FlagOffTopic(item, ContextPackAuditSeverity.Major, "Item has weak term grounding for the multi-term query.");
                }
            }
        }

        // 4. Per-item zero-overlap guard (across both grounding terms and coding identifier sub-tokens).
        if (codingTokens.Count == 0 && groundingTerms.Count == 0) return;

        var queryHasHistoryWord = codingTokens.Any(static t =>
            t.Equals("git", StringComparison.OrdinalIgnoreCase)
            || t.Equals("history", StringComparison.OrdinalIgnoreCase)
            || t.Equals("commit", StringComparison.OrdinalIgnoreCase)
            || t.Equals("commits", StringComparison.OrdinalIgnoreCase)
            || t.Equals("recent", StringComparison.OrdinalIgnoreCase)
            || t.Equals("recently", StringComparison.OrdinalIgnoreCase)
            || t.Equals("changed", StringComparison.OrdinalIgnoreCase)
            || t.Equals("changes", StringComparison.OrdinalIgnoreCase));

        var queryHasFollowUpWorkWord = codingTokens.Any(static t =>
            t.Equals("continue", StringComparison.OrdinalIgnoreCase)
            || t.Equals("remaining", StringComparison.OrdinalIgnoreCase)
            || t.Equals("failing", StringComparison.OrdinalIgnoreCase)
            || t.Equals("failure", StringComparison.OrdinalIgnoreCase)
            || t.Equals("error", StringComparison.OrdinalIgnoreCase)
            || t.Equals("errors", StringComparison.OrdinalIgnoreCase)
            || t.Equals("test", StringComparison.OrdinalIgnoreCase)
            || t.Equals("tests", StringComparison.OrdinalIgnoreCase)
            || t.Equals("build", StringComparison.OrdinalIgnoreCase)
            || t.Equals("fix", StringComparison.OrdinalIgnoreCase)
            || t.Equals("broken", StringComparison.OrdinalIgnoreCase)
            || t.Equals("verify", StringComparison.OrdinalIgnoreCase)
            || t.Equals("earlier", StringComparison.OrdinalIgnoreCase)
            || t.Equals("previous", StringComparison.OrdinalIgnoreCase));

        for (var i = 0; i < pack.Items.Count; i++)
        {
            var item = pack.Items[i];
            if (flaggedIds.Contains(item.Id)) continue;

            var text = itemTexts[i];
            var hasCodingOverlap = codingTokens.Any(term => ContextQueryAnalyzer.SpecificTermMatches(text, term));
            var hasGroundingOverlap = !hasCodingOverlap && groundingTerms.Any(term => ContextQueryAnalyzer.SpecificTermMatches(text, term));
            var isMatchedHistorySummary = queryHasHistoryWord
                && item.Kind.Equals("coding-git-history", StringComparison.OrdinalIgnoreCase)
                && item.Text.StartsWith("[Git history: recent commits", StringComparison.Ordinal);
            var isMatchedWorkingSet = item.Kind.Equals("coding-working-set", StringComparison.OrdinalIgnoreCase)
                && queryHasFollowUpWorkWord;
            if (!hasCodingOverlap && !hasGroundingOverlap && !isMatchedHistorySummary && !isMatchedWorkingSet)
            {
                FlagOffTopic(item, ContextPackAuditSeverity.Major, "Coding context item has zero lexical overlap with the query.");
            }
        }
    }

    private static string BuildItemAndSourceText(ContextItem item, IReadOnlyDictionary<string, ContextSource> sourceById)
    {
        if (item.SourceIds.Count == 0) return item.Text;
        var extra = string.Join(
            " ",
            item.SourceIds
                .Select(id => sourceById.TryGetValue(id, out var src) ? $"{src.Title} {src.Excerpt}" : string.Empty)
                .Where(static s => !string.IsNullOrWhiteSpace(s)));
        return string.IsNullOrWhiteSpace(extra) ? item.Text : $"{item.Text} {extra}";
    }

    private static double ComputeScore(IEnumerable<ContextPackAuditIssue> issues)
    {
        var score = 1.0;
        foreach (var issue in issues)
        {
            score -= issue.Severity switch
            {
                ContextPackAuditSeverity.Critical => 0.38,
                ContextPackAuditSeverity.Major => 0.20,
                ContextPackAuditSeverity.Warning => 0.075,
                _ => 0.015
            };
        }
        return Math.Clamp(score, 0.0, 1.0);
    }
}

/// <summary>
/// Zero-LLM deterministic repair service for coding context packs.
/// Delegates partial removals/demotions to <see cref="DeterministicContextPackRepairService"/>,
/// and only empties a 100% off-topic pack when every removal is purely a query-grounding defect
/// and zero structural or provenance Critical issues exist (preserving fail-closed certification).
/// </summary>
public sealed class CodingContextPackRepairService : IContextPackRepairService
{
    public static CodingContextPackRepairService Instance { get; } = new();

    private static readonly DeterministicContextPackRepairService Shared = new();

    public Task<ContextPack> RepairAsync(
        ContextPackRequest request,
        ContextPack pack,
        ContextPackAuditResult audit,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(audit);

        if (pack.Items.Count == 0 || audit.Issues.Count == 0)
            return Task.FromResult(pack);

        var removeIssues = audit.Issues
            .Where(static i => string.Equals(i.SuggestedAction, "remove-item", StringComparison.OrdinalIgnoreCase)
                               && !string.IsNullOrWhiteSpace(i.ItemId))
            .ToArray();
        var removeIds = removeIssues
            .Select(static i => i.ItemId!.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // When every item is flagged solely for query-grounding/off-topic defects and zero
        // structural/provenance Critical defects exist, cleanly empty the pack instead of
        // leaking off-topic evidence or triggering a false blocking failure.
        var removesAllItems = removeIds.Count > 0 && pack.Items.All(i => removeIds.Contains(i.Id));
        if (removesAllItems)
        {
            var hasStructuralOrProvenanceCritical = audit.Issues.Any(static i =>
                i.Severity == ContextPackAuditSeverity.Critical
                && !IsQueryGroundingIssueCode(i.Code));
            var allRemovalsAreQueryGroundingOnly = removeIssues.Length > 0
                && removeIssues.All(static i => IsQueryGroundingIssueCode(i.Code));

            if (!hasStructuralOrProvenanceCritical && allRemovalsAreQueryGroundingOnly)
            {
                return Task.FromResult(pack with
                {
                    Items = [],
                    Sources = [],
                    EstimatedTokens = 0
                });
            }
        }

        return Shared.RepairAsync(request, pack, audit, ct);
    }

    private static bool IsQueryGroundingIssueCode(string? code)
        => !string.IsNullOrWhiteSpace(code)
           && (code.StartsWith("off-topic-", StringComparison.OrdinalIgnoreCase)
               || code.Equals("missing-quoted-anchor", StringComparison.OrdinalIgnoreCase)
               || code.Equals("ungrounded-query-anchor", StringComparison.OrdinalIgnoreCase)
               || code.Equals("low-query-grounding", StringComparison.OrdinalIgnoreCase));
}
