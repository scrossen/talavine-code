using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwarmCode.Hosting.Settings;
using SwarmCore.Coding.Crystals;
using SwarmCore.Coding.Procedures;
using SwarmCore.Missions;

namespace SwarmCode.Hosting.Crystals;

/// <summary>
/// File-backed store for compiled Markdown Crystals (<c>&lt;repo&gt;/.crystals/&lt;name&gt;.crystal.json</c>)
/// and procedural Crystal approvals (<c>&lt;SWARMCODE_HOME&gt;/crystal-approvals.json</c>).
/// Enforces atomic temp-file writes, per-file concurrency gates, strict reparse-point blocking,
/// bounded file reads (2 MiB), and Zero-Secret persistence checks.
/// </summary>
public sealed partial class FileMarkdownCrystalStore : IMarkdownCrystalStore
{
    public const long MaxCrystalFileBytes = 2L * 1024 * 1024; // 2 MiB
    private const int MaxDiscoveryScanFiles = 4000;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> FileGates = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions ApprovalsJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".crystals", ".vs", ".vscode", ".idea", ".swarmcode",
        "bin", "obj", "node_modules", "artifacts", "TestResults",
    };

    private static readonly string[] PriorityRootMarkdownFiles =
    [
        "MEMORY.md",
        "AGENTS.md",
        "STYLE_GUIDE.md",
        "README.md",
    ];

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidCrystalNameRegex();

    private readonly string _approvalsPath;
    private readonly Func<IReadOnlyList<string>>? _protectedPathsProvider;

    public FileMarkdownCrystalStore(SwarmCodeDataPaths paths, Func<IReadOnlyList<string>>? protectedPathsProvider = null)
        : this(paths.RootDirectory, protectedPathsProvider) { }

    public FileMarkdownCrystalStore(string dataRootDirectory, Func<IReadOnlyList<string>>? protectedPathsProvider = null)
    {
        if (string.IsNullOrWhiteSpace(dataRootDirectory))
            throw new ArgumentException("Data root directory is required.", nameof(dataRootDirectory));

        DataRootDirectory = Path.GetFullPath(dataRootDirectory);
        _approvalsPath = Path.Combine(DataRootDirectory, "crystal-approvals.json");
        _protectedPathsProvider = protectedPathsProvider;
    }

    public string DataRootDirectory { get; }
    public string ApprovalsFilePath => _approvalsPath;

    public event Action? Changed;

    public static string CrystalsDirectory(string repositoryRoot)
        => Path.Combine(Path.GetFullPath(repositoryRoot), ".crystals");

    public static string CrystalFilePath(string repositoryRoot, string name)
    {
        var normalized = NormalizeCrystalName(name);
        if (normalized is null)
            throw new ArgumentException($"Invalid crystal name '{name}'. Use lowercase letters, digits, hyphens, or underscores.", nameof(name));
        return Path.Combine(CrystalsDirectory(repositoryRoot), $"{normalized}.crystal.json");
    }

    public async Task<IReadOnlyList<MarkdownCrystalSummary>> ListAsync(string repositoryRoot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(repositoryRoot) || !Directory.Exists(repositoryRoot))
            return [];

        var crystalsDir = CrystalsDirectory(repositoryRoot);
        if (!Directory.Exists(crystalsDir) || CodingCrystalPathSecurity.IsExistingReparsePoint(crystalsDir))
            return [];

        var repoKey = NormalizeRepoKey(repositoryRoot);
        var approvalsDoc = await ReadApprovalsAsync(ct).ConfigureAwait(false);
        var protectedPaths = _protectedPathsProvider?.Invoke();

        string[] files;
        try { files = Directory.GetFiles(crystalsDir, "*.crystal.json"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }

        var summaries = new List<MarkdownCrystalSummary>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in files.OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var doc = await ReadCrystalFileAsync(file, ct).ConfigureAwait(false);
            if (doc is null || string.IsNullOrWhiteSpace(doc.Name))
                continue;

            // Skip untrusted/tampered .crystal.json files containing secrets so raw secret text never surfaces.
            if (MarkdownCrystalSecurity.TryFindSecret(doc, out _, out _))
                continue;

            if (!seenNames.Add(doc.Name))
                continue;

            var sha = MarkdownCrystalJson.ComputeContentSha256(doc);
            var isReadOnlyKnowledge = string.Equals(doc.Kind, MarkdownCrystalKinds.Knowledge, StringComparison.OrdinalIgnoreCase) && !doc.Writes;
            var approved = isReadOnlyKnowledge
                || approvalsDoc.Approvals.Any(a =>
                    string.Equals(a.RepositoryKey, repoKey, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(a.CrystalName, doc.Name, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(a.ContentSha256, sha, StringComparison.OrdinalIgnoreCase));

            var freshness = MarkdownCrystalRunner.CheckFreshness(doc, repositoryRoot, protectedPaths);
            var safeName = MarkdownCrystalSecurity.ScrubOutput(doc.Name);
            var safeDescription = MarkdownCrystalSecurity.ScrubOutput(doc.Description);

            summaries.Add(new MarkdownCrystalSummary(
                safeName,
                safeDescription,
                doc.Kind,
                doc.Source.File,
                doc.Writes,
                doc.Confirm,
                sha,
                doc.Source,
                approved,
                Freshness: freshness,
                SectionCount: doc.Data.Sections.Count,
                TableCount: doc.Data.Tables.Count,
                LinkCount: doc.Data.Links.Count,
                StepCount: doc.Steps.Count));
        }

        summaries.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return summaries;
    }

    public async Task<MarkdownCrystalDocument?> GetByNameAsync(string repositoryRoot, string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(repositoryRoot) || !Directory.Exists(repositoryRoot))
            return null;

        var normalized = NormalizeCrystalName(name);
        if (normalized is null)
            return null;

        var crystalsDir = CrystalsDirectory(repositoryRoot);
        if (!Directory.Exists(crystalsDir) || CodingCrystalPathSecurity.IsExistingReparsePoint(crystalsDir))
            return null;

        var directPath = Path.Combine(crystalsDir, $"{normalized}.crystal.json");
        var direct = await ReadCrystalFileAsync(directPath, ct).ConfigureAwait(false);
        return direct is not null && string.Equals(direct.Name, normalized, StringComparison.OrdinalIgnoreCase)
            ? direct
            : null;
    }

    public async Task<MarkdownCrystalDocument?> FindBySourceFileAsync(string repositoryRoot, string relativeMarkdownPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(repositoryRoot) || string.IsNullOrWhiteSpace(relativeMarkdownPath) || !Directory.Exists(repositoryRoot))
            return null;

        var crystalsDir = CrystalsDirectory(repositoryRoot);
        if (!Directory.Exists(crystalsDir) || CodingCrystalPathSecurity.IsExistingReparsePoint(crystalsDir))
            return null;

        var target = NormalizeRelativePath(relativeMarkdownPath);
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        string[] files;
        try { files = Directory.GetFiles(crystalsDir, "*.crystal.json"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        foreach (var file in files.OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var doc = await ReadCrystalFileAsync(file, ct).ConfigureAwait(false);
            if (doc is not null && string.Equals(NormalizeRelativePath(doc.Source.File), target, comparison))
                return doc;
        }

        return null;
    }

    public async Task<MarkdownCrystalDocument> SaveAsync(string repositoryRoot, MarkdownCrystalDocument document, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(document);
        if (string.IsNullOrWhiteSpace(repositoryRoot))
            throw new ArgumentException("Repository root is required.", nameof(repositoryRoot));
        if (!Directory.Exists(repositoryRoot))
            throw new DirectoryNotFoundException($"Repository root does not exist: '{repositoryRoot}'.");

        var normalizedName = NormalizeCrystalName(document.Name);
        if (normalizedName is null)
            throw new ArgumentException($"Invalid crystal name '{document.Name}'. Use lowercase letters, digits, hyphens, or underscores.", nameof(document));

        if (MarkdownCrystalSecurity.TryFindSecret(document, out var loc, out var reason))
            throw new InvalidOperationException($"Secret detected at {loc} ({reason}). Markdown Crystals must never persist credentials.");

        var normalizedDoc = string.Equals(document.Name, normalizedName, StringComparison.Ordinal)
            ? document
            : document with { Name = normalizedName };

        var crystalsDir = CrystalsDirectory(repositoryRoot);
        if (CodingCrystalPathSecurity.IsExistingReparsePoint(crystalsDir))
            throw new UnauthorizedAccessException($"Reparse point / symlink is not allowed at '{crystalsDir}'.");

        var crystalPath = Path.Combine(crystalsDir, $"{normalizedName}.crystal.json");
        var gate = FileGates.GetOrAdd(crystalPath, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (CodingCrystalPathSecurity.IsExistingReparsePoint(crystalsDir))
                throw new UnauthorizedAccessException($"Reparse point / symlink is not allowed at '{crystalsDir}'.");

            Directory.CreateDirectory(crystalsDir);

            if (CodingCrystalPathSecurity.IsExistingReparsePoint(crystalPath))
                throw new UnauthorizedAccessException($"Reparse point / symlink is not allowed at '{crystalPath}'.");
            if (IsPortableWorkflowCrystalFile(crystalPath))
                throw new InvalidOperationException($"Cannot save Doc / Knowledge Crystal '{normalizedName}' at '{crystalPath}' because a portable workflow Crystal (crystal/0.1) already exists at that path.");

            var json = MarkdownCrystalJson.Serialize(normalizedDoc, indented: true);
            if (Encoding.UTF8.GetByteCount(json) > MaxCrystalFileBytes)
                throw new InvalidOperationException($"Compiled Crystal '{normalizedName}' exceeds maximum allowed size of {MaxCrystalFileBytes} bytes.");

            await WriteAtomicTextAsync(crystalPath, json, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        Changed?.Invoke();
        return normalizedDoc;
    }

    public async Task<bool> DeleteAsync(string repositoryRoot, string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(repositoryRoot) || !Directory.Exists(repositoryRoot))
            return false;

        var normalized = NormalizeCrystalName(name);
        if (normalized is null)
            return false;

        var crystalsDir = CrystalsDirectory(repositoryRoot);
        if (!Directory.Exists(crystalsDir) || CodingCrystalPathSecurity.IsExistingReparsePoint(crystalsDir))
            return false;

        var crystalPath = Path.Combine(crystalsDir, $"{normalized}.crystal.json");
        var gate = FileGates.GetOrAdd(crystalPath, static _ => new SemaphoreSlim(1, 1));
        var deleted = false;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(crystalPath))
            {
                if (CodingCrystalPathSecurity.IsExistingReparsePoint(crystalPath))
                    throw new UnauthorizedAccessException($"Reparse point / symlink is not allowed at '{crystalPath}'.");
                if (IsPortableWorkflowCrystalFile(crystalPath))
                    return false;
                File.Delete(crystalPath);
                deleted = true;
            }
        }
        finally
        {
            gate.Release();
        }

        if (deleted)
            Changed?.Invoke();

        return deleted;
    }

    public Task<IReadOnlyList<string>> DiscoverMarkdownFilesAsync(string repositoryRoot, int maxResults = 200, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(repositoryRoot) || !Directory.Exists(repositoryRoot) || maxResults <= 0)
            return Task.FromResult<IReadOnlyList<string>>([]);

        var protectedPaths = _protectedPathsProvider?.Invoke();
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
        var candidates = new List<string>();
        var queue = new Queue<string>();
        queue.Enqueue(rootFull);

        while (queue.Count > 0 && candidates.Count < MaxDiscoveryScanFiles)
        {
            ct.ThrowIfCancellationRequested();
            var dir = queue.Dequeue();

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir).OrderBy(static f => f, StringComparer.OrdinalIgnoreCase); }
            catch (Exception) { continue; }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (candidates.Count >= MaxDiscoveryScanFiles) break;

                var ext = Path.GetExtension(file);
                if (!ext.Equals(".md", StringComparison.OrdinalIgnoreCase)
                    && !ext.Equals(".markdown", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (CodingCrystalPathSecurity.IsExistingReparsePoint(file))
                    continue;

                var rel = Path.GetRelativePath(rootFull, file).Replace('\\', '/');
                if (CodingCrystalPathSecurity.IsBlockedPath(rel, file, protectedPaths))
                    continue;

                candidates.Add(rel);
            }

            if (candidates.Count >= MaxDiscoveryScanFiles) break;

            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(dir).OrderBy(static d => d, StringComparer.OrdinalIgnoreCase); }
            catch (Exception) { continue; }

            foreach (var sub in subDirs)
            {
                var dirName = Path.GetFileName(sub);
                if (SkippedDirectories.Contains(dirName)) continue;
                if (CodingCrystalPathSecurity.IsExistingReparsePoint(sub)) continue;
                var relDir = Path.GetRelativePath(rootFull, sub).Replace('\\', '/');
                if (CodingCrystalPathSecurity.IsBlockedPath(relDir, sub, protectedPaths)) continue;
                queue.Enqueue(sub);
            }
        }

        IReadOnlyList<string> ordered = candidates
            .OrderBy(GetDiscoveryTier)
            .ThenBy(GetRootPriorityRank)
            .ThenBy(static p => p, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToArray();

        return Task.FromResult(ordered);
    }

    public async Task<bool> IsApprovedAsync(string repositoryRoot, string name, string contentSha256, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(repositoryRoot) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(contentSha256))
            return false;

        var repoKey = NormalizeRepoKey(repositoryRoot);
        var normalizedName = name.Trim().ToLowerInvariant();
        var normalizedSha = contentSha256.Trim().ToLowerInvariant();
        var doc = await ReadApprovalsAsync(ct).ConfigureAwait(false);
        return doc.Approvals.Any(a =>
            string.Equals(a.RepositoryKey, repoKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.CrystalName, normalizedName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.ContentSha256, normalizedSha, StringComparison.OrdinalIgnoreCase));
    }

    public async Task ApproveAsync(string repositoryRoot, string name, string contentSha256, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(repositoryRoot))
            throw new ArgumentException("Repository root is required.", nameof(repositoryRoot));
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Crystal name is required.", nameof(name));
        if (string.IsNullOrWhiteSpace(contentSha256))
            throw new ArgumentException("Content SHA-256 is required.", nameof(contentSha256));

        var repoKey = NormalizeRepoKey(repositoryRoot);
        var normalizedName = name.Trim().ToLowerInvariant();
        var normalizedSha = contentSha256.Trim().ToLowerInvariant();

        var gate = FileGates.GetOrAdd(_approvalsPath, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (CodingCrystalPathSecurity.IsExistingReparsePoint(_approvalsPath))
                throw new UnauthorizedAccessException($"Reparse point / symlink is not allowed at '{_approvalsPath}'.");
            if (File.Exists(_approvalsPath) && new FileInfo(_approvalsPath).Length > MaxCrystalFileBytes)
                throw new InvalidDataException($"Approvals file '{_approvalsPath}' exceeds maximum allowed size ({MaxCrystalFileBytes} bytes).");

            // Cross-process exclusive OS lock + atomic replacement via SettingsJsonFile.
            // Invalid or unreadable existing data fails closed (throws) so existing approvals are never wiped.
            SettingsJsonFile.Mutate(_approvalsPath, root =>
            {
                var doc = ParseApprovalsObjectStrict(root);
                doc.Approvals.RemoveAll(a =>
                    string.Equals(a.RepositoryKey, repoKey, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(a.CrystalName, normalizedName, StringComparison.OrdinalIgnoreCase));
                doc.Approvals.Add(new ApprovalEntry(repoKey, normalizedName, normalizedSha, DateTimeOffset.UtcNow));

                var serialized = JsonSerializer.SerializeToNode(doc.Approvals, ApprovalsJsonOptions);
                SettingsJsonFile.Set(root, "approvals", serialized);
                return true;
            });
        }
        finally
        {
            gate.Release();
        }

        Changed?.Invoke();
    }

    private static int GetDiscoveryTier(string relPath)
    {
        if (!relPath.Contains('/')) return 0;
        if (relPath.StartsWith("memory/", StringComparison.OrdinalIgnoreCase)) return 1;
        if (relPath.StartsWith("docs/", StringComparison.OrdinalIgnoreCase)) return 2;
        if (relPath.StartsWith("agent-recipes/", StringComparison.OrdinalIgnoreCase)) return 3;
        if (relPath.StartsWith("skills/", StringComparison.OrdinalIgnoreCase)) return 4;
        return 5;
    }

    private static int GetRootPriorityRank(string relPath)
    {
        if (relPath.Contains('/')) return 0;
        for (var i = 0; i < PriorityRootMarkdownFiles.Length; i++)
        {
            if (string.Equals(relPath, PriorityRootMarkdownFiles[i], StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return PriorityRootMarkdownFiles.Length;
    }

    private static string? NormalizeCrystalName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var trimmed = name.Trim().ToLowerInvariant();
        return ValidCrystalNameRegex().IsMatch(trimmed) ? trimmed : null;
    }

    private static string NormalizeRelativePath(string path)
        => path.Trim().Replace('\\', '/').TrimStart('.').TrimStart('/');

    private static string NormalizeRepoKey(string repositoryRoot)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(SandboxPathResolver.ResolvePhysicalPath(Path.GetFullPath(repositoryRoot)))
                .ToLowerInvariant();
        }
        catch (Exception)
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot)).ToLowerInvariant();
        }
    }

    private static string? ExpectedNameFromCrystalPath(string crystalPath)
    {
        var fileName = Path.GetFileName(crystalPath);
        const string suffix = ".crystal.json";
        if (string.IsNullOrEmpty(fileName)
            || !fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            || fileName.Length <= suffix.Length)
        {
            return null;
        }
        return NormalizeCrystalName(fileName[..^suffix.Length]);
    }

    private static bool IsPortableWorkflowCrystalFile(string crystalPath)
    {
        try
        {
            var info = new FileInfo(crystalPath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxCrystalFileBytes)
                return false;
            var json = File.ReadAllText(crystalPath, Encoding.UTF8);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("specVersion", out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private async Task<MarkdownCrystalDocument?> ReadCrystalFileAsync(string crystalPath, CancellationToken ct)
    {
        var expectedName = ExpectedNameFromCrystalPath(crystalPath);
        if (expectedName is null)
            return null;

        if (!File.Exists(crystalPath) || CodingCrystalPathSecurity.IsExistingReparsePoint(crystalPath))
            return null;

        var gate = FileGates.GetOrAdd(crystalPath, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(crystalPath) || CodingCrystalPathSecurity.IsExistingReparsePoint(crystalPath))
                return null;

            var info = new FileInfo(crystalPath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxCrystalFileBytes)
                return null;

            string json;
            await using (var stream = new FileStream(crystalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                json = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(json))
                return null;

            var fileLastWriteUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(crystalPath), TimeSpan.Zero);
            var doc = TryDeserializeCrystal(json, fileLastWriteUtc);
            if (doc is null || !string.Equals(expectedName, doc.Name, StringComparison.OrdinalIgnoreCase))
                return null;

            return doc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Deserializes both native C# v0.2 <see cref="MarkdownCrystalDocument"/> files and older Node v2 CLI
    /// <c>crystal: "0.2"</c> files that omit <c>sourceLastWriteUtc</c>, <c>compiledUtc</c>, top-level <c>kind</c>,
    /// or structured <c>data.tables</c> (using <c>data.tableKeys</c> instead).
    /// </summary>
    internal static MarkdownCrystalDocument? TryDeserializeCrystal(string json, DateTimeOffset fileLastWriteUtc)
    {
        try
        {
            using var probe = JsonDocument.Parse(json);
            if (probe.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            // Ignore portable procedure/workflow Crystals (crystal/0.1 etc.) that coexist in .crystals/.
            if (probe.RootElement.TryGetProperty("specVersion", out _))
                return null;
            if (!probe.RootElement.TryGetProperty("crystal", out var crystalProp)
                || crystalProp.ValueKind != JsonValueKind.String
                || !MarkdownCrystalKinds.IsSupportedSchemaVersion(crystalProp.GetString()))
            {
                return null;
            }
        }
        catch (JsonException)
        {
            return null;
        }

        try
        {
            var direct = MarkdownCrystalJson.Deserialize(json);
            if (direct is not null
                && !string.IsNullOrWhiteSpace(direct.Name)
                && direct.Source is not null
                && !string.IsNullOrWhiteSpace(direct.Source.File)
                && direct.Data is not null)
            {
                var fixedSource = direct.Source.SourceLastWriteUtc == default && direct.Source.CompiledUtc == default
                    ? direct.Source with { CompiledUtc = fileLastWriteUtc }
                    : direct.Source;

                var fixedData = new MarkdownCrystalData(
                    Title: direct.Data.Title ?? direct.Name,
                    SourceFile: direct.Data.SourceFile ?? fixedSource.File,
                    Sections: direct.Data.Sections ?? [],
                    Tables: direct.Data.Tables ?? [],
                    Links: direct.Data.Links ?? [],
                    JsonBlocks: direct.Data.JsonBlocks,
                    YamlBlocks: direct.Data.YamlBlocks);

                return direct with
                {
                    Source = fixedSource,
                    Data = fixedData,
                    Triggers = direct.Triggers ?? [],
                    Inputs = direct.Inputs ?? new Dictionary<string, MarkdownCrystalInputSpec>(StringComparer.Ordinal),
                    Checks = direct.Checks ?? [],
                    Steps = direct.Steps ?? [],
                };
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            // Fall through to compatibility parser for older Node v2 CLI crystal/0.2 documents.
        }

        try
        {
            return TryParseLegacyV02Crystal(json, fileLastWriteUtc);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static MarkdownCrystalDocument? TryParseLegacyV02Crystal(string json, DateTimeOffset fileLastWriteUtc)
    {
        JsonNode? rootNode;
        try { rootNode = JsonNode.Parse(json); }
        catch (JsonException) { return null; }

        if (rootNode is not JsonObject root || root.ContainsKey("specVersion"))
            return null;

        var version = GetString(root, "crystal");
        if (!MarkdownCrystalKinds.IsSupportedSchemaVersion(version))
            return null;

        var name = GetString(root, "name");
        var sourceObj = root["source"] as JsonObject;
        var sourceFile = sourceObj is not null ? GetString(sourceObj, "file") : null;
        var sourceSha = sourceObj is not null ? GetString(sourceObj, "sha256") : null;
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(sourceFile) || string.IsNullOrWhiteSpace(sourceSha))
            return null;

        var sourceLastWriteUtc = TryGetDateTimeOffset(sourceObj, "sourceLastWriteUtc") ?? default;
        var compiledUtc = TryGetDateTimeOffset(sourceObj, "compiledUtc") ?? fileLastWriteUtc;
        var sourceByteLength = sourceObj?["sourceByteLength"]?.GetValue<long?>() ?? 0L;

        var source = new MarkdownCrystalSource(
            File: sourceFile,
            Sha256: sourceSha,
            SourceLastWriteUtc: sourceLastWriteUtc,
            CompiledUtc: compiledUtc,
            SourceByteLength: sourceByteLength);

        var dataObj = root["data"] as JsonObject;
        var steps = ParseSteps(root["steps"] as JsonArray);
        var kind = GetString(root, "kind")
            ?? (dataObj is not null ? GetString(dataObj, "kind") : null)
            ?? (steps.Count > 0 ? MarkdownCrystalKinds.Steps : MarkdownCrystalKinds.Knowledge);

        var description = GetString(root, "description") ?? $"Compiled from {sourceFile}";
        var triggers = ParseStringList(root["triggers"] as JsonArray);
        var inputs = ParseInputs(root["inputs"] as JsonObject);
        var checks = ParseChecks(root["checks"] as JsonArray);
        var data = ParseData(dataObj, name, sourceFile);
        var writes = root["writes"]?.GetValue<bool?>() ?? false;
        var confirm = root["confirm"]?.GetValue<bool?>() ?? false;

        return new MarkdownCrystalDocument
        {
            Crystal = MarkdownCrystalKinds.SchemaVersion,
            Name = name,
            Description = description,
            Kind = kind,
            Source = source,
            Triggers = triggers,
            Inputs = inputs,
            Checks = checks,
            Data = data,
            Steps = steps,
            Writes = writes,
            Confirm = confirm,
        };
    }

    private static MarkdownCrystalData ParseData(JsonObject? dataObj, string fallbackTitle, string fallbackSourceFile)
    {
        if (dataObj is null)
            return new MarkdownCrystalData(fallbackTitle, fallbackSourceFile, [], [], []);

        var title = GetString(dataObj, "title") ?? fallbackTitle;
        var sourceFile = GetString(dataObj, "sourceFile") ?? fallbackSourceFile;

        var sections = new List<MarkdownCrystalSection>();
        if (dataObj["sections"] is JsonArray secArr)
        {
            foreach (var item in secArr)
            {
                if (item is not JsonObject secObj) continue;
                var id = GetString(secObj, "id") ?? string.Empty;
                var heading = GetString(secObj, "heading") ?? id;
                var level = secObj["level"]?.GetValue<int?>() ?? 1;
                var items = ParseStringList(secObj["items"] as JsonArray);
                sections.Add(new MarkdownCrystalSection(id, heading, level, items));
            }
        }

        var links = new List<MarkdownCrystalLink>();
        if (dataObj["links"] is JsonArray linkArr)
        {
            foreach (var item in linkArr)
            {
                if (item is not JsonObject linkObj) continue;
                var path = GetString(linkObj, "path");
                if (string.IsNullOrWhiteSpace(path)) continue;
                var label = GetString(linkObj, "label") ?? Path.GetFileName(path);
                var section = GetString(linkObj, "section") ?? string.Empty;
                links.Add(new MarkdownCrystalLink(label, path, section));
            }
        }

        var tables = new List<MarkdownCrystalTable>();
        if (dataObj["tables"] is JsonArray tablesArr)
        {
            foreach (var item in tablesArr)
            {
                if (item is not JsonObject tblObj) continue;
                var key = GetString(tblObj, "key") ?? "table";
                var heading = GetString(tblObj, "heading");
                var headers = ParseStringList(tblObj["headers"] as JsonArray);
                Dictionary<string, string>? kvRows = null;
                if (tblObj["keyValueRows"] is JsonObject kvObj)
                {
                    kvRows = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var (k, v) in kvObj)
                        kvRows[k] = v?.ToString() ?? string.Empty;
                }
                List<IReadOnlyDictionary<string, string>>? rowList = null;
                if (tblObj["rows"] is JsonArray rArr)
                {
                    rowList = [];
                    foreach (var rItem in rArr)
                    {
                        if (rItem is not JsonObject rObj) continue;
                        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var (k, v) in rObj)
                            dict[k] = v?.ToString() ?? string.Empty;
                        rowList.Add(dict);
                    }
                }
                tables.Add(new MarkdownCrystalTable(key, heading, headers, kvRows, rowList));
            }
        }
        else if (dataObj["tableKeys"] is JsonArray tableKeysArr)
        {
            foreach (var tkNode in tableKeysArr)
            {
                var key = tkNode?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(key)) continue;
                var rawTbl = dataObj[key];
                if (rawTbl is JsonObject kvObj)
                {
                    var map = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var (k, v) in kvObj)
                        map[k] = v?.ToString() ?? string.Empty;
                    tables.Add(new MarkdownCrystalTable(key, key, ["Key", "Value"], KeyValueRows: map));
                }
                else if (rawTbl is JsonArray arr)
                {
                    var rowList = new List<IReadOnlyDictionary<string, string>>();
                    var headers = new List<string>();
                    foreach (var rItem in arr)
                    {
                        if (rItem is not JsonObject rObj) continue;
                        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var (k, v) in rObj)
                        {
                            if (!headers.Contains(k, StringComparer.Ordinal)) headers.Add(k);
                            dict[k] = v?.ToString() ?? string.Empty;
                        }
                        rowList.Add(dict);
                    }
                    tables.Add(new MarkdownCrystalTable(key, key, headers, Rows: rowList));
                }
            }
        }

        return new MarkdownCrystalData(title, sourceFile, sections, tables, links);
    }

    private static IReadOnlyList<string> ParseStringList(JsonArray? arr)
    {
        if (arr is null) return [];
        var list = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            if (item is JsonValue val && val.TryGetValue<string>(out var s))
                list.Add(s);
        }
        return list;
    }

    private static IReadOnlyDictionary<string, MarkdownCrystalInputSpec> ParseInputs(JsonObject? obj)
    {
        var map = new Dictionary<string, MarkdownCrystalInputSpec>(StringComparer.Ordinal);
        if (obj is null) return map;
        foreach (var (k, v) in obj)
        {
            if (v is not JsonObject specObj) continue;
            var type = GetString(specObj, "type") ?? "string";
            var required = specObj["required"]?.GetValue<bool?>() ?? false;
            var desc = GetString(specObj, "description");
            var defVal = GetString(specObj, "defaultValue") ?? GetString(specObj, "default");
            var choices = specObj["choices"] is JsonArray cArr ? ParseStringList(cArr) : null;
            map[k] = new MarkdownCrystalInputSpec(type, required, desc, defVal, choices);
        }
        return map;
    }

    private static IReadOnlyList<MarkdownCrystalCheck> ParseChecks(JsonArray? arr)
    {
        if (arr is null) return [];
        var list = new List<MarkdownCrystalCheck>(arr.Count);
        foreach (var item in arr)
        {
            if (item is not JsonObject chkObj) continue;
            list.Add(new MarkdownCrystalCheck(
                FileExists: GetString(chkObj, "fileExists"),
                DirExists: GetString(chkObj, "dirExists"),
                EnvSet: GetString(chkObj, "envSet")));
        }
        return list;
    }

    private static IReadOnlyList<MarkdownCrystalStep> ParseSteps(JsonArray? arr)
    {
        if (arr is null) return [];
        var list = new List<MarkdownCrystalStep>(arr.Count);
        foreach (var item in arr)
        {
            if (item is not JsonObject stepObj) continue;
            var tool = GetString(stepObj, "tool");
            var saveAs = GetString(stepObj, "saveAs") ?? $"step_{list.Count + 1}";
            if (string.IsNullOrWhiteSpace(tool)) continue;
            list.Add(new MarkdownCrystalStep(
                Tool: tool,
                SaveAs: saveAs,
                Command: GetString(stepObj, "command"),
                Arguments: stepObj["arguments"] is JsonArray aArr ? ParseStringList(aArr) : null,
                Path: GetString(stepObj, "path"),
                ExpectedExitCode: stepObj["expectedExitCode"]?.GetValue<int?>()));
        }
        return list;
    }

    private static string? GetString(JsonObject obj, string property)
        => obj[property] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static DateTimeOffset? TryGetDateTimeOffset(JsonObject? obj, string property)
    {
        var raw = obj is not null ? GetString(obj, property) : null;
        return !string.IsNullOrWhiteSpace(raw) && DateTimeOffset.TryParse(raw, out var dto) ? dto : null;
    }

    private Task<ApprovalsDocument> ReadApprovalsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (CodingCrystalPathSecurity.IsExistingReparsePoint(_approvalsPath))
            return Task.FromResult(new ApprovalsDocument());

        try
        {
            if (File.Exists(_approvalsPath) && new FileInfo(_approvalsPath).Length > MaxCrystalFileBytes)
                return Task.FromResult(new ApprovalsDocument());

            var root = SettingsJsonFile.Read(_approvalsPath);
            return Task.FromResult(ParseApprovalsObjectStrict(root));
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            // Fail closed on read: never treat any procedural crystal as approved when approvals storage is unreadable or corrupt.
            return Task.FromResult(new ApprovalsDocument());
        }
    }

    private static ApprovalsDocument ParseApprovalsObjectStrict(JsonObject root)
    {
        if (root.Count == 0)
            return new ApprovalsDocument();

        var approvalsNode = SettingsJsonFile.Get(root, "approvals");
        if (approvalsNode is null)
            return new ApprovalsDocument();

        if (approvalsNode is not JsonArray arr)
            throw new InvalidDataException("crystal-approvals.json 'approvals' property must be a JSON array.");

        var entries = new List<ApprovalEntry>(arr.Count);
        foreach (var item in arr)
        {
            if (item is not JsonObject entryObj)
                throw new InvalidDataException("crystal-approvals.json contains a non-object approval entry.");
            var entry = entryObj.Deserialize<ApprovalEntry>(ApprovalsJsonOptions)
                ?? throw new InvalidDataException("crystal-approvals.json contains an unreadable approval entry.");
            if (string.IsNullOrWhiteSpace(entry.RepositoryKey)
                || string.IsNullOrWhiteSpace(entry.CrystalName)
                || string.IsNullOrWhiteSpace(entry.ContentSha256))
            {
                throw new InvalidDataException("crystal-approvals.json contains an incomplete approval entry.");
            }
            entries.Add(entry);
        }

        return new ApprovalsDocument { Approvals = entries };
    }

    private static async Task WriteAtomicTextAsync(string path, string text, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct).ConfigureAwait(false);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    break;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 6)
                {
                    await Task.Delay(15 * (attempt + 1), ct).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    private sealed record ApprovalEntry(string RepositoryKey, string CrystalName, string ContentSha256, DateTimeOffset ApprovedUtc);

    private sealed class ApprovalsDocument
    {
        public List<ApprovalEntry> Approvals { get; set; } = [];
    }
}
