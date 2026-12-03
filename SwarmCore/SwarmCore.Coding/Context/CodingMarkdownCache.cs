using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Context;
using SwarmCore.Knowledge;

namespace SwarmCore.Coding.Context;

/// <summary>One heading-anchored section parsed from a markdown file on disk.</summary>
public sealed record MarkdownSectionEntry(
    string RelativePath,
    string FullPath,
    string Heading,
    int StartLine,
    int EndLine,
    string Content,
    string FileSha256,
    DateTimeOffset LastWriteUtc,
    IReadOnlyDictionary<string, int> TermFrequencies,
    IReadOnlySet<string> HeadingTerms);

/// <summary>Snapshot of one cached markdown file keyed by exact length + write timestamp.</summary>
public sealed record CachedMarkdownFile(
    string RelativePath,
    string FullPath,
    long Length,
    DateTime LastWriteUtcTicks,
    string Sha256,
    IReadOnlyList<MarkdownSectionEntry> Sections);

/// <summary>
/// Precomputed corpus-level snapshot of a workspace's live-refreshed markdown sections:
/// flattened sections, exact corpus document frequencies, and an inverted index for
/// O(matching sections) multi-query search and <see cref="ContextTermFrequencies"/> lookup.
/// </summary>
public sealed record CodingWorkspaceCorpusSnapshot(
    string WorkspaceRoot,
    IReadOnlyList<CachedMarkdownFile> Files,
    IReadOnlyList<MarkdownSectionEntry> AllSections,
    IReadOnlyDictionary<string, long> DocumentFrequencies,
    IReadOnlyDictionary<string, int[]> InvertedIndex,
    bool IsCompleteCorpus,
    string SnapshotFingerprint)
{
    public static CodingWorkspaceCorpusSnapshot Empty(string workspaceRoot) => new(
        workspaceRoot,
        [],
        [],
        new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase),
        IsCompleteCorpus: false,
        SnapshotFingerprint: string.Empty);

    public ContextTermFrequencies BuildTermFrequencies(IReadOnlyCollection<string> terms)
    {
        if (AllSections.Count == 0)
            return ContextTermFrequencies.Empty;

        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in terms)
        {
            var term = ContextQueryAnalyzer.NormalizeQuotedText(raw).Trim();
            if (term.Length == 0) continue;
            map[term] = DocumentFrequencies.TryGetValue(term, out var df) ? df : 0L;
        }
        return new ContextTermFrequencies(AllSections.Count, map, IsCompleteCorpus);
    }
}

/// <summary>Scored section hit returned by <see cref="CodingMarkdownCache.Search"/>.</summary>
public sealed record MarkdownSearchHit(
    MarkdownSectionEntry Section,
    double Score,
    int MatchedTerms,
    bool HeadingMatch,
    bool ExactPhraseMatch);

