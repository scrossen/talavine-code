using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Context;
using SwarmCore.Coding.Projects;
using SwarmCore.Coding.Prompting;
using SwarmCore.Knowledge;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Context;

/// <summary>One declared symbol (type, interface, function, method) parsed from a source file.</summary>
public sealed record CodeSymbolDeclaration(
    string Name,
    string QualifiedName,
    string Kind,
    int StartLine,
    int EndLine,
    string Signature,
    string Snippet,
    IReadOnlyList<string> BaseTypes);

/// <summary>Live-refreshed parsed symbol and reference summary for one source or project file.</summary>
public sealed record CachedCodeFile(
    string RelativePath,
    string FullPath,
    string Language,
    long Length,
    DateTime LastWriteUtc,
    string Sha256,
    bool IsTestFile,
    string? ProjectName,
    IReadOnlyList<CodeSymbolDeclaration> Declarations,
    IReadOnlySet<string> ReferencedSymbols,
    IReadOnlyList<string> ProjectReferences);

/// <summary>Workspace-level symbol and 1-hop reference graph snapshot for a query's anchor symbols.</summary>
public sealed record CodingSymbolGraphSnapshot(
    string WorkspaceRoot,
    IReadOnlyList<CachedCodeFile> Files,
    IReadOnlyDictionary<string, List<(CachedCodeFile File, CodeSymbolDeclaration Decl)>> DeclarationsByName,
    IReadOnlyDictionary<string, List<CachedCodeFile>> ReferencersBySymbol,
    IReadOnlyDictionary<string, List<(CachedCodeFile File, CodeSymbolDeclaration Decl)>> ImplementersByBaseType,
    IReadOnlyDictionary<string, IReadOnlyList<string>> ProjectDepsByProject,
    IReadOnlyDictionary<string, IReadOnlyList<string>> ProjectDependentsByProject,
    IReadOnlyDictionary<string, CachedCodeFile> FilesByRelativePath,
    IReadOnlyList<CodeInventoryFile> AllInventoryFiles);

/// <summary>Lightweight discovered source file entry (no disk content read until needed).</summary>
public sealed record CodeInventoryFile(
    string RelativePath,
    string FullPath,
    string Language,
    string Stem,
    bool IsTestFile);

