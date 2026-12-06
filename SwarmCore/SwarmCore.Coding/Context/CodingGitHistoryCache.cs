using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Context;
using SwarmCore.Coding.Prompting;
using SwarmCore.Coding.Tools;
using SwarmCore.Knowledge;

namespace SwarmCore.Coding.Context;

/// <summary>One bounded commit record parsed from <c>git log</c>.</summary>
public sealed record GitHistoryCommit(
    string Hash,
    string ShortHash,
    DateTimeOffset AuthorDateUtc,
    string Subject,
    IReadOnlyList<string> Files);

/// <summary>One scored file that frequently changes alongside a target file.</summary>
public sealed record GitCoChangeNeighbor(
    string RelativePath,
    int SharedCommitCount,
    int TargetCommitCount,
    double Score);

/// <summary>Cached git commit history and file co-change graph for a workspace.</summary>
public sealed record CodingGitHistorySnapshot(
    string WorkspaceRoot,
    string HeadFingerprint,
    IReadOnlyList<GitHistoryCommit> Commits,
    IReadOnlyDictionary<string, IReadOnlyList<GitHistoryCommit>> CommitsByFile,
    IReadOnlyDictionary<string, IReadOnlyList<GitCoChangeNeighbor>> CoChangeByFile);

/// <summary>
/// Bounded, zero-LLM git history and file co-change cache keyed by repository HEAD, worktree
/// <c>commondir</c>, and ref state. Executes git exclusively through <see cref="GitProcess"/>
/// so untrusted repository config cannot execute hooks, fsmonitor, or diff/textconv drivers.
/// Gracefully returns an empty snapshot for non-git directories or when <c>git</c> fails without
/// caching transient errors, and filters out mega-commits so bulk formatting changes do not
/// pollute co-change edges.
/// </summary>
public sealed class CodingGitHistoryCache
{
    private const int MegaCommitFileThreshold = 20;
    private const int MaxCachedWorkspaces = 32;
    private const string CommitDelimiter = "===SWARMCORE_GIT_COMMIT===";

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private sealed record CachedEntry(CodingGitHistorySnapshot Snapshot, long LastAccessedTicks);

    private readonly ConcurrentDictionary<string, CachedEntry> _snapshots = new(PathComparer);

    public async Task<CodingGitHistorySnapshot> GetSnapshotAsync(
        string workspaceRoot,
        int maxCommits,
        int timeoutMs,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return EmptySnapshot(workspaceRoot ?? string.Empty);

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var gitDir = TryFindGitDirectory(root);
        if (gitDir is null)
            return EmptySnapshot(root);

        var boundedCommits = Math.Clamp(maxCommits, 5, 250);
        var fingerprint = ComputeHeadFingerprint(gitDir, boundedCommits);
        if (_snapshots.TryGetValue(root, out var cached)
            && string.Equals(cached.Snapshot.HeadFingerprint, fingerprint, StringComparison.Ordinal))
        {
            _snapshots[root] = cached with { LastAccessedTicks = DateTime.UtcNow.Ticks };
            return cached.Snapshot;
        }

        var commits = await ReadRecentCommitsAsync(root, boundedCommits, timeoutMs, ct).ConfigureAwait(false);
        // Never cache transient git timeouts or startup failures under a valid HEAD fingerprint.
        if (commits is null)
            return EmptySnapshot(root);

        var built = BuildSnapshot(root, fingerprint, commits);
        _snapshots[root] = new CachedEntry(built, DateTime.UtcNow.Ticks);
        TrimWorkspacesIfNeeded();
        return built;
    }

    private void TrimWorkspacesIfNeeded()
    {
        if (_snapshots.Count <= MaxCachedWorkspaces) return;
        foreach (var kv in _snapshots
                     .OrderBy(static pair => pair.Value.LastAccessedTicks)
                     .Take(_snapshots.Count - (MaxCachedWorkspaces * 3 / 4)))
        {
            _snapshots.TryRemove(kv.Key, out _);
        }
    }