/// <summary>
/// Live-refreshing, symlink-safe markdown index for a coding workspace.
/// Re-checks file existence, byte length, and UTC write time on every query so edits,
/// additions, and deletions of <c>.md</c> files (including <c>MEMORY.md</c>, <c>memory/*.md</c>,
/// <c>docs/*.md</c>, and <c>SKILL.md</c>) take effect immediately without stale caches or OS watchers.
/// </summary>
public sealed class CodingMarkdownCache
{
    private const int MaxSectionChars = 1_100;
    private const int MaxDirectoryDepth = 8;

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".vscode", ".build", ".local", ".tmp", ".release", ".dotnet",
        "bin", "obj", "node_modules", "packages", "TestResults", "Agent Handoff",
        "artifacts", "logs", "dist", "out", ".claude", ".codex"
    };

    private static readonly Regex TokenPattern = new(
        @"[A-Za-z0-9_][A-Za-z0-9_.-]{1,63}",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "that", "this", "from", "into", "are", "was", "were",
        "how", "what", "when", "where", "why", "who", "does", "did", "not", "but", "use",
        "using", "about", "our", "its", "you", "your", "can", "could", "should", "would",
        "will", "have", "has", "had", "been", "being", "than", "then", "them", "they",
        "their", "there", "these", "those", "here", "also", "just", "only", "more", "some",
        "any", "all", "each", "other", "such", "very", "make", "need", "want", "please",
        "help", "show", "tell", "find", "check", "look", "file", "files", "code", "work",
        "we", "on", "in", "to", "of", "is", "it", "by", "at", "or", "an", "as", "be",
        "do", "if", "my", "no", "so", "up", "he", "me", "us", "am", "she", "him", "her",
        "his", "out", "off", "too", "yet", "now", "day", "today"
    };

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private readonly ConcurrentDictionary<string, CachedMarkdownFile> _files = new(PathComparer);
    private readonly ConcurrentDictionary<string, CodingWorkspaceCorpusSnapshot> _corpora = new(PathComparer);

    /// <summary>
    /// Refreshes and returns all current markdown sections under <paramref name="workspaceRoot"/>.
    /// Modified files are reparsed; unchanged files reuse their cached sections; deleted files are evicted.
    /// </summary>
    public IReadOnlyList<CachedMarkdownFile> GetWorkspaceMarkdownFiles(
        string workspaceRoot,
        int maxFiles,
        long maxFileBytes,
        CancellationToken ct = default)
        => GetWorkspaceCorpus(workspaceRoot, maxFiles, maxFileBytes, ct).Files;

    /// <summary>
    /// Refreshes workspace markdown files and returns a cached corpus snapshot with precomputed
    /// section document frequencies and inverted index. Unchanged workspaces reuse the existing
    /// inverted index with zero section flattening or DF recomputation.
    /// </summary>
    public CodingWorkspaceCorpusSnapshot GetWorkspaceCorpus(
        string workspaceRoot,
        int maxFiles,
        long maxFileBytes,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return CodingWorkspaceCorpusSnapshot.Empty(workspaceRoot ?? string.Empty);

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var clampedMaxFiles = Math.Clamp(maxFiles, 1, 2_000);
        var (discovered, truncatedByLimit, skippedIoOrLink) = DiscoverMarkdownPaths(root, clampedMaxFiles, ct);
        var active = new HashSet<string>(PathComparer);

        var results = new CachedMarkdownFile?[discovered.Count];
        if (discovered.Count > 16)
        {
            Parallel.For(0, discovered.Count, new ParallelOptions { CancellationToken = ct }, i =>
            {
                var (fullPath, relativePath) = discovered[i];
                results[i] = GetOrRefreshFile(fullPath, relativePath, maxFileBytes);
            });
        }
        else
        {
            for (var i = 0; i < discovered.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (fullPath, relativePath) = discovered[i];
                results[i] = GetOrRefreshFile(fullPath, relativePath, maxFileBytes);
            }
        }

        var result = new List<CachedMarkdownFile>(discovered.Count);
        var skippedUnreadableOrOversized = false;
        for (var i = 0; i < discovered.Count; i++)
        {
            active.Add(discovered[i].FullPath);
            if (results[i] is { } cached) result.Add(cached);
            else skippedUnreadableOrOversized = true;
        }

        // Evict deleted files belonging to this workspace root so stale entries never linger.
        var rootPrefix = root + Path.DirectorySeparatorChar;
        var pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        foreach (var key in _files.Keys)
        {
            if (key.StartsWith(rootPrefix, pathComparison) && !active.Contains(key))
            {
                _files.TryRemove(key, out _);
            }
        }

        var isCompleteCorpus = !truncatedByLimit && !skippedIoOrLink && !skippedUnreadableOrOversized;
        var fingerprint = ComputeSnapshotFingerprint(result, isCompleteCorpus);
        if (_corpora.TryGetValue(root, out var cachedCorpus)
            && string.Equals(cachedCorpus.SnapshotFingerprint, fingerprint, StringComparison.Ordinal))
        {
            return cachedCorpus;
        }

        var rebuilt = BuildCorpusSnapshot(root, result, isCompleteCorpus, fingerprint);
        _corpora[root] = rebuilt;
        return rebuilt;
    }

    /// <summary>Loads or refreshes a single file on disk (used for SKILL.md and targeted re-checks).</summary>
    public CachedMarkdownFile? GetOrRefreshFile(string fullPath, string relativePath, long maxFileBytes)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                _files.TryRemove(fullPath, out _);
                return null;
            }
            if (info.Length == 0 || info.Length > maxFileBytes)
                return null;

            var mtime = info.LastWriteTimeUtc;
            if (_files.TryGetValue(fullPath, out var existing)
                && existing.Length == info.Length
                && existing.LastWriteUtcTicks == mtime
                && string.Equals(existing.RelativePath, relativePath, StringComparison.Ordinal))
            {
                return existing;
            }

            var bytes = File.ReadAllBytes(fullPath);
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var text = Encoding.UTF8.GetString(bytes);
            if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
            var sections = ParseSections(relativePath, fullPath, text, sha, new DateTimeOffset(mtime, TimeSpan.Zero));
            var refreshed = new CachedMarkdownFile(relativePath, fullPath, bytes.Length, mtime, sha, sections);
            _files[fullPath] = refreshed;
            return refreshed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _files.TryRemove(fullPath, out _);
            return null;
        }
    }

    internal void Invalidate(string path, string observedHash)
    {
        if (_files.TryGetValue(path, out var cached) && cached.Sha256 == observedHash)
            _files.TryRemove(KeyValuePair.Create(path, cached));

        // Drop any cached workspace corpus whose root contains this path so revalidation retries rebuild fresh stats.
        var pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        foreach (var root in _corpora.Keys)
        {
            if (path.StartsWith(root + Path.DirectorySeparatorChar, pathComparison)
                || string.Equals(path, root, pathComparison))
            {
                _corpora.TryRemove(root, out _);
            }
        }
    }

    /// <summary>Computes live SHA-256 for revalidation, or null when missing/unreadable/linked.</summary>
    public static string? TryComputeLiveSha256(string fullPath, long maxFileBytes)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > maxFileBytes)
                return null;
            var bytes = File.ReadAllBytes(fullPath);
            return Convert.ToHexStringLower(SHA256.HashData(bytes));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>IDF-weighted lexical + heading + quoted-phrase search across cached markdown files.</summary>
    public static IReadOnlyList<MarkdownSearchHit> Search(
        IReadOnlyList<CachedMarkdownFile> files,
        string query,
        int limit = 16)
        => Search(files, query, limit, externalTermFrequencies: null);

    /// <summary>IDF-weighted lexical + heading + quoted-phrase search with optional corpus IDF statistics.</summary>
    public static IReadOnlyList<MarkdownSearchHit> Search(
        IReadOnlyList<CachedMarkdownFile> files,
        string query,
        int limit,
        ContextTermFrequencies? externalTermFrequencies)
    {
        if (files.Count == 0 || string.IsNullOrWhiteSpace(query))
            return [];

        var corpus = BuildCorpusSnapshot(string.Empty, files, isCompleteCorpus: false, snapshotFingerprint: string.Empty);
        return Search(corpus, query, limit, externalTermFrequencies);
    }

    /// <summary>
    /// Fast inverted-index + corpus-IDF + quoted-phrase + strict-anchor search over a precomputed
    /// <see cref="CodingWorkspaceCorpusSnapshot"/>.
    /// </summary>
    public static IReadOnlyList<MarkdownSearchHit> Search(
        CodingWorkspaceCorpusSnapshot corpus,
        string query,
        int limit = 16,
        ContextTermFrequencies? externalTermFrequencies = null)
    {
        if (corpus.AllSections.Count == 0 || string.IsNullOrWhiteSpace(query))
            return [];

        var cleanQuery = ContextQueryAnalyzer.StripSyntheticAnnotations(query);
        var anchors = ContextQueryAnalyzer.ExtractStrictAnchors(cleanQuery);
        var queryTerms = Tokenize(cleanQuery).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (queryTerms.Length == 0 && anchors.QuotedPhrases.Count == 0)
            return [];

        var allSections = corpus.AllSections;
        var candidateIndices = GatherCandidateSectionIndices(corpus, queryTerms);
        if (candidateIndices.Count == 0 && anchors.QuotedPhrases.Count > 0)
        {
            // Rare punctuation-only or non-tokenized quoted phrase: scan sections directly.
            for (var i = 0; i < allSections.Count; i++) candidateIndices.Add(i);
        }
        if (candidateIndices.Count == 0)
            return [];

        var normalizedQuery = NormalizePhrase(cleanQuery);
        var minTerms = queryTerms.Length >= 3 ? 2 : 1;
        var hits = new List<MarkdownSearchHit>(Math.Min(candidateIndices.Count, 64));

        foreach (var sectionIndex in candidateIndices)
        {
            var sec = allSections[sectionIndex];
            var matched = 0;
            var rawScore = 0.0;
            var headingMatch = false;

            foreach (var term in queryTerms)
            {
                var tf = LookupTermFrequency(sec.TermFrequencies, term, out var isPrefixOnly);
                if (tf <= 0) continue;

                matched++;
                double idf;
                if (externalTermFrequencies is { HasCorpus: true } ext && ext.TryGetDocumentFrequency(term, out _))
                {
                    idf = ext.InverseDocumentFrequency(term);
                }
                else
                {
                    var df = corpus.DocumentFrequencies.TryGetValue(term, out var rawDf) ? Math.Max(1L, rawDf) : 1L;
                    idf = Math.Log(1.0 + (allSections.Count + 1.0) / (df + 0.5));
                }

                var tfWeight = 1.0 + Math.Log(1.0 + tf);
                var weight = idf * tfWeight * (isPrefixOnly ? 0.72 : 1.0);

                if (sec.HeadingTerms.Contains(term) || sec.RelativePath.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    weight *= 1.65;
                    headingMatch = true;
                }

                // Reward code-like identifiers (PascalCase, snake_case, dotted names).
                if (IsCodeLikeIdentifier(term))
                    weight *= 1.45;

                rawScore += weight;
            }

            var quotedInHeading = anchors.QuotedPhrases.Count > 0
                && (ContextQueryAnalyzer.MatchesAnyQuotedPhrase(sec.Heading, anchors.QuotedPhrases)
                    || ContextQueryAnalyzer.MatchesAnyQuotedPhrase(sec.RelativePath, anchors.QuotedPhrases));
            var quotedInBody = quotedInHeading
                || (anchors.QuotedPhrases.Count > 0 && ContextQueryAnalyzer.MatchesAnyQuotedPhrase(sec.Content, anchors.QuotedPhrases));
            var exactPhrase = quotedInBody
                || (normalizedQuery.Length >= 8
                    && ContextQueryAnalyzer.MatchesQuotedPhrase(sec.Content, normalizedQuery));

            if (matched == 0 && !quotedInBody) continue;
            if (!quotedInBody
                && matched < minTerms
                && !headingMatch
                && !queryTerms.Any(t => IsCodeLikeIdentifier(t) && sec.TermFrequencies.ContainsKey(t)))
                continue;

            if (quotedInHeading)
            {
                headingMatch = true;
                rawScore = Math.Max(rawScore, 6.0) * 1.8;
            }
            else if (quotedInBody)
            {
                rawScore = Math.Max(rawScore, 4.5) * 1.5;
            }
            else if (exactPhrase)
            {
                rawScore *= 1.4;
            }

            if (anchors.CodeIdentifiers.Count > 0
                && anchors.CodeIdentifiers.Any(code => ContextQueryAnalyzer.SpecificTermMatches(sec.Content, code)
                                                       || ContextQueryAnalyzer.SpecificTermMatches(sec.Heading, code)))
            {
                rawScore *= 1.35;
            }

            var coverage = queryTerms.Length == 0 ? 1.0 : (double)matched / queryTerms.Length;
            // Normalize into (0.20, 0.98] for ContextPackTrimmer compatibility.
            var normalized = quotedInHeading
                ? Math.Clamp(0.75 + (0.23 * (1.0 - Math.Exp(-rawScore / 5.0))), 0.75, 0.98)
                : quotedInBody
                    ? Math.Clamp(0.65 + (0.30 * (1.0 - Math.Exp(-rawScore / 5.0))), 0.65, 0.96)
                    : Math.Clamp(0.22 + (0.45 * coverage) + (0.31 * (1.0 - Math.Exp(-rawScore / 4.5))), 0.20, 0.98);
            hits.Add(new MarkdownSearchHit(sec, normalized, matched, headingMatch, exactPhrase));
        }

        return hits
            .OrderByDescending(static h => h.ExactPhraseMatch)
            .ThenByDescending(static h => h.Score)
            .ThenByDescending(static h => h.MatchedTerms)
            .ThenByDescending(static h => h.HeadingMatch)
            .ThenByDescending(static h => h.Section.LastWriteUtc)
            .ThenBy(static h => h.Section.RelativePath, StringComparer.Ordinal)
            .ThenBy(static h => h.Section.StartLine)
            .Take(Math.Max(1, limit))
            .ToArray();
    }

    public static IReadOnlyList<string> Tokenize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var normalized = ContextQueryAnalyzer.NormalizeQuotedText(text);
        if (normalized.Length == 0) return [];

        var list = new List<string>();
        foreach (Match match in TokenPattern.Matches(normalized))
        {
            var raw = match.Value.Trim('.', '-', '_');
            if (raw.Length < 2) continue;
            if (raw.Length == 2 && !(char.IsUpper(raw[0]) && char.IsUpper(raw[1]))) continue;
            if (!StopWords.Contains(raw))
                list.Add(raw);

            // Split snake_case / kebab-case / dotted identifiers into component tokens.
            if (raw.IndexOfAny(['.', '-', '_']) >= 0)
            {
                foreach (var part in raw.Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (part.Length >= 3 && !StopWords.Contains(part))
                        list.Add(part);
                    AddCamelCaseParts(part, list);
                }
            }
            else
            {
                // Split PascalCase / camelCase identifiers (e.g. OAuthLoopbackListener -> OAuth, Loopback, Listener)
                // so prose docs and symbol names bridge naturally in both directions.
                AddCamelCaseParts(raw, list);
            }
        }
        return list;
    }

    internal static bool IsCodeLikeIdentifier(string token)
    {
        if (token.Length < 3) return false;
        if (token.IndexOfAny(['_', '.', '-', '/']) >= 0) return true;
        var hasUpper = false;
        var hasLower = false;
        for (var i = 1; i < token.Length; i++)
        {
            if (char.IsUpper(token[i])) hasUpper = true;
            if (char.IsLower(token[i])) hasLower = true;
        }
        return hasUpper && hasLower;
    }

    private static void AddCamelCaseParts(string token, List<string> list)
    {
        if (token.Length < 5) return;
        var start = 0;
        var emitted = false;
        for (var i = 1; i < token.Length; i++)
        {
            var prev = token[i - 1];
            var cur = token[i];
            var next = i + 1 < token.Length ? token[i + 1] : '\0';
            var isBoundary = char.IsUpper(cur)
                && (char.IsLower(prev) || (char.IsUpper(prev) && next != '\0' && char.IsLower(next)));
            if (!isBoundary) continue;

            if (i > start)
            {
                var part = token[start..i];
                if ((part.Length >= 3 || (part.Length == 2 && char.IsUpper(part[0]) && char.IsUpper(part[1])))
                    && !StopWords.Contains(part))
                {
                    list.Add(part);
                }
                emitted = true;
            }
            start = i;
        }

        if (emitted && start < token.Length)
        {
            var tail = token[start..];
            if ((tail.Length >= 3 || (tail.Length == 2 && char.IsUpper(tail[0]) && char.IsUpper(tail[1])))
                && !StopWords.Contains(tail))
            {
                list.Add(tail);
            }
        }
    }

    private static HashSet<int> GatherCandidateSectionIndices(
        CodingWorkspaceCorpusSnapshot corpus,
        IReadOnlyList<string> queryTerms)
    {
        var candidates = new HashSet<int>();
        var index = corpus.InvertedIndex;

        void AddPosting(string key)
        {
            if (index.TryGetValue(key, out var postings))
            {
                foreach (var idx in postings) candidates.Add(idx);
            }
        }

        foreach (var term in queryTerms)
        {
            AddPosting(term);
            if (term.Length >= 4)
            {
                if (term.EndsWith("es", StringComparison.OrdinalIgnoreCase)) AddPosting(term[..^2]);
                if (term.EndsWith('s')) AddPosting(term[..^1]);
                AddPosting(term + "s");
                AddPosting(term + "es");
                AddPosting(term + "ed");
                AddPosting(term + "ing");
            }
        }

        return candidates;
    }

    private static string ComputeSnapshotFingerprint(IReadOnlyList<CachedMarkdownFile> files, bool isCompleteCorpus)
    {
        var sb = new StringBuilder(files.Count * 96 + 16);
        sb.Append(isCompleteCorpus ? '1' : '0').Append('|').Append(files.Count);
        foreach (var f in files)
        {
            sb.Append('\n').Append(f.RelativePath)
              .Append('|').Append(f.Length)
              .Append('|').Append(f.LastWriteUtcTicks.Ticks)
              .Append('|').Append(f.Sha256);
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static CodingWorkspaceCorpusSnapshot BuildCorpusSnapshot(
        string workspaceRoot,
        IReadOnlyList<CachedMarkdownFile> files,
        bool isCompleteCorpus,
        string snapshotFingerprint)
    {
        var allSections = files.SelectMany(static f => f.Sections).ToArray();
        var postingLists = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < allSections.Length; i++)
        {
            foreach (var term in allSections[i].TermFrequencies.Keys)
            {
                if (!postingLists.TryGetValue(term, out var list))
                {
                    list = [];
                    postingLists[term] = list;
                }
                list.Add(i);
            }
        }

        var df = new Dictionary<string, long>(postingLists.Count, StringComparer.OrdinalIgnoreCase);
        var inverted = new Dictionary<string, int[]>(postingLists.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (term, list) in postingLists)
        {
            df[term] = list.Count;
            inverted[term] = list.ToArray();
        }

        return new CodingWorkspaceCorpusSnapshot(
            workspaceRoot,
            files,
            allSections,
            df,
            inverted,
            isCompleteCorpus,
            snapshotFingerprint);
    }

    private static int LookupTermFrequency(IReadOnlyDictionary<string, int> tfMap, string term, out bool isPrefixOnly)
    {
        if (tfMap.TryGetValue(term, out var exact))
        {
            isPrefixOnly = false;
            return exact;
        }
        // Simple English plural/singular normalization in O(1) without scanning every key.
        if (term.Length >= 4)
        {
            if (term.EndsWith("es", StringComparison.OrdinalIgnoreCase) && tfMap.TryGetValue(term[..^2], out var stemEs))
            { isPrefixOnly = true; return stemEs; }
            if (term.EndsWith('s') && tfMap.TryGetValue(term[..^1], out var stemS))
            { isPrefixOnly = true; return stemS; }
            if (tfMap.TryGetValue(term + "s", out var pluralS))
            { isPrefixOnly = true; return pluralS; }
            if (tfMap.TryGetValue(term + "es", out var pluralEs))
            { isPrefixOnly = true; return pluralEs; }
            if (tfMap.TryGetValue(term + "ed", out var pastEd))
            { isPrefixOnly = true; return pastEd; }
            if (tfMap.TryGetValue(term + "ing", out var gerund))
            { isPrefixOnly = true; return gerund; }
        }
        isPrefixOnly = false;
        return 0;
    }

    private static string NormalizePhrase(string text)
        => Regex.Replace(text.Trim(), @"\s+", " ");

    private static (List<(string FullPath, string RelativePath)> Paths, bool TruncatedByLimit, bool SkippedIoOrLink) DiscoverMarkdownPaths(
        string root, int maxFiles, CancellationToken ct)
    {
        var results = new List<(string FullPath, string RelativePath)>();
        var queue = new Queue<(string Dir, int Depth)>();
        var truncatedByLimit = false;
        var skippedIoOrLink = false;
        queue.Enqueue((root, 0));

        while (queue.Count > 0 && results.Count < maxFiles)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, depth) = queue.Dequeue();

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.md").Order(StringComparer.OrdinalIgnoreCase); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skippedIoOrLink = true; continue; }

            foreach (var file in files)
            {
                if (results.Count >= maxFiles) { truncatedByLimit = true; break; }
                if (IsReparsePoint(file)) { skippedIoOrLink = true; continue; }
                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (IsOwnedSkillFile(rel)) continue;
                results.Add((file, rel));
            }

            if (depth >= MaxDirectoryDepth || results.Count >= maxFiles)
            {
                if (results.Count >= maxFiles) truncatedByLimit = true;
                continue;
            }

            IEnumerable<string> subdirs;
            try
            {
                subdirs = Directory.EnumerateDirectories(dir)
                    .OrderBy(d => depth == 0 ? DirectoryPriorityBucket(Path.GetFileName(d)) : 4)
                    .ThenBy(static d => d, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skippedIoOrLink = true; continue; }

            foreach (var sub in subdirs)
            {
                var name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name) || IgnoredDirectories.Contains(name)) continue;
                if (name[0] == '.' && !name.Equals(".swarmcode", StringComparison.OrdinalIgnoreCase) && !name.Equals(".agents", StringComparison.OrdinalIgnoreCase)) continue;
                if (IsReparsePoint(sub)) { skippedIoOrLink = true; continue; }
                queue.Enqueue((sub, depth + 1));
            }
        }

        if (queue.Count > 0 && results.Count >= maxFiles)
            truncatedByLimit = true;

        // Deterministic priority: root MEMORY.md / AGENTS.md / README.md, memory/, docs/, agent-recipes/, then lexicographic.
        var ordered = results
            .OrderBy(static r => PriorityBucket(r.RelativePath))
            .ThenBy(static r => r.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return (ordered, truncatedByLimit, skippedIoOrLink);
    }

    private static bool IsOwnedSkillFile(string relativePath)
        => relativePath.EndsWith("/SKILL.md", StringComparison.OrdinalIgnoreCase)
           && (relativePath.StartsWith(".swarmcode/skills/", StringComparison.OrdinalIgnoreCase)
               || relativePath.StartsWith(".claude/skills/", StringComparison.OrdinalIgnoreCase)
               || relativePath.StartsWith(".agents/skills/", StringComparison.OrdinalIgnoreCase));

    private static int DirectoryPriorityBucket(string? name) => (name ?? string.Empty).ToLowerInvariant() switch
    {
        "memory" => 0,
        "docs" => 1,
        "agent-recipes" => 2,
        "design" => 3,
        _ => 4
    };

    private static int PriorityBucket(string relativePath)
    {
        if (relativePath.Equals("MEMORY.md", StringComparison.OrdinalIgnoreCase)
            || relativePath.Equals("AGENTS.md", StringComparison.OrdinalIgnoreCase)) return 0;
        if (relativePath.StartsWith("memory/", StringComparison.OrdinalIgnoreCase)) return 1;
        if (relativePath.StartsWith("docs/", StringComparison.OrdinalIgnoreCase)) return 2;
        if (relativePath.StartsWith("agent-recipes/", StringComparison.OrdinalIgnoreCase)) return 3;
        return 4;
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static IReadOnlyList<MarkdownSectionEntry> ParseSections(
        string relativePath,
        string fullPath,
        string text,
        string sha256,
        DateTimeOffset lastWriteUtc)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var sections = new List<MarkdownSectionEntry>();
        var headingStack = new string[4];
        var hasFrontmatter = TryExtractYamlFrontmatter(
            lines,
            out var startIndex,
            out var pendingFrontmatter,
            out var frontmatterTitle);
        var currentHeading = !string.IsNullOrWhiteSpace(frontmatterTitle)
            ? frontmatterTitle
            : Path.GetFileNameWithoutExtension(relativePath);
        var sectionStart = startIndex + 1;
        var buffer = new StringBuilder();
        var frontmatterFolded = false;

        void Flush(int endLine)
        {
            var body = buffer.ToString().Trim();
            buffer.Clear();
            if (body.Length == 0) return;

            // Skip bare heading-only preambles when a subheading immediately follows.
            var bodyLines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (bodyLines.Length == 1 && bodyLines[0].TrimStart().StartsWith('#'))
                return;

            var effectiveStart = sectionStart;
            if (hasFrontmatter && !frontmatterFolded)
            {
                frontmatterFolded = true;
                effectiveStart = 1;
                if (!string.IsNullOrWhiteSpace(pendingFrontmatter))
                    body = pendingFrontmatter + "\n" + body;
            }

            // Split long sections into bounded chunks so citations stay precise and wire-compact.
            var offset = 0;
            while (offset < body.Length)
            {
                var take = Math.Min(MaxSectionChars, body.Length - offset);
                if (offset + take < body.Length)
                {
                    var nl = body.LastIndexOf('\n', offset + take - 1, Math.Min(200, take));
                    if (nl > offset + 200) take = nl - offset;
                }
                var chunk = body.Substring(offset, take).Trim();
                offset += take;
                if (chunk.Length == 0) continue;

                var tf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var token in Tokenize(currentHeading + " " + relativePath + " " + chunk))
                    tf[token] = tf.GetValueOrDefault(token) + 1;

                var headingTerms = new HashSet<string>(
                    Tokenize(currentHeading + " " + relativePath),
                    StringComparer.OrdinalIgnoreCase);

                sections.Add(new MarkdownSectionEntry(
                    relativePath,
                    fullPath,
                    currentHeading,
                    effectiveStart,
                    Math.Max(effectiveStart, endLine),
                    chunk,
                    sha256,
                    lastWriteUtc,
                    tf,
                    headingTerms));
            }
        }

        var inFence = false;
        for (var i = startIndex; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
                inFence = !inFence;

            if (!inFence && trimmed.StartsWith('#'))
            {
                var hashes = 0;
                while (hashes < trimmed.Length && hashes < 4 && trimmed[hashes] == '#') hashes++;
                if (hashes is >= 1 and <= 4 && trimmed.Length > hashes && trimmed[hashes] == ' ')
                {
                    Flush(i);
                    var title = trimmed[(hashes + 1)..].Trim();
                    headingStack[hashes - 1] = title;
                    for (var j = hashes; j < headingStack.Length; j++) headingStack[j] = string.Empty;
                    currentHeading = string.Join(" > ", headingStack.Where(static h => !string.IsNullOrWhiteSpace(h)));
                    if (string.IsNullOrWhiteSpace(currentHeading))
                        currentHeading = Path.GetFileNameWithoutExtension(relativePath);
                    sectionStart = i + 1;
                    buffer.AppendLine(line);
                    continue;
                }
            }

            buffer.AppendLine(line);
        }

        Flush(lines.Length);

        // Fallback for a frontmatter-only document with no body lines after the closing delimiter.
        if (sections.Count == 0 && hasFrontmatter && !string.IsNullOrWhiteSpace(pendingFrontmatter))
        {
            buffer.Append(pendingFrontmatter);
            sectionStart = 1;
            frontmatterFolded = true;
            Flush(Math.Max(1, startIndex));
        }

        return sections;
    }

    private static bool TryExtractYamlFrontmatter(
        string[] lines,
        out int bodyStartIndex,
        out string? foldedMetadata,
        out string? frontmatterTitle)
    {
        bodyStartIndex = 0;
        foldedMetadata = null;
        frontmatterTitle = null;

        if (lines.Length < 2 || !string.Equals(lines[0].TrimEnd(), "---", StringComparison.Ordinal))
            return false;

        var maxClosingIndex = Math.Min(lines.Length - 1, 60);
        var closingIndex = -1;
        for (var i = 1; i <= maxClosingIndex; i++)
        {
            var trimmedEnd = lines[i].TrimEnd();
            if (string.Equals(trimmedEnd, "---", StringComparison.Ordinal)
                || string.Equals(trimmedEnd, "...", StringComparison.Ordinal))
            {
                closingIndex = i;
                break;
            }
        }

        if (closingIndex < 0)
            return false;

        var hasYamlKey = false;
        var hasNonBlankLine = false;
        var inPriorityKey = false;
        var rawLines = new List<string>();
        var priorityLines = new List<string>();
        string? nameValue = null;
        string? titleValue = null;

        for (var i = 1; i < closingIndex; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;

            var isIndented = char.IsWhiteSpace(line[0]);
            if (trimmed.StartsWith('#'))
            {
                // An unindented `# ` heading before any YAML key is markdown content, not a YAML comment.
                if (!isIndented && !hasYamlKey && IsMarkdownHeadingLine(trimmed))
                    return false;
                hasNonBlankLine = true;
                continue;
            }

            hasNonBlankLine = true;

            var colon = trimmed.IndexOf(':');
            var isKeyLine = !isIndented
                && colon > 0
                && (colon == trimmed.Length - 1 || char.IsWhiteSpace(trimmed[colon + 1]))
                && IsYamlKeyPrefix(trimmed.AsSpan(0, colon));
            if (isKeyLine)
            {
                hasYamlKey = true;
                var key = trimmed[..colon].Trim();
                var value = trimmed[(colon + 1)..].Trim().Trim('"', '\'');
                if (value.Length > 0 && !IsYamlBlockScalarIndicator(value))
                {
                    if (key.Equals("title", StringComparison.OrdinalIgnoreCase))
                        titleValue ??= value;
                    else if (key.Equals("name", StringComparison.OrdinalIgnoreCase))
                        nameValue ??= value;
                }

                inPriorityKey = key.Equals("name", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("title", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("description", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("summary", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("tags", StringComparison.OrdinalIgnoreCase);

                if (inPriorityKey)
                    priorityLines.Add(trimmed);
            }
            else if (isIndented)
            {
                if (!hasYamlKey)
                    return false;
                if (inPriorityKey)
                    priorityLines.Add(trimmed);
            }
            else if (trimmed == "-" || trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                if (!hasYamlKey)
                    return false;
                if (inPriorityKey)
                    priorityLines.Add(trimmed);
            }
            else
            {
                // Non-YAML unindented prose between horizontal rules: treat the entire file as normal markdown.
                return false;
            }

            rawLines.Add(trimmed);
        }

        if (hasNonBlankLine && !hasYamlKey)
            return false;

        bodyStartIndex = closingIndex + 1;
        frontmatterTitle = titleValue ?? nameValue;

        if (rawLines.Count > 0)
        {
            var joined = string.Join('\n', rawLines);
            if (joined.Length <= 320)
            {
                foldedMetadata = joined;
            }
            else if (priorityLines.Count > 0)
            {
                var compact = string.Join('\n', priorityLines);
                foldedMetadata = compact.Length <= 320 ? compact : compact[..320].TrimEnd();
            }
            else
            {
                foldedMetadata = joined[..320].TrimEnd();
            }
        }

        return true;
    }

    private static bool IsMarkdownHeadingLine(string trimmed)
    {
        var hashes = 0;
        while (hashes < trimmed.Length && hashes < 6 && trimmed[hashes] == '#') hashes++;
        return hashes is >= 1 and <= 6 && trimmed.Length > hashes && trimmed[hashes] == ' ';
    }

    private static bool IsYamlBlockScalarIndicator(string value)
    {
        if (value.Length == 0 || (value[0] != '|' && value[0] != '>'))
            return false;
        for (var i = 1; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch is not ('-' or '+') && !char.IsAsciiDigit(ch))
                return false;
        }
        return true;
    }

    private static bool IsYamlKeyPrefix(ReadOnlySpan<char> key)
    {
        var trimmed = key.Trim();
        if (trimmed.Length == 0) return false;
        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (!(char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.'))
                return false;
        }
        return true;
    }
}