/// <summary>
/// Fast, live-refreshing, multi-language symbol and 1-hop reference graph cache for coding workspaces.
/// Uses a lightweight directory inventory + query-scoped parallel substring pre-filter so large
/// monorepos (3,000+ files) resolve symbol definitions, interfaces, callers, tests, and project
/// references in tens of milliseconds without eager full-repo parsing.
/// Revalidates candidate file SHA-256 digests on disk so same-size, same-mtime edits are never stale.
/// </summary>
public sealed class CodingSymbolGraphCache
{
    private const int MaxDirectoryDepth = 8;
    private const int MaxSnippetLines = 8;
    private const int MaxSnippetChars = 480;
    private const int MaxReferencedSymbolsPerFile = 200;
    private const int MaxReferencerFilesPerQuery = 32;
    private const int MaxDeclarationFilesPerQuery = 16;
    private const int MaxCachedFiles = 2_000;
    private const int MaxRawTextEntries = 1_000;
    private const long MaxRawTextBytes = 32L * 1024 * 1024;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(50);

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".vscode", ".build", ".local", ".tmp", ".release", ".dotnet",
        "bin", "obj", "node_modules", "packages", "TestResults", "Agent Handoff",
        "artifacts", "logs", "dist", "out", "__pycache__", ".venv", "venv", ".tox",
        ".claude", ".codex"
    };

    private static readonly Dictionary<string, string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "csharp",
        [".csproj"] = "csproj",
        [".py"] = "python",
        [".ts"] = "tsjs",
        [".tsx"] = "tsjs",
        [".js"] = "tsjs",
        [".jsx"] = "tsjs",
        [".razor"] = "razor"
    };

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static readonly Regex CSharpTypePattern = new(
        @"(?:^|;\s*)\s*(?:(?:public|internal|private|protected|static|sealed|abstract|partial|readonly|ref|unsafe|new|file)\s+)*(?<kind>class|interface|record\s+struct|record\s+class|record|struct|enum)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:<[^>\r\n]{1,120}>)?(?:\s*\([^)\r\n]{0,200}\))?(?:\s*:\s*(?<bases>[^{;\r\n]+?))?(?:\s+where\b|\s*[{\r\n;]|$)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CSharpMethodPattern = new(
        @"^\s*(?:public|internal|private|protected)\s+(?:(?:static|virtual|override|abstract|sealed|async|new|partial|readonly)\s+)*[A-Za-z_][A-Za-z0-9_<>?,\[\].]{0,80}\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:<[^>\r\n]{1,60}>)?\s*\(",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CSharpInterfaceMethodPattern = new(
        @"^\s*(?:(?:new|static|virtual|abstract|async)\s+)*[A-Za-z_][A-Za-z0-9_<>?,\[\].]{0,80}\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:<[^>\r\n]{1,60}>)?\s*\(",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex PythonClassPattern = new(
        @"^(?<indent>[ \t]*)class\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:\s*\((?<bases>[^)\r\n]*)\))?\s*:",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex PythonDefPattern = new(
        @"^(?<indent>[ \t]*)(?:async\s+)?def\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\(",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex PythonImportPattern = new(
        @"^\s*(?:from\s+(?<mod>[A-Za-z0-9_.]+)\s+import\s+(?<names>[^\r\n#]+)|import\s+(?<mods>[^\r\n#]+))",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex TsJsTypePattern = new(
        @"^\s*(?:export\s+)?(?:default\s+)?(?:abstract\s+)?(?<kind>class|interface|type|enum)\s+(?<name>[A-Za-z_$][A-Za-z0-9_$]*)(?:<[^>\r\n]{1,80}>)?(?:\s+(?:extends|implements)\s+(?<bases>[^{=\r\n]+))?",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex TsJsFunctionPattern = new(
        @"^\s*(?:export\s+)?(?:default\s+)?(?:async\s+)?function\s+(?<name>[A-Za-z_$][A-Za-z0-9_$]*)\s*(?:<[^>\r\n]{1,80}>)?\s*\(",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex RazorDirectivePattern = new(
        @"^\s*@(?<kind>inherits|implements|inject)\s+(?<type>[A-Za-z_][A-Za-z0-9_.<>]*)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CsprojProjectRefPattern = new(
        @"<ProjectReference\s+[^>]*Include\s*=\s*""(?<path>[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex IdentifierPattern = new(
        @"\b[A-Za-z_][A-Za-z0-9_]{3,63}\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly HashSet<string> LanguageKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "abstract", "async", "await", "base", "bool", "break", "byte", "case", "catch", "char",
        "class", "const", "continue", "decimal", "default", "delegate", "double", "else", "enum",
        "event", "explicit", "extern", "false", "finally", "fixed", "float", "foreach", "from",
        "global", "goto", "implicit", "import", "interface", "internal", "into", "lock", "long",
        "namespace", "nameof", "null", "object", "operator", "override", "params", "partial",
        "private", "protected", "public", "readonly", "record", "return", "sbyte", "sealed",
        "short", "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw",
        "true", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "value",
        "virtual", "void", "volatile", "where", "while", "yield", "self", "none", "pass",
        "raise", "lambda", "with", "assert", "elif", "except", "export", "function", "extends",
        "implements", "number", "boolean", "undefined", "super", "require", "module", "exports",
        "task", "list", "dict", "tuple", "args", "kwargs", "init", "main", "test", "tests",
        "result", "value", "values", "item", "items", "data", "name", "type", "index", "count",
        "length", "size", "error", "exception", "message", "text", "line", "lines", "path",
        "file", "files", "options", "config", "context", "request", "response", "token", "string"
    };

    private sealed class CachedRawText(long length, DateTime lastWriteUtc, string text, long approxBytes, long accessedTicks)
    {
        public long Length { get; } = length;
        public DateTime LastWriteUtc { get; } = lastWriteUtc;
        public string Text { get; } = text;
        public long ApproxBytes { get; } = approxBytes;
        private long _lastAccessedTicks = accessedTicks;
        public long LastAccessedTicks => Volatile.Read(ref _lastAccessedTicks);
        public void Touch(long nowTicks) => Volatile.Write(ref _lastAccessedTicks, nowTicks);
    }

    private readonly ConcurrentDictionary<string, CachedCodeFile> _files = new(PathComparer);
    private readonly ConcurrentDictionary<string, CachedRawText> _rawTextCache = new(PathComparer);
    private int _rawTextCount;
    private long _rawTextBytes;
    private int _trimmingRawText;

    public void Invalidate(string fullPath, string? expectedSha256 = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        var full = Path.GetFullPath(fullPath);
        RemoveRawText(full);
        if (expectedSha256 is null)
        {
            _files.TryRemove(full, out _);
            return;
        }
        if (_files.TryGetValue(full, out var existing)
            && string.Equals(existing.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            _files.TryRemove(new KeyValuePair<string, CachedCodeFile>(full, existing));
        }
    }

    /// <summary>
    /// Refreshes a single file on disk using SHA-256 verification so same-size, same-mtime edits
    /// are detected immediately on any matched candidate file.
    /// </summary>
    public CachedCodeFile? GetOrRefreshFileVerified(string fullPath, string relativePath, long maxFileBytes)
    {
        var liveSha = CodingMarkdownCache.TryComputeLiveSha256(fullPath, maxFileBytes);
        if (liveSha is null)
        {
            _files.TryRemove(fullPath, out _);
            RemoveRawText(fullPath);
            return null;
        }

        if (_files.TryGetValue(fullPath, out var existing)
            && string.Equals(existing.Sha256, liveSha, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.RelativePath, relativePath, StringComparison.Ordinal))
        {
            return existing;
        }

        return ParseAndCacheFile(fullPath, relativePath, maxFileBytes, forceRead: true);
    }

    /// <summary>
    /// Builds a query-scoped 1-hop symbol and project-reference graph for <paramref name="symbolQueries"/>
    /// and <paramref name="explicitRelativePaths"/> in tens of milliseconds even on 3,000+ file repos.
    /// </summary>
    public CodingSymbolGraphSnapshot QueryGraph(
        string workspaceRoot,
        IReadOnlyList<string> symbolQueries,
        IReadOnlyList<string> explicitRelativePaths,
        int maxFiles,
        long maxFileBytes,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return EmptySnapshot(workspaceRoot ?? string.Empty);

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var boundedMaxFiles = Math.Clamp(maxFiles, 10, 10_000);
        var boundedMaxBytes = Math.Clamp(maxFileBytes, 4 * 1024, 1024 * 1024);

        // Step 1: fast BFS inventory of supported code & project files (no file reads).
        var inventory = DiscoverCodeFiles(root, boundedMaxFiles, explicitRelativePaths, ct);
        if (inventory.Count == 0)
            return EmptySnapshot(root);

        // Step 2: build lightweight search needles from symbol queries (split Type.Member -> Type, Member).
        var searchNeedles = new List<string>(symbolQueries.Count * 2);
        var seenNeedles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sym in symbolQueries)
        {
            var dot = sym.IndexOf('.');
            if (dot > 0 && dot + 1 < sym.Length)
            {
                var owner = sym[..dot];
                var member = sym[(dot + 1)..];
                if (member.Length >= 4 && seenNeedles.Add(member)) searchNeedles.Add(member);
                if (owner.Length >= 4 && seenNeedles.Add(owner)) searchNeedles.Add(owner);
            }
            else if (sym.Length >= 4 && seenNeedles.Add(sym))
            {
                searchNeedles.Add(sym);
            }
        }
        var needleArray = searchNeedles.Take(8).ToArray();

        // Step 3: always parse all .csproj files (few and tiny) + explicit files + stem-matched files.
        var selectedFiles = new ConcurrentDictionary<string, CodeInventoryFile>(PathComparer);
        var explicitSet = new HashSet<string>(explicitRelativePaths.Select(static p => p.Replace('\\', '/').TrimStart('/')), PathComparer);
        var filesByStem = new Dictionary<string, List<CodeInventoryFile>>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in inventory)
        {
            if (!filesByStem.TryGetValue(item.Stem, out var stemList))
            {
                stemList = [];
                filesByStem[item.Stem] = stemList;
            }
            stemList.Add(item);

            if (item.Language == "csproj" || explicitSet.Contains(item.RelativePath))
            {
                selectedFiles[item.RelativePath] = item;
                continue;
            }

            foreach (var needle in needleArray)
            {
                if (item.Stem.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    selectedFiles[item.RelativePath] = item;
                    break;
                }
            }
        }

        // Step 4: parallel SIMD substring pre-filter across remaining source files.
        // Declaration-bearing files are tracked separately from referencers so callers
        // cannot crowd out a declaring file whose filename differs from the symbol name.
        if (needleArray.Length > 0)
        {
            var remaining = inventory
                .Where(f => f.Language != "csproj" && !selectedFiles.ContainsKey(f.RelativePath))
                .OrderBy(static f => f.IsTestFile)
                .ThenBy(static f => f.RelativePath, StringComparer.Ordinal)
                .ToArray();

            var declMatches = 0;
            var refMatches = 0;
            var hasStemSelectedNonTest = selectedFiles.Values.Any(static f => f.Language != "csproj" && !f.IsTestFile);
            var parallelOpts = new ParallelOptions
            {
                CancellationToken = ct,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8)
            };

            Parallel.ForEach(remaining, parallelOpts, (file, loopState) =>
            {
                var curDecls = Volatile.Read(ref declMatches);
                var curRefs = Volatile.Read(ref refMatches);
                var enoughDecls = curDecls >= MaxDeclarationFilesPerQuery
                    || (hasStemSelectedNonTest && curRefs >= 16)
                    || (curDecls >= 2 && curRefs >= 16);
                if (enoughDecls && curRefs >= 16)
                {
                    loopState.Stop();
                    return;
                }

                var raw = TryReadRawTextCached(file.FullPath, boundedMaxBytes);
                if (raw is null) return;

                string? matchedNeedle = null;
                for (var i = 0; i < needleArray.Length; i++)
                {
                    if (raw.IndexOf(needleArray[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        matchedNeedle = needleArray[i];
                        break;
                    }
                }
                if (matchedNeedle is null) return;

                var looksLikeDeclaration = LooksLikeDeclarationOf(raw, matchedNeedle);
                if (looksLikeDeclaration)
                {
                    if (curDecls < MaxDeclarationFilesPerQuery && selectedFiles.TryAdd(file.RelativePath, file))
                        Interlocked.Increment(ref declMatches);
                }
                else if (curRefs < MaxReferencerFilesPerQuery)
                {
                    if (selectedFiles.TryAdd(file.RelativePath, file))
                        Interlocked.Increment(ref refMatches);
                }
            });
        }

        // Step 5: parse only the selected files (typically 3-40 files -> < 5 ms!).
        var parsedMap = new Dictionary<string, CachedCodeFile>(selectedFiles.Count, PathComparer);
        foreach (var item in selectedFiles.Values)
        {
            ct.ThrowIfCancellationRequested();
            var parsed = ParseAndCacheFile(item.FullPath, item.RelativePath, boundedMaxBytes, forceRead: false);
            if (parsed is not null)
                parsedMap[parsed.RelativePath] = parsed;
        }

        // Step 6: 1-hop resolution for base types / interfaces of matched primary declarations
        // (O(1) lookup by filename stem in the already-built inventory).
        var baseTypesToResolve = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parsed in parsedMap.Values)
        {
            foreach (var decl in parsed.Declarations)
            {
                if (needleArray.Any(n => string.Equals(decl.Name, n, StringComparison.OrdinalIgnoreCase)
                                         || string.Equals(decl.QualifiedName, n, StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (var b in decl.BaseTypes)
                        baseTypesToResolve.Add(b);
                }
            }
        }
        foreach (var baseType in baseTypesToResolve.Take(8))
        {
            if (!filesByStem.TryGetValue(baseType, out var baseFiles)) continue;
            foreach (var bf in baseFiles.Take(2))
            {
                if (parsedMap.ContainsKey(bf.RelativePath)) continue;
                var parsed = ParseAndCacheFile(bf.FullPath, bf.RelativePath, boundedMaxBytes, forceRead: false);
                if (parsed is not null)
                    parsedMap[parsed.RelativePath] = parsed;
            }
        }

        return BuildSnapshot(root, parsedMap.Values.ToArray(), inventory);
    }

    private static List<CodeInventoryFile> DiscoverCodeFiles(
        string root,
        int maxFiles,
        IReadOnlyList<string> explicitRelativePaths,
        CancellationToken ct)
    {
        var rootPrefix = root + Path.DirectorySeparatorChar;
        var pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var discovered = new List<CodeInventoryFile>(256);
        var seenRel = new HashSet<string>(PathComparer);

        foreach (var rawRel in explicitRelativePaths)
        {
            var rel = rawRel.Replace('\\', '/').TrimStart('/');
            if (rel.Contains("..", StringComparison.Ordinal) || !seenRel.Add(rel)) continue;
            var ext = Path.GetExtension(rel);
            if (!SupportedExtensions.TryGetValue(ext, out var lang)) continue;
            var full = Path.GetFullPath(Path.Combine(root, rel));
            if (!full.StartsWith(rootPrefix, pathComparison)) continue;
            try
            {
                var info = new FileInfo(full);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var physical = SandboxPathResolver.ResolvePhysicalPath(full);
                if (!string.Equals(full, physical, pathComparison)) continue;
                discovered.Add(new CodeInventoryFile(rel, full, lang, Path.GetFileNameWithoutExtension(rel), IsTestFilePath(rel)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var queue = new Queue<(string Dir, string RelPrefix, int Depth)>();
        queue.Enqueue((root, string.Empty, 0));

        while (queue.Count > 0 && discovered.Count < maxFiles)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, relPrefix, depth) = queue.Dequeue();

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var full in files)
            {
                if (discovered.Count >= maxFiles) break;
                var ext = Path.GetExtension(full);
                if (!SupportedExtensions.TryGetValue(ext, out var lang)) continue;
                var name = Path.GetFileName(full);
                if (string.IsNullOrEmpty(name)) continue;
                var rel = relPrefix.Length == 0 ? name : string.Concat(relPrefix, "/", name);
                if (!seenRel.Add(rel)) continue;
                discovered.Add(new CodeInventoryFile(rel, full, lang, Path.GetFileNameWithoutExtension(name), IsTestFilePath(rel)));
            }

            if (depth >= MaxDirectoryDepth || discovered.Count >= maxFiles) continue;

            IEnumerable<string> subdirs;
            try { subdirs = Directory.EnumerateDirectories(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            var orderedSubs = new List<string>();
            foreach (var sub in subdirs)
            {
                var name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name) || name[0] == '.' || IgnoredDirectories.Contains(name))
                    continue;
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                orderedSubs.Add(name);
            }
            orderedSubs.Sort(StringComparer.Ordinal);
            foreach (var name in orderedSubs)
            {
                var subRel = relPrefix.Length == 0 ? name : string.Concat(relPrefix, "/", name);
                queue.Enqueue((Path.Combine(dir, name), subRel, depth + 1));
            }
        }

        return discovered;
    }

    private static bool LooksLikeDeclarationOf(string raw, string needle)
    {
        ReadOnlySpan<string> prefixes = ["class ", "interface ", "record ", "struct ", "enum ", "def ", "function ", "type "];
        var idx = 0;
        while ((idx = raw.IndexOf(needle, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var lineStart = raw.LastIndexOf('\n', Math.Max(0, idx - 1)) + 1;
            var spanLen = idx - lineStart;
            if (spanLen >= 0 && spanLen <= 120)
            {
                var before = raw.AsSpan(lineStart, spanLen);
                foreach (var p in prefixes)
                {
                    if (before.Contains(p.AsSpan(), StringComparison.Ordinal))
                        return true;
                }
            }
            idx += needle.Length;
        }
        return false;
    }

    private string? TryReadRawTextCached(string fullPath, long maxFileBytes)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(fullPath);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length <= 0 || info.Length > maxFileBytes)
            {
                RemoveRawText(fullPath);
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RemoveRawText(fullPath);
            return null;
        }

        var nowTicks = DateTime.UtcNow.Ticks;
        if (_rawTextCache.TryGetValue(fullPath, out var cached)
            && cached.Length == info.Length
            && cached.LastWriteUtc == info.LastWriteTimeUtc)
        {
            cached.Touch(nowTicks);
            return cached.Text;
        }

        try
        {
            var text = File.ReadAllText(fullPath, Encoding.UTF8);
            var fileName = Path.GetFileName(fullPath);
            if (!CodingAppFiles.Sensitive(fileName))
                PutRawText(fullPath, info.Length, info.LastWriteTimeUtc, text, nowTicks);
            else
                RemoveRawText(fullPath);
            return text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RemoveRawText(fullPath);
            return null;
        }
    }

    private void PutRawText(string fullPath, long length, DateTime lastWriteUtc, string text, long nowTicks)
    {
        var approxBytes = (long)text.Length * 2;
        var entry = new CachedRawText(length, lastWriteUtc, text, approxBytes, nowTicks);
        if (_rawTextCache.TryGetValue(fullPath, out var existing))
        {
            _rawTextCache[fullPath] = entry;
            Interlocked.Add(ref _rawTextBytes, approxBytes - existing.ApproxBytes);
        }
        else if (_rawTextCache.TryAdd(fullPath, entry))
        {
            Interlocked.Increment(ref _rawTextCount);
            Interlocked.Add(ref _rawTextBytes, approxBytes);
        }
        else
        {
            _rawTextCache[fullPath] = entry;
        }

        if (Volatile.Read(ref _rawTextCount) > MaxRawTextEntries
            || Volatile.Read(ref _rawTextBytes) > MaxRawTextBytes)
        {
            TrimRawTextCache();
        }
    }

    private void RemoveRawText(string fullPath)
    {
        if (_rawTextCache.TryRemove(fullPath, out var removed))
        {
            Interlocked.Decrement(ref _rawTextCount);
            Interlocked.Add(ref _rawTextBytes, -removed.ApproxBytes);
        }
    }

    private void TrimRawTextCache()
    {
        if (Interlocked.CompareExchange(ref _trimmingRawText, 1, 0) != 0)
            return;
        try
        {
            var targetEntries = MaxRawTextEntries * 3 / 4;
            var targetBytes = MaxRawTextBytes * 3 / 4;
            foreach (var kv in _rawTextCache.OrderBy(static p => p.Value.LastAccessedTicks))
            {
                if (Volatile.Read(ref _rawTextCount) <= targetEntries
                    && Volatile.Read(ref _rawTextBytes) <= targetBytes)
                {
                    break;
                }
                if (_rawTextCache.TryRemove(kv.Key, out var removed))
                {
                    Interlocked.Decrement(ref _rawTextCount);
                    Interlocked.Add(ref _rawTextBytes, -removed.ApproxBytes);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _trimmingRawText, 0);
        }
    }

    private CachedCodeFile? ParseAndCacheFile(string fullPath, string relativePath, long maxFileBytes, bool forceRead)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(fullPath);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                _files.TryRemove(fullPath, out _);
                RemoveRawText(fullPath);
                return null;
            }
            if (info.Length <= 0 || info.Length > maxFileBytes)
                return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _files.TryRemove(fullPath, out _);
            return null;
        }

        if (!forceRead
            && _files.TryGetValue(fullPath, out var existing)
            && existing.Length == info.Length
            && existing.LastWriteUtc == info.LastWriteTimeUtc
            && string.Equals(existing.RelativePath, relativePath, StringComparison.Ordinal))
        {
            return existing;
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(fullPath);
            if (bytes.Length == 0 || bytes.Length > maxFileBytes) return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _files.TryRemove(fullPath, out _);
            return null;
        }

        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var ext = Path.GetExtension(relativePath);
        if (!SupportedExtensions.TryGetValue(ext, out var language)) return null;

        var content = Encoding.UTF8.GetString(bytes);
        if (content.Length > 0 && content[0] == '\uFEFF')
            content = content[1..];
        var cacheFileName = Path.GetFileName(fullPath);
        if (!CodingAppFiles.Sensitive(cacheFileName))
            PutRawText(fullPath, bytes.Length, info.LastWriteTimeUtc, content, DateTime.UtcNow.Ticks);
        else
            RemoveRawText(fullPath);

        var isTest = IsTestFilePath(relativePath);
        var declarations = new List<CodeSymbolDeclaration>();
        var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projectRefs = new List<string>();
        string? projectName = null;

        try
        {
            switch (language)
            {
                case "csproj":
                    projectName = Path.GetFileNameWithoutExtension(relativePath);
                    ParseCsproj(content, projectRefs);
                    break;
                case "csharp":
                    ParseCSharp(content, declarations, references);
                    break;
                case "python":
                    ParsePython(content, declarations, references);
                    break;
                case "tsjs":
                    ParseTsJs(content, declarations, references);
                    break;
                case "razor":
                    ParseRazor(relativePath, content, declarations, references);
                    break;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Keep any declarations/references already collected without stalling retrieval.
        }

        var cached = new CachedCodeFile(
            relativePath,
            fullPath,
            language,
            bytes.Length,
            info.LastWriteTimeUtc,
            sha,
            isTest,
            projectName,
            declarations,
            references,
            projectRefs);
        if (_files.Count >= MaxCachedFiles)
            _files.Clear();
        _files[fullPath] = cached;
        return cached;
    }

    private static void ParseCsproj(string content, List<string> projectRefs)
    {
        foreach (Match m in CsprojProjectRefPattern.Matches(content))
        {
            var raw = m.Groups["path"].Value.Replace('\\', '/');
            var name = Path.GetFileNameWithoutExtension(raw);
            if (!string.IsNullOrWhiteSpace(name) && !projectRefs.Contains(name, StringComparer.OrdinalIgnoreCase))
                projectRefs.Add(name);
        }
    }

    private static void ParseCSharp(
        string content,
        List<CodeSymbolDeclaration> declarations,
        HashSet<string> references)
    {
        var lines = SplitLines(content);
        var declaredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? currentType = null;
        var currentTypeIsInterface = false;
        var currentTypeBraceDepth = -1;
        var braceDepth = 0;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0
                || trimmed.StartsWith("//", StringComparison.Ordinal)
                || trimmed.StartsWith("*", StringComparison.Ordinal)
                || trimmed.StartsWith("/*", StringComparison.Ordinal))
            {
                continue;
            }

            if (ContainsTypeKeyword(trimmed))
            {
                var typeMatch = CSharpTypePattern.Match(line);
                if (typeMatch.Success)
                {
                    var name = typeMatch.Groups["name"].Value;
                    var kind = typeMatch.Groups["kind"].Value.Replace("  ", " ");
                    var bases = ParseBaseList(typeMatch.Groups["bases"].Value);
                    var endLine = EstimateBlockEndLine(lines, i, maxScan: 120);
                    declarations.Add(new CodeSymbolDeclaration(
                        name,
                        name,
                        kind,
                        i + 1,
                        endLine,
                        ClipLine(trimmed, 180),
                        ExtractSnippet(lines, i, endLine),
                        bases));
                    declaredNames.Add(name);
                    foreach (var b in bases) references.Add(b);
                    var isBodylessSingleLine = line.TrimEnd().EndsWith(';') && !line.Contains('{');
                    if (!isBodylessSingleLine)
                    {
                        currentType = name;
                        currentTypeIsInterface = string.Equals(kind, "interface", StringComparison.Ordinal);
                        currentTypeBraceDepth = braceDepth;
                    }
                }
            }
            else if (currentType is not null
                     && trimmed.IndexOf('(') > 0
                     && (currentTypeIsInterface
                         || trimmed.StartsWith("public ", StringComparison.Ordinal)
                         || trimmed.StartsWith("internal ", StringComparison.Ordinal)
                         || trimmed.StartsWith("private ", StringComparison.Ordinal)
                         || trimmed.StartsWith("protected ", StringComparison.Ordinal)))
            {
                var methodMatch = currentTypeIsInterface && !(trimmed.StartsWith("public ", StringComparison.Ordinal)
                    || trimmed.StartsWith("internal ", StringComparison.Ordinal)
                    || trimmed.StartsWith("private ", StringComparison.Ordinal)
                    || trimmed.StartsWith("protected ", StringComparison.Ordinal))
                    ? CSharpInterfaceMethodPattern.Match(line)
                    : CSharpMethodPattern.Match(line);
                if (methodMatch.Success)
                {
                    var name = methodMatch.Groups["name"].Value;
                    if (!LanguageKeywords.Contains(name) && !string.Equals(name, currentType, StringComparison.Ordinal))
                    {
                        var endLine = EstimateBlockEndLine(lines, i, maxScan: 80);
                        declarations.Add(new CodeSymbolDeclaration(
                            name,
                            $"{currentType}.{name}",
                            "method",
                            i + 1,
                            endLine,
                            ClipLine(trimmed, 180),
                            ExtractSnippet(lines, i, endLine),
                            []));
                        declaredNames.Add(name);
                    }
                }
            }

            braceDepth += CountBraceDelta(line);
            if (currentType is not null && braceDepth <= currentTypeBraceDepth && line.Contains('}'))
            {
                currentType = null;
                currentTypeIsInterface = false;
                currentTypeBraceDepth = -1;
            }

            CollectCodeReferences(line, declaredNames, references);
        }
    }

    private static bool ContainsTypeKeyword(string trimmed)
        => trimmed.Contains("class ", StringComparison.Ordinal)
           || trimmed.Contains("interface ", StringComparison.Ordinal)
           || trimmed.Contains("record ", StringComparison.Ordinal)
           || trimmed.Contains("struct ", StringComparison.Ordinal)
           || trimmed.Contains("enum ", StringComparison.Ordinal);

    private static void ParsePython(
        string content,
        List<CodeSymbolDeclaration> declarations,
        HashSet<string> references)
    {
        var lines = SplitLines(content);
        var declaredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var classStack = new Stack<(string Name, int Indent)>();

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed[0] == '#') continue;

            var indent = CountIndent(line);
            while (classStack.Count > 0 && indent <= classStack.Peek().Indent)
                classStack.Pop();

            if (trimmed.StartsWith("class ", StringComparison.Ordinal))
            {
                var classMatch = PythonClassPattern.Match(line);
                if (classMatch.Success)
                {
                    var name = classMatch.Groups["name"].Value;
                    var bases = ParseBaseList(classMatch.Groups["bases"].Value);
                    var endLine = EstimatePythonBlockEndLine(lines, i, indent, maxScan: 140);
                    var qualified = classStack.Count > 0 ? $"{classStack.Peek().Name}.{name}" : name;
                    declarations.Add(new CodeSymbolDeclaration(
                        name,
                        qualified,
                        "class",
                        i + 1,
                        endLine,
                        ClipLine(trimmed, 180),
                        ExtractSnippet(lines, i, endLine),
                        bases));
                    declaredNames.Add(name);
                    foreach (var b in bases) references.Add(b);
                    classStack.Push((name, indent));
                    continue;
                }
            }

            if (trimmed.StartsWith("def ", StringComparison.Ordinal) || trimmed.StartsWith("async def ", StringComparison.Ordinal))
            {
                var defMatch = PythonDefPattern.Match(line);
                if (defMatch.Success)
                {
                    var name = defMatch.Groups["name"].Value;
                    if (!(name.StartsWith("__", StringComparison.Ordinal) && name.EndsWith("__", StringComparison.Ordinal)
                          && name is not "__init__" and not "__call__"))
                    {
                        var endLine = EstimatePythonBlockEndLine(lines, i, indent, maxScan: 90);
                        var qualified = classStack.Count > 0 ? $"{classStack.Peek().Name}.{name}" : name;
                        declarations.Add(new CodeSymbolDeclaration(
                            name,
                            qualified,
                            classStack.Count > 0 ? "method" : "function",
                            i + 1,
                            endLine,
                            ClipLine(trimmed, 180),
                            ExtractSnippet(lines, i, endLine),
                            []));
                        declaredNames.Add(name);
                    }
                    continue;
                }
            }

            if (trimmed.StartsWith("from ", StringComparison.Ordinal) || trimmed.StartsWith("import ", StringComparison.Ordinal))
            {
                var importMatch = PythonImportPattern.Match(line);
                if (importMatch.Success)
                {
                    AddImportIdentifiers(importMatch.Groups["mod"].Value, references);
                    AddImportIdentifiers(importMatch.Groups["names"].Value, references);
                    AddImportIdentifiers(importMatch.Groups["mods"].Value, references);
                }
            }

            CollectCodeReferences(line, declaredNames, references);
        }
    }

    private static void ParseTsJs(
        string content,
        List<CodeSymbolDeclaration> declarations,
        HashSet<string> references)
    {
        var lines = SplitLines(content);
        var declaredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("*", StringComparison.Ordinal))
                continue;

            if (ContainsTypeKeyword(trimmed) || trimmed.Contains("type ", StringComparison.Ordinal))
            {
                var typeMatch = TsJsTypePattern.Match(line);
                if (typeMatch.Success)
                {
                    var name = typeMatch.Groups["name"].Value;
                    var kind = typeMatch.Groups["kind"].Value;
                    var bases = ParseBaseList(typeMatch.Groups["bases"].Value);
                    var endLine = EstimateBlockEndLine(lines, i, maxScan: 100);
                    declarations.Add(new CodeSymbolDeclaration(
                        name, name, kind, i + 1, endLine, ClipLine(trimmed, 180), ExtractSnippet(lines, i, endLine), bases));
                    declaredNames.Add(name);
                    foreach (var b in bases) references.Add(b);
                }
            }
            else if (trimmed.Contains("function ", StringComparison.Ordinal))
            {
                var fnMatch = TsJsFunctionPattern.Match(line);
                if (fnMatch.Success)
                {
                    var name = fnMatch.Groups["name"].Value;
                    var endLine = EstimateBlockEndLine(lines, i, maxScan: 80);
                    declarations.Add(new CodeSymbolDeclaration(
                        name, name, "function", i + 1, endLine, ClipLine(trimmed, 180), ExtractSnippet(lines, i, endLine), []));
                    declaredNames.Add(name);
                }
            }

            CollectCodeReferences(line, declaredNames, references);
        }
    }

    private static void ParseRazor(
        string relativePath,
        string content,
        List<CodeSymbolDeclaration> declarations,
        HashSet<string> references)
    {
        var lines = SplitLines(content);
        var componentName = Path.GetFileNameWithoutExtension(relativePath);
        var bases = new List<string>();
        var declaredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { componentName };

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Contains('@'))
            {
                var dirMatch = RazorDirectivePattern.Match(line);
                if (dirMatch.Success)
                {
                    var typeName = StripGeneric(dirMatch.Groups["type"].Value);
                    if (!string.IsNullOrWhiteSpace(typeName))
                    {
                        if (dirMatch.Groups["kind"].Value is "inherits" or "implements")
                            bases.Add(typeName);
                        references.Add(typeName);
                    }
                }
            }
            CollectCodeReferences(line, declaredNames, references);
        }

        declarations.Add(new CodeSymbolDeclaration(
            componentName,
            componentName,
            "razor-component",
            1,
            Math.Min(lines.Length, 40),
            $"@component {componentName}",
            ExtractSnippet(lines, 0, Math.Min(lines.Length, MaxSnippetLines)),
            bases));
    }

    private static CodingSymbolGraphSnapshot BuildSnapshot(
        string workspaceRoot,
        IReadOnlyList<CachedCodeFile> files,
        IReadOnlyList<CodeInventoryFile> allInventoryFiles)
    {
        var declByName = new Dictionary<string, List<(CachedCodeFile, CodeSymbolDeclaration)>>(StringComparer.OrdinalIgnoreCase);
        var refsBySymbol = new Dictionary<string, List<CachedCodeFile>>(StringComparer.OrdinalIgnoreCase);
        var implByBase = new Dictionary<string, List<(CachedCodeFile, CodeSymbolDeclaration)>>(StringComparer.OrdinalIgnoreCase);
        var projectDeps = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var projectDependentsBuilder = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var filesByRel = new Dictionary<string, CachedCodeFile>(files.Count, PathComparer);
        var csprojDirs = new List<(string DirPrefix, string ProjectName)>();

        foreach (var file in files)
        {
            filesByRel[file.RelativePath] = file;
            if (file.Language == "csproj" && !string.IsNullOrWhiteSpace(file.ProjectName))
            {
                projectDeps[file.ProjectName] = file.ProjectReferences;
                foreach (var dep in file.ProjectReferences)
                {
                    if (!projectDependentsBuilder.TryGetValue(dep, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        projectDependentsBuilder[dep] = set;
                    }
                    set.Add(file.ProjectName);
                }
                var slash = file.RelativePath.LastIndexOf('/');
                var dirPrefix = slash >= 0 ? file.RelativePath[..(slash + 1)] : string.Empty;
                csprojDirs.Add((dirPrefix, file.ProjectName));
            }
        }

        csprojDirs.Sort(static (a, b) => b.DirPrefix.Length.CompareTo(a.DirPrefix.Length));

        var enrichedFiles = new List<CachedCodeFile>(files.Count);
        foreach (var rawFile in files)
        {
            var file = rawFile;
            if (file.ProjectName is null && file.Language is "csharp" or "razor" && csprojDirs.Count > 0)
            {
                foreach (var (dirPrefix, projName) in csprojDirs)
                {
                    if (dirPrefix.Length == 0 || file.RelativePath.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        file = file with { ProjectName = projName };
                        filesByRel[file.RelativePath] = file;
                        break;
                    }
                }
            }
            enrichedFiles.Add(file);

            foreach (var decl in file.Declarations)
            {
                AddMulti(declByName, decl.Name, (file, decl));
                if (!string.Equals(decl.QualifiedName, decl.Name, StringComparison.OrdinalIgnoreCase))
                    AddMulti(declByName, decl.QualifiedName, (file, decl));

                foreach (var baseType in decl.BaseTypes)
                    AddMulti(implByBase, baseType, (file, decl));
            }

            foreach (var sym in file.ReferencedSymbols)
                AddMulti(refsBySymbol, sym, file);
        }

        var projectDependents = projectDependentsBuilder.ToDictionary(
            static kv => kv.Key,
            static kv => (IReadOnlyList<string>)kv.Value.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase).ToArray(),
            StringComparer.OrdinalIgnoreCase);

        return new CodingSymbolGraphSnapshot(
            workspaceRoot,
            enrichedFiles,
            declByName,
            refsBySymbol,
            implByBase,
            projectDeps,
            projectDependents,
            filesByRel,
            allInventoryFiles);
    }

    private static void AddMulti<T>(Dictionary<string, List<T>> dict, string key, T value)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        if (!dict.TryGetValue(key, out var list))
        {
            list = [];
            dict[key] = list;
        }
        list.Add(value);
    }

    private static void CollectCodeReferences(string line, HashSet<string> declaredNames, HashSet<string> references)
    {
        if (references.Count >= MaxReferencedSymbolsPerFile) return;
        foreach (Match m in IdentifierPattern.Matches(line))
        {
            var id = m.Value;
            if (declaredNames.Contains(id) || LanguageKeywords.Contains(id)) continue;
            if (!IsDistinctiveSymbolToken(id)) continue;
            references.Add(id);
            if (references.Count >= MaxReferencedSymbolsPerFile) return;
        }
    }

    internal static bool IsDistinctiveSymbolToken(string token)
    {
        if (token.Length < 4 || LanguageKeywords.Contains(token)) return false;
        if (token.Contains('_')) return true;
        var hasUpper = false;
        var hasLower = false;
        var innerUpper = false;
        for (var i = 0; i < token.Length; i++)
        {
            var c = token[i];
            if (char.IsUpper(c))
            {
                hasUpper = true;
                if (i > 0) innerUpper = true;
            }
            else if (char.IsLower(c))
            {
                hasLower = true;
            }
        }
        return hasUpper && hasLower && (innerUpper || (token.Length >= 5 && char.IsUpper(token[0])));
    }

    private static void AddImportIdentifiers(string raw, HashSet<string> references)
    {
        if (string.IsNullOrWhiteSpace(raw) || references.Count >= MaxReferencedSymbolsPerFile) return;
        foreach (var part in raw.Split([',', ' ', '\t', '.'], StringSplitOptions.RemoveEmptyEntries))
        {
            var clean = part.Trim();
            if (clean.Length >= 3 && !LanguageKeywords.Contains(clean) && clean != "as")
                references.Add(clean);
        }
    }

    private static IReadOnlyList<string> ParseBaseList(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var list = new List<string>(4);
        var depth = 0;
        var start = 0;
        for (var i = 0; i <= raw.Length; i++)
        {
            var c = i < raw.Length ? raw[i] : ',';
            if (c is '<' or '(' or '[') depth++;
            else if (c is '>' or ')' or ']') depth = Math.Max(0, depth - 1);
            else if (c == ',' && depth == 0)
            {
                var segment = StripGeneric(raw[start..i]);
                if (segment.Length >= 2 && !LanguageKeywords.Contains(segment))
                    list.Add(segment);
                start = i + 1;
            }
        }
        return list;
    }

    private static string StripGeneric(string raw)
    {
        var s = raw.Trim();
        var angle = s.IndexOf('<');
        if (angle >= 0) s = s[..angle];
        var paren = s.IndexOf('(');
        if (paren >= 0) s = s[..paren];
        var dot = s.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < s.Length) s = s[(dot + 1)..];
        return s.Trim();
    }

    private static string[] SplitLines(string content)
        => content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

    private static int CountBraceDelta(string line)
    {
        var delta = 0;
        var inString = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"' && (i == 0 || line[i - 1] != '\\')) inString = !inString;
            if (inString) continue;
            if (c == '{') delta++;
            else if (c == '}') delta--;
        }
        return delta;
    }

    private static int EstimateBlockEndLine(string[] lines, int startIdx, int maxScan)
    {
        var depth = 0;
        var sawOpen = false;
        var limit = Math.Min(lines.Length, startIdx + maxScan);
        for (var i = startIdx; i < limit; i++)
        {
            var line = lines[i];
            if (line.Contains('{')) sawOpen = true;
            depth += CountBraceDelta(line);
            if (sawOpen && depth <= 0) return i + 1;
            if (!sawOpen && i == startIdx && line.TrimEnd().EndsWith(';')) return i + 1;
        }
        return Math.Min(lines.Length, startIdx + 12);
    }

    private static int CountIndent(string line)
    {
        var count = 0;
        foreach (var c in line)
        {
            if (c == ' ') count++;
            else if (c == '\t') count += 4;
            else break;
        }
        return count;
    }

    private static int EstimatePythonBlockEndLine(string[] lines, int startIdx, int baseIndent, int maxScan)
    {
        var limit = Math.Min(lines.Length, startIdx + maxScan);
        var lastNonEmpty = startIdx + 1;
        for (var i = startIdx + 1; i < limit; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed[0] == '#') continue;
            if (CountIndent(lines[i]) <= baseIndent) return lastNonEmpty;
            lastNonEmpty = i + 1;
        }
        return lastNonEmpty;
    }

    private static string ExtractSnippet(string[] lines, int startIdx, int endLine)
    {
        var sb = new StringBuilder(256);
        var maxIdx = Math.Min(Math.Min(lines.Length, endLine), startIdx + MaxSnippetLines);
        for (var i = startIdx; i < maxIdx; i++)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(lines[i].TrimEnd());
            if (sb.Length >= MaxSnippetChars)
                return sb.ToString(0, MaxSnippetChars).TrimEnd() + " ...";
        }
        return sb.ToString();
    }

    private static string ClipLine(string text, int maxChars)
        => text.Length <= maxChars ? text : text[..maxChars].TrimEnd() + " ...";

    internal static bool IsTestFilePath(string relativePath)
    {
        var norm = relativePath.Replace('\\', '/');
        var fileName = Path.GetFileNameWithoutExtension(norm);
        return norm.Contains("/Tests/", StringComparison.OrdinalIgnoreCase)
               || norm.Contains(".Tests/", StringComparison.OrdinalIgnoreCase)
               || norm.Contains("/test/", StringComparison.OrdinalIgnoreCase)
               || norm.StartsWith("tests/", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith("Tests", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith("Test", StringComparison.OrdinalIgnoreCase)
               || fileName.StartsWith("test_", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith("_test", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".test", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".spec", StringComparison.OrdinalIgnoreCase);
    }

    private static CodingSymbolGraphSnapshot EmptySnapshot(string workspaceRoot) => new(
        workspaceRoot,
        [],
        new Dictionary<string, List<(CachedCodeFile, CodeSymbolDeclaration)>>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, List<CachedCodeFile>>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, List<(CachedCodeFile, CodeSymbolDeclaration)>>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, CachedCodeFile>(PathComparer),
        []);
}

/// <summary>
/// Phase 1 zero-LLM retrieval lane over <see cref="CodingSymbolGraphCache"/>.
/// Resolves concrete code symbol and file-path anchors to their live definitions plus 1-hop graph
/// neighbors (interfaces/bases, implementations, direct callers, matching test files, and project references),
/// scored via <see cref="KnowledgePathScoring"/> so hub files are downranked.
/// </summary>
public sealed class CodingSymbolGraphContextLane(
    string workspaceRoot,
    CodingSymbolGraphCache cache,
    CodingContextEngineOptions options,
    Func<string, bool>? isReviewed = null,
    Func<string, bool>? isExcluded = null) : IContextRetrievalLane
{
    private static readonly Regex ExplicitCodePathPattern = new(
        @"(?:^|[\s(\[""'`])(?<path>[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)+\.(?:cs|csproj|py|ts|tsx|js|jsx|razor))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex BacktickSymbolPattern = new(
        @"`(?<sym>[A-Za-z_][A-Za-z0-9_.()]{2,96})`",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex QualifiedMemberPattern = new(
        @"\b(?<owner>[A-Za-z_][A-Za-z0-9_]{2,48})(?:\([^)]*\))?\.(?<member>[A-Za-z_][A-Za-z0-9_]{2,48})\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex FileNameOnlyPattern = new(
        @"\b(?<name>[A-Za-z0-9_-]{3,64})\.(?:cs|csproj|py|ts|tsx|js|jsx|razor)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public string Name => CodingContextLaneNames.SymbolGraph;
    public int Phase => 1;
    public int Order => 5;

    public async Task CollectAsync(ContextLaneExecutionContext context, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return;

        var cleanQuery = ContextQueryAnalyzer.StripSyntheticAnnotations(context.Request.Query);
        var anchors = ContextQueryAnalyzer.ExtractStrictAnchors(cleanQuery);

        var explicitPaths = new List<string>();
        foreach (Match m in ExplicitCodePathPattern.Matches(cleanQuery))
        {
            var rel = m.Groups["path"].Value.Replace('\\', '/').TrimStart('/');
            if (!explicitPaths.Contains(rel, StringComparer.OrdinalIgnoreCase))
                explicitPaths.Add(rel);
        }

        var symbolQueries = ExtractSymbolAnchors(cleanQuery, anchors);
        if (explicitPaths.Count == 0 && symbolQueries.Count == 0)
            return;

        var graph = cache.QueryGraph(
            workspaceRoot,
            symbolQueries,
            explicitPaths,
            options.MaxCodeFiles,
            options.MaxCodeFileBytes,
            ct);
        if (graph.Files.Count == 0)
            return;

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var workspaceId = CodingWorkspaceScopeId.ForWorkspace(workspaceRoot);
        var candidates = new List<(CachedCodeFile File, CodeSymbolDeclaration? Decl, double Score, string MatchedKey)>();
        var seenKey = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Direct symbol declaration matches.
        foreach (var sym in symbolQueries)
        {
            ct.ThrowIfCancellationRequested();
            if (!graph.DeclarationsByName.TryGetValue(sym, out var matches))
                continue;

            foreach (var (file, decl) in matches)
            {
                if (isReviewed?.Invoke(file.RelativePath) == true) continue;
                var key = $"{file.RelativePath}#{decl.QualifiedName}@{decl.StartLine}";
                if (!seenKey.Add(key)) continue;

                var isQualifiedExact = string.Equals(decl.QualifiedName, sym, StringComparison.OrdinalIgnoreCase);
                var inExplicitFile = explicitPaths.Any(p => string.Equals(p, file.RelativePath, StringComparison.OrdinalIgnoreCase));
                var score = 0.78
                    + (isQualifiedExact ? 0.08 : 0.0)
                    + (inExplicitFile ? 0.10 : 0.0)
                    + (file.IsTestFile ? -0.10 : 0.04)
                    + (decl.Kind is "class" or "interface" or "record" or "struct" or "razor-component" ? 0.04 : 0.0);
                candidates.Add((file, decl, Math.Clamp(score, 0.45, 0.96), sym));
            }
        }

        // 2. Explicit relative code file paths that weren't already covered by a declaration hit.
        foreach (var rel in explicitPaths)
        {
            if (isReviewed?.Invoke(rel) == true) continue;
            if (!graph.FilesByRelativePath.TryGetValue(rel, out var file)) continue;
            if (candidates.Any(c => string.Equals(c.File.RelativePath, file.RelativePath, StringComparison.OrdinalIgnoreCase)))
                continue;

            var primaryDecl = file.Declarations.FirstOrDefault(static d => d.Kind is "class" or "interface" or "record" or "struct" or "razor-component")
                              ?? file.Declarations.FirstOrDefault();
            candidates.Add((file, primaryDecl, 0.88, rel));
        }

        if (candidates.Count == 0)
            return;

        var admitted = 0;
        foreach (var hit in candidates
                     .OrderByDescending(static c => c.Score)
                     .ThenBy(static c => c.File.IsTestFile)
                     .ThenBy(static c => c.File.RelativePath, StringComparer.Ordinal)
                     .Take(10))
        {
            ct.ThrowIfCancellationRequested();
            if (!await PromptEvidence.MayNameAsync(root, hit.File.RelativePath, ct).ConfigureAwait(false))
                continue;

            // Live SHA-256 verification on the matched file so same-size, same-mtime edits are never stale.
            var liveFile = cache.GetOrRefreshFileVerified(hit.File.FullPath, hit.File.RelativePath, options.MaxCodeFileBytes);
            if (liveFile is null)
                continue;
            if (liveFile.ProjectName is null && hit.File.ProjectName is not null)
                liveFile = liveFile with { ProjectName = hit.File.ProjectName };

            var liveDecl = hit.Decl is null
                ? liveFile.Declarations.FirstOrDefault()
                : liveFile.Declarations.FirstOrDefault(d => string.Equals(d.QualifiedName, hit.Decl.QualifiedName, StringComparison.OrdinalIgnoreCase))
                  ?? liveFile.Declarations.FirstOrDefault(d => string.Equals(d.Name, hit.Decl.Name, StringComparison.OrdinalIgnoreCase));
            // If the matched symbol was deleted on disk, do not emit a stale fallback card.
            if (hit.Decl is not null && liveDecl is null)
                continue;

            var text = await BuildSymbolGraphCardAsync(root, cache, options.MaxCodeFileBytes, graph, liveFile, liveDecl, isExcluded, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text) || PromptEvidence.ContainsCredential(text))
                continue;

            if (anchors.HasQuotedOnlyAnchors && !ContextQueryAnalyzer.MatchesAnyQuotedPhrase(text, anchors.QuotedPhrases))
                continue;

            var symbolLabel = liveDecl?.QualifiedName ?? Path.GetFileNameWithoutExtension(liveFile.RelativePath);
            var lineRange = liveDecl is not null ? $"#L{liveDecl.StartLine}-{liveDecl.EndLine}" : string.Empty;
            var itemId = $"sym:{liveFile.RelativePath}{lineRange}:{symbolLabel}";
            var sourceId = $"sym-src:{liveFile.RelativePath}{lineRange}:{symbolLabel}";
            var observedAt = new DateTimeOffset(liveFile.LastWriteUtc, TimeSpan.Zero);

            context.Sources.Add(new ContextSource
            {
                Id = sourceId,
                Kind = "code-symbol",
                Title = $"{symbolLabel} ({liveFile.RelativePath}{lineRange})",
                AccountId = workspaceId,
                RecordId = liveFile.RelativePath,
                Uri = liveFile.FullPath,
                ObservedAt = observedAt,
                SourceVersion = liveFile.Sha256,
                Excerpt = liveDecl?.Signature ?? $"Symbol graph for {liveFile.RelativePath}"
            });

            var tags = new List<string>
            {
                ContextPackTrimmer.GroupTagPrefix + "symbol:" + liveFile.RelativePath,
                ContextPackTrimmer.LaneTagPrefix + "symbol-graph"
            };
            if (anchors.QuotedPhrases.Count > 0 && ContextQueryAnalyzer.MatchesAnyQuotedPhrase(text, anchors.QuotedPhrases))
                tags.Add("exact-phrase-match");

            context.Items.Add(new ContextItem
            {
                Id = itemId,
                Kind = "coding-symbol-graph",
                Text = text,
                Relevance = hit.Score,
                Confidence = 0.91,
                ObservedAt = observedAt,
                SourceIds = [sourceId],
                Tags = tags
            });

            if (++admitted == 4) break;
        }
    }

    private static async Task<string> BuildSymbolGraphCardAsync(
        string root,
        CodingSymbolGraphCache cache,
        long maxCodeFileBytes,
        CodingSymbolGraphSnapshot graph,
        CachedCodeFile file,
        CodeSymbolDeclaration? decl,
        Func<string, bool>? isExcluded,
        CancellationToken ct)
    {
        var sb = new StringBuilder(512);
        var label = decl is not null
            ? $"{decl.Kind} {decl.QualifiedName} ({file.RelativePath}:L{decl.StartLine}-{decl.EndLine})"
            : $"{file.RelativePath} ({file.Language})";
        sb.Append("[Symbol graph: ").Append(label).Append(']');

        if (!string.IsNullOrWhiteSpace(file.ProjectName))
            sb.Append(" [Project: ").Append(file.ProjectName).Append(']');

        if (decl is not null && !string.IsNullOrWhiteSpace(decl.Snippet))
        {
            sb.Append('\n').Append(decl.Snippet);
        }
        else if (file.Declarations.Count > 0)
        {
            var topDecls = string.Join(", ", file.Declarations.Take(6).Select(static d => $"{d.QualifiedName} (L{d.StartLine})"));
            sb.Append("\nDeclarations: ").Append(topDecls);
        }

        var symbolKey = decl?.Name ?? Path.GetFileNameWithoutExtension(file.RelativePath);
        var ownerSymbolKey = decl is not null && decl.QualifiedName.Contains('.')
            ? decl.QualifiedName[..decl.QualifiedName.IndexOf('.')]
            : symbolKey;

        // 1-hop: base types & interfaces (live SHA-verified on disk).
        if (decl is { BaseTypes.Count: > 0 })
        {
            var resolvedBases = new List<string>(decl.BaseTypes.Count);
            foreach (var baseType in decl.BaseTypes.Take(4))
            {
                if (graph.DeclarationsByName.TryGetValue(baseType, out var baseHits))
                {
                    var target = baseHits.FirstOrDefault(h => !string.Equals(h.File.RelativePath, file.RelativePath, StringComparison.OrdinalIgnoreCase));
                    if (target.File is not null
                        && isExcluded?.Invoke(target.File.RelativePath) != true
                        && await PromptEvidence.MayNameAsync(root, target.File.RelativePath, ct).ConfigureAwait(false))
                    {
                        var liveTarget = cache.GetOrRefreshFileVerified(target.File.FullPath, target.File.RelativePath, maxCodeFileBytes);
                        var liveBaseDecl = liveTarget?.Declarations.FirstOrDefault(d => string.Equals(d.Name, baseType, StringComparison.OrdinalIgnoreCase));
                        if (liveBaseDecl is not null)
                        {
                            resolvedBases.Add($"{baseType} ({target.File.RelativePath}:L{liveBaseDecl.StartLine})");
                            continue;
                        }
                    }
                }
                resolvedBases.Add(baseType);
            }
            if (resolvedBases.Count > 0)
                sb.Append("\nBase/Interfaces: ").Append(string.Join(", ", resolvedBases));
        }

        // 1-hop: direct implementations / subclasses (live SHA-verified on disk).
        if (graph.ImplementersByBaseType.TryGetValue(symbolKey, out var implHits) && implHits.Count > 0)
        {
            var scoredImpls = new List<(string Label, double Score)>();
            foreach (var (implFile, implDecl) in implHits.Take(6))
            {
                if (string.Equals(implFile.RelativePath, file.RelativePath, StringComparison.OrdinalIgnoreCase)) continue;
                if (isExcluded?.Invoke(implFile.RelativePath) == true) continue;
                if (!await PromptEvidence.MayNameAsync(root, implFile.RelativePath, ct).ConfigureAwait(false)) continue;
                var liveImplFile = cache.GetOrRefreshFileVerified(implFile.FullPath, implFile.RelativePath, maxCodeFileBytes);
                var liveImplDecl = liveImplFile?.Declarations.FirstOrDefault(d =>
                    string.Equals(d.Name, implDecl.Name, StringComparison.OrdinalIgnoreCase)
                    && d.BaseTypes.Any(b => string.Equals(b, symbolKey, StringComparison.OrdinalIgnoreCase)));
                if (liveImplDecl is null) continue;
                var degree = graph.ReferencersBySymbol.TryGetValue(liveImplDecl.Name, out var refs) ? refs.Count : 1;
                var pathScore = KnowledgePathScoring.ScoreHop(
                    new KnowledgePathHopEvidence(KnowledgeRelationType.Other, "implemented-by", MentionCount: 1, Strength: 0.88, HasSourceEvidence: true))
                    * KnowledgePathScoring.TransitPenalty(degree);
                scoredImpls.Add(($"{liveImplDecl.Name} ({implFile.RelativePath}:L{liveImplDecl.StartLine})", pathScore));
            }
            if (scoredImpls.Count > 0)
            {
                sb.Append("\nImplementations: ").Append(string.Join(", ",
                    scoredImpls.OrderByDescending(static x => x.Score).Select(static x => x.Label).Distinct(StringComparer.Ordinal).Take(4)));
            }
        }

        // 1-hop: direct callers / referencers (non-test, live SHA-verified on disk), penalized by hub degree.
        var callerFiles = GatherReferencers(graph, file.RelativePath, symbolKey, ownerSymbolKey, wantTests: false);
        if (callerFiles.Count > 0)
        {
            var scoredCallers = new List<(string Path, double Score)>();
            foreach (var (refFile, directScore) in callerFiles.Take(8))
            {
                if (isExcluded?.Invoke(refFile.RelativePath) == true) continue;
                if (!await PromptEvidence.MayNameAsync(root, refFile.RelativePath, ct).ConfigureAwait(false)) continue;
                var liveRef = cache.GetOrRefreshFileVerified(refFile.FullPath, refFile.RelativePath, maxCodeFileBytes);
                if (liveRef is null || (!liveRef.ReferencedSymbols.Contains(symbolKey) && !liveRef.ReferencedSymbols.Contains(ownerSymbolKey)))
                    continue;
                var fileDegree = Math.Max(1, liveRef.ReferencedSymbols.Count / 12);
                var pathScore = KnowledgePathScoring.ScoreHop(
                    new KnowledgePathHopEvidence(KnowledgeRelationType.Other, "referenced-by", MentionCount: 1, Strength: directScore, HasSourceEvidence: true))
                    * KnowledgePathScoring.TransitPenalty(fileDegree);
                scoredCallers.Add((liveRef.RelativePath, pathScore));
            }
            if (scoredCallers.Count > 0)
            {
                sb.Append("\nReferenced by: ").Append(string.Join(", ",
                    scoredCallers.OrderByDescending(static x => x.Score).Select(static x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase).Take(4)));
            }
        }

        // 1-hop: matching test files (name pairing across full inventory + referencing tests).
        var testFiles = await FindMatchingTestFilesAsync(root, graph, file, symbolKey, ownerSymbolKey, isExcluded, ct).ConfigureAwait(false);
        if (testFiles.Count > 0)
            sb.Append("\nTests: ").Append(string.Join(", ", testFiles.Take(3)));

        // 1-hop: project reference graph (for .csproj / C#).
        if (!string.IsNullOrWhiteSpace(file.ProjectName))
        {
            if (graph.ProjectDepsByProject.TryGetValue(file.ProjectName, out var deps) && deps.Count > 0)
                sb.Append("\nProject depends on: ").Append(string.Join(", ", deps.Take(5)));
            if (graph.ProjectDependentsByProject.TryGetValue(file.ProjectName, out var dependents) && dependents.Count > 0)
                sb.Append("\nReferenced by projects: ").Append(string.Join(", ", dependents.Take(5)));
        }

        return sb.ToString();
    }

    private static List<(CachedCodeFile File, double DirectScore)> GatherReferencers(
        CodingSymbolGraphSnapshot graph,
        string sourceRelPath,
        string symbolKey,
        string ownerSymbolKey,
        bool wantTests)
    {
        var byPath = new Dictionary<string, (CachedCodeFile File, double Score)>(StringComparer.OrdinalIgnoreCase);

        void AddForKey(string key, double baseScore)
        {
            if (!graph.ReferencersBySymbol.TryGetValue(key, out var list)) return;
            foreach (var f in list)
            {
                if (f.IsTestFile != wantTests) continue;
                if (string.Equals(f.RelativePath, sourceRelPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (!byPath.TryGetValue(f.RelativePath, out var existing) || baseScore > existing.Score)
                    byPath[f.RelativePath] = (f, baseScore);
            }
        }

        AddForKey(symbolKey, 0.84);
        if (!string.Equals(ownerSymbolKey, symbolKey, StringComparison.OrdinalIgnoreCase))
            AddForKey(ownerSymbolKey, 0.72);

        return byPath.Values.ToList();
    }

    private static async Task<List<string>> FindMatchingTestFilesAsync(
        string root,
        CodingSymbolGraphSnapshot graph,
        CachedCodeFile file,
        string symbolKey,
        string ownerSymbolKey,
        Func<string, bool>? isExcluded,
        CancellationToken ct)
    {
        if (file.IsTestFile) return [];
        var scored = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var stem = Path.GetFileNameWithoutExtension(file.RelativePath);

        // Name-based test pairing across the full workspace inventory (Foo.cs -> FooTests.cs, difflib.py -> test_difflib.py).
        foreach (var candidate in graph.AllInventoryFiles)
        {
            if (!candidate.IsTestFile) continue;
            if (isExcluded?.Invoke(candidate.RelativePath) == true) continue;
            var candStem = candidate.Stem;
            var exactPair = string.Equals(candStem, stem + "Tests", StringComparison.OrdinalIgnoreCase)
                || string.Equals(candStem, stem + "Test", StringComparison.OrdinalIgnoreCase)
                || string.Equals(candStem, "test_" + stem, StringComparison.OrdinalIgnoreCase)
                || string.Equals(candStem, stem + "_test", StringComparison.OrdinalIgnoreCase)
                || string.Equals(candStem, stem + ".test", StringComparison.OrdinalIgnoreCase)
                || string.Equals(candStem, stem + ".spec", StringComparison.OrdinalIgnoreCase)
                || string.Equals(candStem, symbolKey + "Tests", StringComparison.OrdinalIgnoreCase)
                || string.Equals(candStem, ownerSymbolKey + "Tests", StringComparison.OrdinalIgnoreCase);
            if (!exactPair) continue;

            if (await PromptEvidence.MayNameAsync(root, candidate.RelativePath, ct).ConfigureAwait(false))
                scored[candidate.RelativePath] = 0.95;
        }

        // Reference-based test pairing.
        foreach (var (testFile, directScore) in GatherReferencers(graph, file.RelativePath, symbolKey, ownerSymbolKey, wantTests: true))
        {
            if (scored.ContainsKey(testFile.RelativePath)) continue;
            if (isExcluded?.Invoke(testFile.RelativePath) == true) continue;
            if (!await PromptEvidence.MayNameAsync(root, testFile.RelativePath, ct).ConfigureAwait(false)) continue;
            var pathScore = KnowledgePathScoring.ScoreHop(
                new KnowledgePathHopEvidence(KnowledgeRelationType.Other, "tested-by", MentionCount: 1, Strength: directScore, HasSourceEvidence: true))
                * KnowledgePathScoring.TransitPenalty(Math.Max(1, testFile.ReferencedSymbols.Count / 16));
            scored[testFile.RelativePath] = pathScore;
        }

        return scored
            .OrderByDescending(static kv => kv.Value)
            .ThenBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(static kv => kv.Key)
            .ToList();
    }

    private static List<string> ExtractSymbolAnchors(string cleanQuery, ContextQueryAnchors anchors)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            var trimmed = raw.Trim().Trim('`', '"', '\'', '(', ')', '[', ']', ',', ';', ':');
            if (trimmed.EndsWith("()", StringComparison.Ordinal)) trimmed = trimmed[..^2];
            if (trimmed.Length < 4) return;
            if (seen.Add(trimmed)) results.Add(trimmed);
        }

        foreach (Match m in QualifiedMemberPattern.Matches(cleanQuery))
        {
            var owner = m.Groups["owner"].Value;
            var member = m.Groups["member"].Value;
            Add($"{owner}.{member}");
            if (CodingSymbolGraphCache.IsDistinctiveSymbolToken(owner)) Add(owner);
            if (CodingSymbolGraphCache.IsDistinctiveSymbolToken(member)) Add(member);
        }

        foreach (Match m in BacktickSymbolPattern.Matches(cleanQuery))
        {
            var sym = m.Groups["sym"].Value;
            var parenIdx = sym.IndexOf('(');
            if (parenIdx > 0) sym = sym[..parenIdx];
            if (sym.Contains('.'))
            {
                Add(sym);
                var parts = sym.Split('.', StringSplitOptions.RemoveEmptyEntries);
                foreach (var p in parts)
                {
                    if (CodingSymbolGraphCache.IsDistinctiveSymbolToken(p)) Add(p);
                }
            }
            else if (CodingSymbolGraphCache.IsDistinctiveSymbolToken(sym) || sym.Contains('_'))
            {
                Add(sym);
            }
        }

        foreach (Match m in FileNameOnlyPattern.Matches(cleanQuery))
            Add(m.Groups["name"].Value);

        foreach (var id in anchors.CodeIdentifiers)
        {
            if (id.Contains('/') || id.Contains('\\')) continue;
            if (CodingSymbolGraphCache.IsDistinctiveSymbolToken(id))
                Add(id);
        }

        foreach (var token in CodingMarkdownCache.Tokenize(cleanQuery))
        {
            if (token.Contains('/') || token.Contains('\\') || token.Contains('-')) continue;
            if (CodingSymbolGraphCache.IsDistinctiveSymbolToken(token))
                Add(token);
        }

        return results;
    }
}