    private static string? TryFindGitDirectory(string startDir)
    {
        var current = startDir;
        for (var depth = 0; depth < 5 && !string.IsNullOrEmpty(current); depth++)
        {
            var dotGit = Path.Combine(current, ".git");
            if (Directory.Exists(dotGit))
                return dotGit;

            if (File.Exists(dotGit))
            {
                try
                {
                    var line = File.ReadLines(dotGit).FirstOrDefault()?.Trim();
                    if (!string.IsNullOrWhiteSpace(line)
                        && line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                    {
                        var relOrFull = line["gitdir:".Length..].Trim();
                        var resolved = Path.IsPathRooted(relOrFull)
                            ? relOrFull
                            : Path.GetFullPath(Path.Combine(current, relOrFull));
                        if (Directory.Exists(resolved))
                            return resolved;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                break;
            current = parent;
        }
        return null;
    }

    private static string ResolveCommonGitDirectory(string gitDir)
    {
        try
        {
            var commonDirFile = Path.Combine(gitDir, "commondir");
            if (!File.Exists(commonDirFile)) return gitDir;
            var raw = File.ReadAllText(commonDirFile).Trim();
            if (string.IsNullOrWhiteSpace(raw)) return gitDir;
            var resolved = Path.IsPathRooted(raw)
                ? raw
                : Path.GetFullPath(Path.Combine(gitDir, raw));
            return Directory.Exists(resolved) ? resolved : gitDir;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return gitDir;
        }
    }

    internal static string ComputeHeadFingerprint(string gitDir, int maxCommits)
    {
        var sb = new StringBuilder(220);
        sb.Append(maxCommits).Append('|');
        try
        {
            var commonDir = ResolveCommonGitDirectory(gitDir);
            var headPath = Path.Combine(gitDir, "HEAD");
            if (File.Exists(headPath))
            {
                var headText = File.ReadAllText(headPath).Trim();
                sb.Append(headText).Append('|');
                if (headText.StartsWith("ref:", StringComparison.OrdinalIgnoreCase))
                {
                    var refRel = headText["ref:".Length..].Trim().Replace('/', Path.DirectorySeparatorChar);
                    var refInGitDir = Path.Combine(gitDir, refRel);
                    var refInCommon = Path.Combine(commonDir, refRel);
                    var refFile = File.Exists(refInGitDir) ? refInGitDir : File.Exists(refInCommon) ? refInCommon : null;
                    if (refFile is not null)
                    {
                        sb.Append(File.ReadAllText(refFile).Trim()).Append('|');
                        sb.Append(File.GetLastWriteTimeUtc(refFile).Ticks).Append('|');
                    }
                }
                sb.Append(File.GetLastWriteTimeUtc(headPath).Ticks).Append('|');
            }
            var packedRefs = Path.Combine(commonDir, "packed-refs");
            if (File.Exists(packedRefs))
            {
                var info = new FileInfo(packedRefs);
                sb.Append(info.Length).Append(':').Append(info.LastWriteTimeUtc.Ticks).Append('|');
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            sb.Append(DateTime.UtcNow.Ticks);
        }
        return sb.ToString();
    }

    private static async Task<IReadOnlyList<GitHistoryCommit>?> ReadRecentCommitsAsync(
        string workspaceRoot,
        int maxCommits,
        int timeoutMs,
        CancellationToken ct)
    {
        var boundedTimeout = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 300, 2_500));
        string[] args =
        [
            "-c", "core.quotePath=false",
            "log",
            "-n", maxCommits.ToString(CultureInfo.InvariantCulture),
            "--no-merges",
            "--date=iso-strict",
            "--name-only",
            "--relative",
            $"--format={CommitDelimiter}%n%H%n%h%n%aI%n%s"
        ];

        try
        {
            var (exitCode, stdout, stderr) = await GitProcess.RunAsync(workspaceRoot, args, boundedTimeout, ct)
                .ConfigureAwait(false);
            if (exitCode == 0)
                return string.IsNullOrWhiteSpace(stdout) ? [] : ParseGitLogOutput(stdout);

            // An initialized repo with zero commits exits 128 with "does not have any commits yet";
            // treat that as a valid empty history rather than a transient error.
            if (exitCode == 128 && stderr.Contains("does not have any commits yet", StringComparison.OrdinalIgnoreCase))
                return [];

            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static IReadOnlyList<GitHistoryCommit> ParseGitLogOutput(string stdout)
    {
        var commits = new List<GitHistoryCommit>();
        var blocks = stdout.Split(CommitDelimiter, StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawBlock in blocks)
        {
            var lines = rawBlock.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
                .Split('\n')
                .Select(static l => l.Trim())
                .ToArray();

            var start = 0;
            while (start < lines.Length && lines[start].Length == 0) start++;
            if (start + 3 >= lines.Length) continue;

            var hash = lines[start];
            var shortHash = lines[start + 1];
            var dateRaw = lines[start + 2];
            var subject = lines[start + 3];
            if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(subject)) continue;

            var authored = DateTimeOffset.TryParse(dateRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed.ToUniversalTime()
                : DateTimeOffset.UtcNow;

            var files = new List<string>();
            var seenFiles = new HashSet<string>(PathComparer);
            for (var i = start + 4; i < lines.Length; i++)
            {
                var rel = lines[i].Replace('\\', '/').TrimStart('/');
                if (rel.Length == 0 || rel.Contains("..", StringComparison.Ordinal)) continue;
                if (seenFiles.Add(rel))
                    files.Add(rel);
            }

            commits.Add(new GitHistoryCommit(hash, shortHash, authored, subject, files));
        }
        return commits;
    }

    internal static CodingGitHistorySnapshot BuildSnapshot(
        string workspaceRoot,
        string headFingerprint,
        IReadOnlyList<GitHistoryCommit> commits)
    {
        var commitsByFileBuilder = new Dictionary<string, List<GitHistoryCommit>>(PathComparer);
        var nonMegaCountByFile = new Dictionary<string, int>(PathComparer);
        var pairCounts = new Dictionary<string, Dictionary<string, int>>(PathComparer);

        foreach (var commit in commits)
        {
            var isMega = commit.Files.Count > MegaCommitFileThreshold;
            foreach (var file in commit.Files)
            {
                if (!commitsByFileBuilder.TryGetValue(file, out var list))
                {
                    list = [];
                    commitsByFileBuilder[file] = list;
                }
                if (list.Count < 10) list.Add(commit);

                if (!isMega)
                    nonMegaCountByFile[file] = nonMegaCountByFile.GetValueOrDefault(file) + 1;
            }

            if (commits.Count < 2 || isMega || commit.Files.Count < 2)
                continue;

            for (var i = 0; i < commit.Files.Count; i++)
            {
                var a = commit.Files[i];
                if (!pairCounts.TryGetValue(a, out var neighborsA))
                {
                    neighborsA = new Dictionary<string, int>(PathComparer);
                    pairCounts[a] = neighborsA;
                }

                for (var j = 0; j < commit.Files.Count; j++)
                {
                    if (i == j) continue;
                    var b = commit.Files[j];
                    neighborsA[b] = neighborsA.GetValueOrDefault(b) + 1;
                }
            }
        }

        var minSharedCount = commits.Count > 10 ? 2 : 1;
        var coChangeByFile = new Dictionary<string, IReadOnlyList<GitCoChangeNeighbor>>(pairCounts.Count, PathComparer);

        foreach (var (file, neighbors) in pairCounts)
        {
            var targetCount = Math.Max(1, nonMegaCountByFile.GetValueOrDefault(file));
            var scored = new List<GitCoChangeNeighbor>();

            foreach (var (neighbor, sharedCount) in neighbors)
            {
                if (sharedCount < minSharedCount) continue;
                var neighborCount = Math.Max(1, nonMegaCountByFile.GetValueOrDefault(neighbor));
                var ratio = Math.Clamp((double)sharedCount / targetCount, 0.0, 1.0);
                var directEvidence = Math.Clamp(0.45 + (0.28 * ratio) + (0.07 * Math.Min(sharedCount, 4)), 0.45, 0.95);

                var pathScore = KnowledgePathScoring.ScoreHop(
                    new KnowledgePathHopEvidence(KnowledgeRelationType.Other, "co-changed-with", MentionCount: sharedCount, Strength: directEvidence, HasSourceEvidence: true))
                    * KnowledgePathScoring.TransitPenalty(Math.Max(1, neighborCount / 2));
                scored.Add(new GitCoChangeNeighbor(neighbor, sharedCount, targetCount, pathScore));
            }

            if (scored.Count > 0)
            {
                coChangeByFile[file] = scored
                    .OrderByDescending(static n => n.SharedCommitCount)
                    .ThenByDescending(static n => n.Score)
                    .ThenBy(static n => n.RelativePath, StringComparer.OrdinalIgnoreCase)
                    .Take(6)
                    .ToArray();
            }
        }

        var commitsByFile = commitsByFileBuilder.ToDictionary(
            static kv => kv.Key,
            static kv => (IReadOnlyList<GitHistoryCommit>)kv.Value,
            PathComparer);

        return new CodingGitHistorySnapshot(workspaceRoot, headFingerprint, commits, commitsByFile, coChangeByFile);
    }

    private static CodingGitHistorySnapshot EmptySnapshot(string workspaceRoot) => new(
        workspaceRoot,
        string.Empty,
        [],
        new Dictionary<string, IReadOnlyList<GitHistoryCommit>>(PathComparer),
        new Dictionary<string, IReadOnlyList<GitCoChangeNeighbor>>(PathComparer));
}

/// <summary>
/// Phase 1 zero-LLM retrieval lane over <see cref="CodingGitHistoryCache"/>.
/// Surfaces recent commits and 1-hop co-change companions for files/symbols named in the query
/// or when the user asks about recent changes, regressions, or coupled files, while emitting
/// zero noise on non-git folders or shallow single-commit fixtures.
/// </summary>
public sealed class CodingGitHistoryContextLane(
    string workspaceRoot,
    CodingGitHistoryCache cache,
    CodingContextEngineOptions options,
    Func<string, bool>? isExcluded = null) : IContextRetrievalLane
{
    private static readonly Regex HistoryIntentPattern = new(
        @"\b(?:recent|recently|history|git\s+log|commit|commits|changed|change|changes|modified|touched|regression|introduced|broke|broken|why\s+was|what\s+changed|co-?change|coupled|change\s+together|also\s+update|what\s+else\s+(?:needs|should|changes))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ExplicitFilePathPattern = new(
        @"(?:^|[\s(\[""'`])(?<path>[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)+\.[A-Za-z0-9]{1,8})\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex FileNamePattern = new(
        @"\b(?<name>[A-Za-z0-9_-]{3,64}\.[A-Za-z0-9]{1,8})\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public string Name => CodingContextLaneNames.GitHistory;
    public int Phase => 1;
    public int Order => 6;

    public async Task CollectAsync(ContextLaneExecutionContext context, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return;

        var cleanQuery = ContextQueryAnalyzer.StripSyntheticAnnotations(context.Request.Query);
        var anchors = ContextQueryAnalyzer.ExtractStrictAnchors(cleanQuery);
        var hasHistoryIntent = HistoryIntentPattern.IsMatch(cleanQuery);

        var explicitPaths = ExplicitFilePathPattern.Matches(cleanQuery)
            .Select(static m => m.Groups["path"].Value.Replace('\\', '/').TrimStart('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var explicitFileNames = FileNamePattern.Matches(cleanQuery)
            .Select(static m => m.Groups["name"].Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var codeAnchors = anchors.CodeIdentifiers
            .Concat(CodingMarkdownCache.Tokenize(cleanQuery).Where(CodingSymbolGraphCache.IsDistinctiveSymbolToken))
            .Where(static t => !t.Contains('/') && !t.Contains('\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (!hasHistoryIntent && explicitPaths.Length == 0 && explicitFileNames.Length == 0 && codeAnchors.Length == 0)
            return;

        var snapshot = await cache.GetSnapshotAsync(
            workspaceRoot,
            options.MaxGitCommits,
            Math.Min(options.LaneTimeoutMs / 2, 1_800),
            ct).ConfigureAwait(false);
        if (snapshot.Commits.Count == 0)
            return;

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var workspaceId = CodingWorkspaceScopeId.ForWorkspace(workspaceRoot);
        var admitted = 0;

        // 1. File-anchored git history & co-change companions.
        var matchedFiles = FindMatchedFiles(snapshot, explicitPaths, explicitFileNames, codeAnchors);
        foreach (var (relPath, matchScore) in matchedFiles.Take(4))
        {
            ct.ThrowIfCancellationRequested();
            if (isExcluded?.Invoke(relPath) == true) continue;
            if (!await PromptEvidence.MayNameAsync(root, relPath, ct).ConfigureAwait(false)) continue;

            snapshot.CommitsByFile.TryGetValue(relPath, out var fileCommits);
            snapshot.CoChangeByFile.TryGetValue(relPath, out var coChanges);
            fileCommits ??= [];
            coChanges ??= [];

            if (!hasHistoryIntent)
            {
                if (snapshot.Commits.Count < 3) continue;
                var hasStrongCoChange = coChanges.Any(static c => c.SharedCommitCount >= 2);
                var hasMultipleRecentTouches = fileCommits.Count >= 2;
                if (!hasStrongCoChange && !hasMultipleRecentTouches) continue;
            }

            var safeCommits = fileCommits
                .Where(static c => !PromptEvidence.ContainsCredential(c.Subject))
                .Take(4)
                .ToArray();
            var safeNeighbors = new List<GitCoChangeNeighbor>(4);
            foreach (var neighbor in coChanges)
            {
                if (isExcluded?.Invoke(neighbor.RelativePath) == true) continue;
                if (!await PromptEvidence.MayNameAsync(root, neighbor.RelativePath, ct).ConfigureAwait(false)) continue;
                safeNeighbors.Add(neighbor);
                if (safeNeighbors.Count == 4) break;
            }

            if (safeCommits.Length == 0 && safeNeighbors.Count == 0) continue;

            var sb = new StringBuilder(384);
            sb.Append("[Git history & co-change: ").Append(relPath).Append(']');
            if (safeNeighbors.Count > 0)
            {
                sb.Append("\nFrequently changes with: ")
                  .Append(string.Join(", ", safeNeighbors.Select(static n => $"{n.RelativePath} ({n.SharedCommitCount}x)")));
            }
            if (safeCommits.Length > 0)
            {
                sb.Append("\nRecent commits:");
                foreach (var c in safeCommits)
                    sb.Append($"\n- {c.ShortHash} ({c.AuthorDateUtc:yyyy-MM-dd}): {Clip(c.Subject, 140)}");
            }

            var text = sb.ToString();
            if (PromptEvidence.ContainsCredential(text)) continue;
            if (anchors.HasQuotedOnlyAnchors && !ContextQueryAnalyzer.MatchesAnyQuotedPhrase(text, anchors.QuotedPhrases))
                continue;

            var latestDate = safeCommits.Length > 0 ? safeCommits[0].AuthorDateUtc : snapshot.Commits[0].AuthorDateUtc;
            var itemId = $"git-file:{relPath}";
            var sourceId = $"git-file-src:{relPath}";

            context.Sources.Add(new ContextSource
            {
                Id = sourceId,
                Kind = "git-history",
                Title = $"Git history for {relPath}",
                AccountId = workspaceId,
                RecordId = relPath,
                Uri = Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar)),
                ObservedAt = latestDate,
                Excerpt = safeCommits.Length > 0
                    ? $"{safeCommits[0].ShortHash}: {Clip(safeCommits[0].Subject, 180)}"
                    : $"Co-change companions for {relPath}"
            });

            var relevance = hasHistoryIntent
                ? Math.Clamp(matchScore + 0.08, 0.55, 0.94)
                : Math.Clamp(matchScore - 0.06, 0.45, 0.84);

            context.Items.Add(new ContextItem
            {
                Id = itemId,
                Kind = "coding-git-history",
                Text = text,
                Relevance = relevance,
                Confidence = 0.86,
                ObservedAt = latestDate,
                SourceIds = [sourceId],
                Tags =
                [
                    ContextPackTrimmer.GroupTagPrefix + "git:" + relPath,
                    ContextPackTrimmer.LaneTagPrefix + "git-history"
                ]
            });

            if (++admitted == 2) return;
        }

        // 2. Subject-matched commits when the query explicitly asks about recent history / changes.
        if (!hasHistoryIntent || admitted >= 2)
            return;

        var queryTerms = CodingMarkdownCache.Tokenize(cleanQuery)
            .Where(static t => t.Length >= 3 && !HistoryQueryStopWords.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var commitMatches = new List<(GitHistoryCommit Commit, IReadOnlyList<string> SafeFiles, double Score)>();
        foreach (var commit in snapshot.Commits)
        {
            ct.ThrowIfCancellationRequested();
            if (PromptEvidence.ContainsCredential(commit.Subject)) continue;
            if (anchors.HasQuotedOnlyAnchors && !ContextQueryAnalyzer.MatchesAnyQuotedPhrase(commit.Subject, anchors.QuotedPhrases))
                continue;

            // Filter excluded / sensitive files BEFORE matching terms against commit.Files.
            var safeFiles = new List<string>(4);
            var matched = 0;
            var exactAnchor = false;
            var subjectMatched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var term in queryTerms)
            {
                if (commit.Subject.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    subjectMatched.Add(term);
                    matched++;
                    if (CodingSymbolGraphCache.IsDistinctiveSymbolToken(term))
                        exactAnchor = true;
                }
            }

            foreach (var f in commit.Files)
            {
                if (isExcluded?.Invoke(f) == true) continue;
                if (!await PromptEvidence.MayNameAsync(root, f, ct).ConfigureAwait(false)) continue;
                if (safeFiles.Count < 4) safeFiles.Add(f);
                foreach (var term in queryTerms)
                {
                    if (subjectMatched.Contains(term)) continue;
                    if (f.Contains(term, StringComparison.OrdinalIgnoreCase))
                    {
                        subjectMatched.Add(term);
                        matched++;
                        if (CodingSymbolGraphCache.IsDistinctiveSymbolToken(term))
                            exactAnchor = true;
                    }
                }
            }

            if (matched == 0) continue;
            if (!exactAnchor && queryTerms.Length >= 3 && matched < 2) continue;

            var score = Math.Clamp(0.50 + (0.25 * matched / Math.Max(1, queryTerms.Length)) + (exactAnchor ? 0.14 : 0.0), 0.50, 0.90);
            commitMatches.Add((commit, safeFiles, score));
        }

        if (commitMatches.Count > 0)
        {
            var topCommits = commitMatches
                .OrderByDescending(static m => m.Score)
                .ThenByDescending(static m => m.Commit.AuthorDateUtc)
                .Take(4)
                .ToArray();

            var sb = new StringBuilder(384);
            sb.Append("[Git history: matching recent commits]");
            foreach (var (c, safeFiles, _) in topCommits)
            {
                sb.Append($"\n- {c.ShortHash} ({c.AuthorDateUtc:yyyy-MM-dd}): {Clip(c.Subject, 150)}");
                if (safeFiles.Count > 0)
                    sb.Append(" [files: ").Append(string.Join(", ", safeFiles)).Append(']');
            }

            var text = sb.ToString();
            if (!PromptEvidence.ContainsCredential(text))
            {
                var latest = topCommits[0].Commit;
                var sourceId = $"git-commits-src:{latest.ShortHash}";
                context.Sources.Add(new ContextSource
                {
                    Id = sourceId,
                    Kind = "git-history",
                    Title = $"Recent git commits matching query (latest {latest.ShortHash})",
                    AccountId = workspaceId,
                    RecordId = latest.ShortHash,
                    ObservedAt = latest.AuthorDateUtc,
                    Excerpt = $"{latest.ShortHash}: {Clip(latest.Subject, 180)}"
                });
                context.Items.Add(new ContextItem
                {
                    Id = $"git-commits:{latest.ShortHash}",
                    Kind = "coding-git-history",
                    Text = text,
                    Relevance = topCommits[0].Score,
                    Confidence = 0.84,
                    ObservedAt = latest.AuthorDateUtc,
                    SourceIds = [sourceId],
                    Tags =
                    [
                        ContextPackTrimmer.GroupTagPrefix + "git:commits",
                        ContextPackTrimmer.LaneTagPrefix + "git-history"
                    ]
                });
            }
        }
        else if (admitted == 0 && !anchors.HasStrictNamedAnchors && !anchors.HasQuotedOnlyAnchors && queryTerms.Length <= 2 && snapshot.Commits.Count >= 2)
        {
            var recent = snapshot.Commits
                .Where(static c => !PromptEvidence.ContainsCredential(c.Subject))
                .Take(5)
                .ToArray();
            if (recent.Length > 0)
            {
                var sb = new StringBuilder(384);
                sb.Append("[Git history: recent commits, changes, and regressions in repo]");
                foreach (var c in recent)
                    sb.Append($"\n- {c.ShortHash} ({c.AuthorDateUtc:yyyy-MM-dd}): {Clip(c.Subject, 140)}");

                var text = sb.ToString();
                var latest = recent[0];
                var sourceId = $"git-recent-src:{latest.ShortHash}";
                context.Sources.Add(new ContextSource
                {
                    Id = sourceId,
                    Kind = "git-history",
                    Title = $"Latest git commits ({latest.ShortHash})",
                    AccountId = workspaceId,
                    RecordId = latest.ShortHash,
                    ObservedAt = latest.AuthorDateUtc,
                    Excerpt = $"{latest.ShortHash}: {Clip(latest.Subject, 180)}"
                });
                context.Items.Add(new ContextItem
                {
                    Id = $"git-recent:{latest.ShortHash}",
                    Kind = "coding-git-history",
                    Text = text,
                    Relevance = 0.72,
                    Confidence = 0.82,
                    ObservedAt = latest.AuthorDateUtc,
                    SourceIds = [sourceId],
                    Tags =
                    [
                        ContextPackTrimmer.GroupTagPrefix + "git:recent",
                        ContextPackTrimmer.LaneTagPrefix + "git-history"
                    ]
                });
            }
        }
    }

    private static List<(string RelativePath, double Score)> FindMatchedFiles(
        CodingGitHistorySnapshot snapshot,
        string[] explicitPaths,
        string[] explicitFileNames,
        string[] codeAnchors)
    {
        var scored = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        void Record(string path, double score)
        {
            if (!scored.TryGetValue(path, out var existing) || score > existing)
                scored[path] = score;
        }

        foreach (var file in snapshot.CommitsByFile.Keys)
        {
            var fileName = Path.GetFileName(file);
            var stem = Path.GetFileNameWithoutExtension(file);

            if (explicitPaths.Any(p => string.Equals(p, file, StringComparison.OrdinalIgnoreCase)))
            {
                Record(file, 0.90);
                continue;
            }
            if (explicitFileNames.Any(n => string.Equals(n, fileName, StringComparison.OrdinalIgnoreCase)))
            {
                Record(file, 0.85);
                continue;
            }
            foreach (var anchor in codeAnchors)
            {
                if (string.Equals(stem, anchor, StringComparison.OrdinalIgnoreCase))
                {
                    Record(file, 0.82);
                    break;
                }
                if (anchor.Length >= 6 && stem.Contains(anchor, StringComparison.OrdinalIgnoreCase))
                {
                    Record(file, 0.72);
                }
            }
        }

        return scored
            .OrderByDescending(static kv => kv.Value)
            .ThenBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(static kv => (kv.Key, kv.Value))
            .ToList();
    }

    private static readonly HashSet<string> HistoryQueryStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "recent", "recently", "history", "git", "log", "commit", "commits", "changed", "change",
        "changes", "modified", "touched", "repo", "repository", "codebase", "project", "workspace",
        "latest", "last", "summary", "summarize", "explain", "together", "also", "update", "else"
    };

    private static string Clip(string text, int maxChars)
        => text.Length <= maxChars ? text : text[..maxChars].TrimEnd() + " ...";
}
