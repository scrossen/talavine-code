using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using SwarmCore.Coding.Procedures;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Crystals;

/// <summary>Canonical constants for built-in Doc / Knowledge Markdown Crystals (<c>markdown-crystal/0.2</c>).</summary>
public static class MarkdownCrystalKinds
{
    public const string SchemaVersion = "markdown-crystal/0.2";
    public const string LegacySchemaVersion = "0.2";
    public const string Knowledge = "knowledge";
    public const string Steps = "steps";

    public static bool IsSupportedSchemaVersion(string? version)
        => string.Equals(version, SchemaVersion, StringComparison.OrdinalIgnoreCase)
           || string.Equals(version, LegacySchemaVersion, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Provenance metadata linking a compiled Crystal back to its exact source Markdown file on disk.</summary>
public sealed record MarkdownCrystalSource(
    string File,
    string Sha256,
    DateTimeOffset SourceLastWriteUtc,
    DateTimeOffset CompiledUtc,
    long SourceByteLength);

/// <summary>Typed input parameter specification for a Markdown Crystal.</summary>
public sealed record MarkdownCrystalInputSpec(
    string Type,
    bool Required = false,
    string? Description = null,
    string? DefaultValue = null,
    IReadOnlyList<string>? Choices = null);

/// <summary>Precondition check extracted from Markdown frontmatter or verified inline path references.</summary>
public sealed record MarkdownCrystalCheck(
    string? FileExists = null,
    string? DirExists = null,
    string? EnvSet = null);

/// <summary>Structured heading section extracted from a Markdown document.</summary>
public sealed record MarkdownCrystalSection(
    string Id,
    string Heading,
    int Level,
    IReadOnlyList<string> Items);

/// <summary>Local relative file or directory link extracted from Markdown tables, prose, or verified inline code.</summary>
public sealed record MarkdownCrystalLink(
    string Label,
    string Path,
    string Section);

/// <summary>Markdown table extracted either as a 2-column key-value map or an N-column row list.</summary>
public sealed record MarkdownCrystalTable(
    string Key,
    string? Heading,
    IReadOnlyList<string> Headers,
    IReadOnlyDictionary<string, string>? KeyValueRows = null,
    IReadOnlyList<IReadOnlyDictionary<string, string>>? Rows = null)
{
    [JsonIgnore]
    public int RowCount => KeyValueRows?.Count ?? Rows?.Count ?? 0;
}

/// <summary>Structured knowledge payload extracted deterministically from a Markdown document.</summary>
public sealed record MarkdownCrystalData(
    string Title,
    string SourceFile,
    IReadOnlyList<MarkdownCrystalSection> Sections,
    IReadOnlyList<MarkdownCrystalTable> Tables,
    IReadOnlyList<MarkdownCrystalLink> Links,
    IReadOnlyDictionary<string, string>? JsonBlocks = null,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? YamlBlocks = null);

/// <summary>Executable step extracted from a fenced shell block in a Markdown runbook.</summary>
public sealed record MarkdownCrystalStep(
    string Tool,
    string SaveAs,
    string? Command = null,
    IReadOnlyList<string>? Arguments = null,
    string? Path = null,
    int? ExpectedExitCode = null);

/// <summary>Compiled v0.2 Markdown Crystal document (either read-only Knowledge Crystal or procedural Steps Crystal).</summary>
public sealed record MarkdownCrystalDocument
{
    public string Crystal { get; init; } = MarkdownCrystalKinds.SchemaVersion;
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string Kind { get; init; }
    public required MarkdownCrystalSource Source { get; init; }
    public IReadOnlyList<string> Triggers { get; init; } = [];
    public IReadOnlyDictionary<string, MarkdownCrystalInputSpec> Inputs { get; init; } =
        new Dictionary<string, MarkdownCrystalInputSpec>(StringComparer.Ordinal);
    public IReadOnlyList<MarkdownCrystalCheck> Checks { get; init; } = [];
    public required MarkdownCrystalData Data { get; init; }
    public IReadOnlyList<MarkdownCrystalStep> Steps { get; init; } = [];
    public bool Writes { get; init; }
    public bool Confirm { get; init; }
}

/// <summary>Freshness state of a compiled Crystal relative to its source Markdown file on disk.</summary>
public enum MarkdownCrystalFreshnessStatus
{
    Fresh,
    Stale,
    SourceMissing,
    InvalidSource,
}

/// <summary>Result of checking whether a compiled Crystal still matches its source Markdown file.</summary>
public sealed record MarkdownCrystalFreshness(
    MarkdownCrystalFreshnessStatus Status,
    string? Reason = null,
    string? RecordedSha256 = null,
    string? ActualSha256 = null,
    DateTimeOffset? RecordedSourceLastWriteUtc = null,
    DateTimeOffset? ActualSourceLastWriteUtc = null,
    DateTimeOffset? CompiledUtc = null,
    bool IsOlderThanSource = false)
{
    [JsonIgnore]
    public bool IsFresh => Status == MarkdownCrystalFreshnessStatus.Fresh;
}

/// <summary>Outcome status of running a Markdown Crystal.</summary>
public enum MarkdownCrystalRunStatus
{
    Succeeded,
    StaleSource,
    SourceMissing,
    NotFound,
    NotApproved,
    ConfirmationRequired,
    CheckFailed,
    SecretDetected,
    Invalid,
    Failed,
}

/// <summary>Execution request for <see cref="MarkdownCrystalRunner"/>.</summary>
public sealed record MarkdownCrystalRunRequest
{
    public required string RepositoryRoot { get; init; }
    public string? Name { get; init; }
    public string? MarkdownFile { get; init; }
    public string? Query { get; init; }
    public string? Section { get; init; }
    public bool VerifyLinks { get; init; }
    public IReadOnlyDictionary<string, string>? Arguments { get; init; }
    public bool RecompileIfStale { get; init; }
    public bool PersistIfCompiled { get; init; } = true;
    public bool Confirmed { get; init; }
    public bool IsUserInitiated { get; init; }
    public bool DryRun { get; init; }
    public int StepTimeoutSeconds { get; init; } = 30;
}

/// <summary>Ranked table row match returned by a Knowledge Crystal query.</summary>
public sealed record MarkdownCrystalMatchedTopic(
    int Score,
    string Table,
    string? Area,
    string? Detail,
    IReadOnlyDictionary<string, string>? Row,
    IReadOnlyList<string> Files);

/// <summary>Ranked prose/rule item match returned by a Knowledge Crystal query.</summary>
public sealed record MarkdownCrystalMatchedRule(
    int Score,
    string Section,
    string Text,
    IReadOnlyList<string> Files);

/// <summary>Broken or unreachable local link reported by Knowledge Crystal link verification.</summary>
public sealed record MarkdownCrystalMissingLink(
    string Path,
    string Label,
    string Section,
    string? Reason = null);

/// <summary>Recorded result of one procedural step executed by <see cref="MarkdownCrystalRunner"/>.</summary>
public sealed record MarkdownCrystalStepOutput(
    string SaveAs,
    string Tool,
    int? ExitCode,
    bool Succeeded,
    string Output,
    string? Error = null);

/// <summary>Structured result returned by <see cref="MarkdownCrystalRunner.RunAsync"/>.</summary>
[JsonConverter(typeof(MarkdownCrystalRunResultJsonConverter))]
public sealed record MarkdownCrystalRunResult
{
    public bool Ok { get; init; }
    public MarkdownCrystalRunStatus Status { get; init; }
    public string? Name { get; init; }
    public string? SourceFile { get; init; }
    public string? Kind { get; init; }
    public string? Summary { get; init; }
    public string? Error { get; init; }
    public bool CompiledOnFirstUse { get; init; }
    public bool RecompiledBecauseStale { get; init; }
    public MarkdownCrystalFreshness? Freshness { get; init; }
    public long ElapsedMs { get; init; }
    public int LlmTokens { get; init; } = 0;
    public IReadOnlyList<MarkdownCrystalMatchedTopic> MatchedTopics { get; init; } = [];
    public IReadOnlyList<MarkdownCrystalMatchedRule> MatchedRules { get; init; } = [];
    public IReadOnlyList<string> RecommendedFiles { get; init; } = [];
    public IReadOnlyList<MarkdownCrystalSection> Sections { get; init; } = [];
    public int VerifiedLinkCount { get; init; }
    public IReadOnlyList<MarkdownCrystalMissingLink> MissingLinks { get; init; } = [];
    public IReadOnlyList<MarkdownCrystalStepOutput> StepOutputs { get; init; } = [];
    public string? ContentSha256 { get; init; }
    public bool RequiresApproval { get; init; }
}

/// <summary>
/// Serializes <see cref="MarkdownCrystalRunResult"/> concisely for LLM tool calls and benchmarks:
/// omits empty arrays and verbose SHA-256/timestamp diagnostics on routine fresh hits while preserving
/// every matched rule, topic, section, file, and full failure/staleness/approval diagnostics.
/// </summary>
public sealed class MarkdownCrystalRunResultJsonConverter : JsonConverter<MarkdownCrystalRunResult>
{
    public override MarkdownCrystalRunResult Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => throw new NotSupportedException("Deserializing compact MarkdownCrystalRunResult JSON is not supported.");

    public override void Write(Utf8JsonWriter writer, MarkdownCrystalRunResult value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteBoolean("Ok", value.Ok);
        if (!value.Ok || value.Status != MarkdownCrystalRunStatus.Succeeded)
            writer.WriteString("Status", value.Status.ToString());
        if (!string.IsNullOrWhiteSpace(value.SourceFile))
            writer.WriteString("SourceFile", value.SourceFile);
        else if (!string.IsNullOrWhiteSpace(value.Name))
            writer.WriteString("Name", value.Name);
        if (!value.Ok && !string.IsNullOrWhiteSpace(value.Error))
            writer.WriteString("Error", value.Error);
        if (!string.IsNullOrWhiteSpace(value.Summary) && (!value.Ok || (value.MatchedRules.Count == 0 && value.MatchedTopics.Count == 0 && value.Sections.Count == 0)))
            writer.WriteString("Summary", value.Summary);
        writer.WriteBoolean("CompiledOnFirstUse", value.CompiledOnFirstUse);
        if (value.RecompiledBecauseStale)
            writer.WriteBoolean("RecompiledBecauseStale", true);

        if (value.Freshness is { } f)
        {
            if (f.IsFresh)
            {
                writer.WriteString("Freshness", "fresh");
            }
            else
            {
                writer.WritePropertyName("Freshness");
                JsonSerializer.Serialize(writer, f, options);
            }
        }

        if (value.MatchedTopics.Count > 0)
        {
            writer.WritePropertyName("MatchedTopics");
            writer.WriteStartArray();
            foreach (var topic in value.MatchedTopics)
            {
                writer.WriteStartObject();
                writer.WriteString("Table", topic.Table);
                if (!string.IsNullOrWhiteSpace(topic.Area))
                    writer.WriteString("Area", topic.Area);
                if (!string.IsNullOrWhiteSpace(topic.Detail))
                    writer.WriteString("Detail", topic.Detail);
                if (topic.Row is { Count: > 0 })
                {
                    writer.WritePropertyName("Row");
                    JsonSerializer.Serialize(writer, topic.Row, options);
                }
                if (topic.Files.Count > 0)
                {
                    writer.WritePropertyName("Files");
                    JsonSerializer.Serialize(writer, topic.Files, options);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        if (value.MatchedRules.Count > 0)
        {
            writer.WritePropertyName("MatchedRules");
            writer.WriteStartArray();
            foreach (var rule in value.MatchedRules)
            {
                writer.WriteStartObject();
                writer.WriteString("Section", rule.Section);
                writer.WriteString("Text", rule.Text);
                if (rule.Files.Count > 0)
                {
                    writer.WritePropertyName("Files");
                    JsonSerializer.Serialize(writer, rule.Files, options);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        if (value.Sections.Count > 0)
        {
            writer.WritePropertyName("Sections");
            JsonSerializer.Serialize(writer, value.Sections, options);
        }

        if (value.RecommendedFiles.Count > 0)
        {
            writer.WritePropertyName("RecommendedFiles");
            JsonSerializer.Serialize(writer, value.RecommendedFiles, options);
        }

        if (value.VerifiedLinkCount > 0)
            writer.WriteNumber("VerifiedLinkCount", value.VerifiedLinkCount);

        if (value.MissingLinks.Count > 0)
        {
            writer.WritePropertyName("MissingLinks");
            JsonSerializer.Serialize(writer, value.MissingLinks, options);
        }

        if (value.StepOutputs.Count > 0)
        {
            writer.WritePropertyName("StepOutputs");
            JsonSerializer.Serialize(writer, value.StepOutputs, options);
        }

        if (value.RequiresApproval)
        {
            writer.WriteBoolean("RequiresApproval", true);
            if (!string.IsNullOrWhiteSpace(value.ContentSha256))
                writer.WriteString("ContentSha256", value.ContentSha256);
        }

        writer.WriteEndObject();
    }
}

/// <summary>Lightweight summary of a stored Markdown Crystal for listing and inspection.</summary>
public sealed record MarkdownCrystalSummary(
    string Name,
    string Description,
    string Kind,
    string SourceFile,
    bool Writes,
    bool Confirm,
    string ContentSha256,
    MarkdownCrystalSource Source,
    bool IsApproved,
    MarkdownCrystalFreshness? Freshness = null,
    int SectionCount = 0,
    int TableCount = 0,
    int LinkCount = 0,
    int StepCount = 0);

/// <summary>Host-implemented persistence and approval store for compiled Markdown Crystals.</summary>
public interface IMarkdownCrystalStore
{
    event Action? Changed;

    Task<IReadOnlyList<MarkdownCrystalSummary>> ListAsync(string repositoryRoot, CancellationToken ct = default);

    Task<MarkdownCrystalDocument?> GetByNameAsync(string repositoryRoot, string name, CancellationToken ct = default);

    Task<MarkdownCrystalDocument?> FindBySourceFileAsync(string repositoryRoot, string relativeMarkdownPath, CancellationToken ct = default);

    Task<MarkdownCrystalDocument> SaveAsync(string repositoryRoot, MarkdownCrystalDocument document, CancellationToken ct = default);

    Task<bool> DeleteAsync(string repositoryRoot, string name, CancellationToken ct = default);

    Task<IReadOnlyList<string>> DiscoverMarkdownFilesAsync(string repositoryRoot, int maxResults = 200, CancellationToken ct = default);

    Task<bool> IsApprovedAsync(string repositoryRoot, string name, string contentSha256, CancellationToken ct = default);

    Task ApproveAsync(string repositoryRoot, string name, string contentSha256, CancellationToken ct = default);
}

/// <summary>Policy provider controlling Markdown Crystal auto-compilation and host-protected paths.</summary>
public interface IMarkdownCrystalPolicyProvider
{
    bool AutoCompileOnFirstUse { get; }
    IReadOnlyList<string> ProtectedPaths { get; }
}

/// <summary>Host-configurable options for Markdown Crystals.</summary>
public sealed class MarkdownCrystalOptions
{
    /// <summary>When true (default), querying or running an uncompiled workspace Markdown file compiles it on first use.</summary>
    public bool AutoCompileOnFirstUse { get; set; } = true;

    /// <summary>Additional protected physical paths that Markdown Crystals may never read or compile.</summary>
    public List<string> ProtectedPaths { get; set; } = [];
}

/// <summary>Default <see cref="IMarkdownCrystalPolicyProvider"/> backed by <see cref="MarkdownCrystalOptions"/> and <see cref="SandboxOptions"/>.</summary>
public sealed class DefaultMarkdownCrystalPolicyProvider : IMarkdownCrystalPolicyProvider
{
    private readonly IOptionsMonitor<MarkdownCrystalOptions>? _optionsMonitor;
    private readonly MarkdownCrystalOptions? _staticOptions;
    private readonly IOptions<SandboxOptions>? _sandboxOptions;

    public DefaultMarkdownCrystalPolicyProvider(
        IOptionsMonitor<MarkdownCrystalOptions>? optionsMonitor = null,
        IOptions<SandboxOptions>? sandboxOptions = null)
    {
        _optionsMonitor = optionsMonitor;
        _sandboxOptions = sandboxOptions;
    }

    public DefaultMarkdownCrystalPolicyProvider(bool autoCompileOnFirstUse, IReadOnlyList<string>? protectedPaths = null)
    {
        _staticOptions = new MarkdownCrystalOptions
        {
            AutoCompileOnFirstUse = autoCompileOnFirstUse,
            ProtectedPaths = protectedPaths is null ? [] : [.. protectedPaths],
        };
    }

    public bool AutoCompileOnFirstUse => _staticOptions?.AutoCompileOnFirstUse
        ?? _optionsMonitor?.CurrentValue.AutoCompileOnFirstUse
        ?? true;

    public IReadOnlyList<string> ProtectedPaths
    {
        get
        {
            var list = new List<string>();
            var own = _staticOptions?.ProtectedPaths ?? _optionsMonitor?.CurrentValue.ProtectedPaths;
            if (own is { Count: > 0 }) list.AddRange(own);
            var sandbox = _sandboxOptions?.Value.ProtectedPaths;
            if (sandbox is { Count: > 0 }) list.AddRange(sandbox);
            return list;
        }
    }
}

/// <summary>Deterministic JSON serialization and canonical SHA-256 hashing for <see cref="MarkdownCrystalDocument"/>.</summary>
public static class MarkdownCrystalJson
{
    private static readonly JsonSerializerOptions CompactOptions = CreateOptions(indented: false);
    private static readonly JsonSerializerOptions IndentedOptions = CreateOptions(indented: true);

    private static JsonSerializerOptions CreateOptions(bool indented) => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = indented,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static string Serialize(MarkdownCrystalDocument document, bool indented = false)
    {
        ArgumentNullException.ThrowIfNull(document);
        var node = JsonSerializer.SerializeToNode(document, CompactOptions);
        var canonical = CanonicalizeNode(node);
        return canonical?.ToJsonString(indented ? IndentedOptions : CompactOptions) ?? "{}";
    }

    public static MarkdownCrystalDocument? Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<MarkdownCrystalDocument>(json, CompactOptions);
    }

    /// <summary>Computes a deterministic lowercase hex SHA-256 over the canonical JSON serialization of <paramref name="document"/>.</summary>
    public static string ComputeContentSha256(MarkdownCrystalDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var canonicalJson = Serialize(document, indented: false);
        var bytes = Encoding.UTF8.GetBytes(canonicalJson);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static JsonNode? CanonicalizeNode(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
                var sorted = new JsonObject();
                foreach (var kv in obj.OrderBy(static p => p.Key, StringComparer.Ordinal))
                    sorted[kv.Key] = CanonicalizeNode(kv.Value);
                return sorted;
            case JsonArray arr:
                var outArr = new JsonArray();
                foreach (var item in arr)
                    outArr.Add(CanonicalizeNode(item));
                return outArr;
            default:
                return node.DeepClone();
        }
    }
}

/// <summary>In-memory default <see cref="IMarkdownCrystalStore"/> for tests and lightweight harnesses. Hosts may replace with a file-backed store.</summary>
public sealed class InMemoryMarkdownCrystalStore : IMarkdownCrystalStore
{
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", ".vscode", ".swarmcode", ".crystals",
        "node_modules", "bin", "obj", "packages", "dist", "build", ".next", "target", "TestResults",
    };

    private readonly object _gate = new();
    private readonly Dictionary<(string RepoKey, string Name), MarkdownCrystalDocument> _docs = new();
    private readonly HashSet<(string RepoKey, string Name, string Sha256)> _approvals = [];

    public event Action? Changed;

    private static string RepoKey(string repositoryRoot)
    {
        if (string.IsNullOrWhiteSpace(repositoryRoot)) return string.Empty;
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

    private static string NormalizeRelPath(string path)
        => path.Trim().Replace('\\', '/').TrimStart('.').TrimStart('/');

    public Task<IReadOnlyList<MarkdownCrystalSummary>> ListAsync(string repositoryRoot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var repoKey = RepoKey(repositoryRoot);
        lock (_gate)
        {
            IReadOnlyList<MarkdownCrystalSummary> list = _docs
                .Where(kv => kv.Key.RepoKey == repoKey)
                .Select(kv =>
                {
                    var doc = kv.Value;
                    var sha = MarkdownCrystalJson.ComputeContentSha256(doc);
                    var approved = string.Equals(doc.Kind, MarkdownCrystalKinds.Knowledge, StringComparison.OrdinalIgnoreCase) && !doc.Writes
                        || _approvals.Contains((repoKey, doc.Name.ToLowerInvariant(), sha));
                    return new MarkdownCrystalSummary(
                        doc.Name,
                        doc.Description,
                        doc.Kind,
                        doc.Source.File,
                        doc.Writes,
                        doc.Confirm,
                        sha,
                        doc.Source,
                        approved,
                        Freshness: null,
                        SectionCount: doc.Data.Sections.Count,
                        TableCount: doc.Data.Tables.Count,
                        LinkCount: doc.Data.Links.Count,
                        StepCount: doc.Steps.Count);
                })
                .OrderBy(static s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return Task.FromResult(list);
        }
    }

    public Task<MarkdownCrystalDocument?> GetByNameAsync(string repositoryRoot, string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(name)) return Task.FromResult<MarkdownCrystalDocument?>(null);
        var key = (RepoKey(repositoryRoot), name.Trim().ToLowerInvariant());
        lock (_gate)
            return Task.FromResult(_docs.TryGetValue(key, out var doc) ? doc : null);
    }

    public Task<MarkdownCrystalDocument?> FindBySourceFileAsync(string repositoryRoot, string relativeMarkdownPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(relativeMarkdownPath)) return Task.FromResult<MarkdownCrystalDocument?>(null);
        var repoKey = RepoKey(repositoryRoot);
        var target = NormalizeRelPath(relativeMarkdownPath);
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        lock (_gate)
        {
            var match = _docs
                .Where(kv => kv.Key.RepoKey == repoKey)
                .Select(static kv => kv.Value)
                .FirstOrDefault(d => string.Equals(NormalizeRelPath(d.Source.File), target, comparison));
            return Task.FromResult(match);
        }
    }

    public Task<MarkdownCrystalDocument> SaveAsync(string repositoryRoot, MarkdownCrystalDocument document, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(document);
        if (string.IsNullOrWhiteSpace(repositoryRoot))
            throw new ArgumentException("Repository root is required.", nameof(repositoryRoot));
        if (string.IsNullOrWhiteSpace(document.Name))
            throw new ArgumentException("Crystal name is required.", nameof(document));

        if (MarkdownCrystalSecurity.TryFindSecret(document, out var loc, out var reason))
            throw new InvalidOperationException($"Secret detected at {loc} ({reason}). Markdown Crystals must never persist credentials.");

        var key = (RepoKey(repositoryRoot), document.Name.Trim().ToLowerInvariant());
        lock (_gate)
        {
            _docs[key] = document;
        }
        Changed?.Invoke();
        return Task.FromResult(document);
    }

    public Task<bool> DeleteAsync(string repositoryRoot, string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(name)) return Task.FromResult(false);
        var key = (RepoKey(repositoryRoot), name.Trim().ToLowerInvariant());
        bool removed;
        lock (_gate)
        {
            removed = _docs.Remove(key);
        }
        if (removed) Changed?.Invoke();
        return Task.FromResult(removed);
    }

    public Task<IReadOnlyList<string>> DiscoverMarkdownFilesAsync(string repositoryRoot, int maxResults = 200, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(DiscoverWorkspaceMarkdownFiles(repositoryRoot, maxResults, protectedPaths: null, ct));
    }

    public Task<bool> IsApprovedAsync(string repositoryRoot, string name, string contentSha256, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(contentSha256))
            return Task.FromResult(false);
        var key = (RepoKey(repositoryRoot), name.Trim().ToLowerInvariant(), contentSha256.Trim().ToLowerInvariant());
        lock (_gate)
            return Task.FromResult(_approvals.Contains(key));
    }

    public Task ApproveAsync(string repositoryRoot, string name, string contentSha256, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Crystal name is required.", nameof(name));
        if (string.IsNullOrWhiteSpace(contentSha256)) throw new ArgumentException("Content SHA-256 is required.", nameof(contentSha256));
        var key = (RepoKey(repositoryRoot), name.Trim().ToLowerInvariant(), contentSha256.Trim().ToLowerInvariant());
        lock (_gate)
            _approvals.Add(key);
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    /// <summary>Safely enumerates non-sensitive, non-reparse-point Markdown files within <paramref name="repositoryRoot"/>.</summary>
    public static IReadOnlyList<string> DiscoverWorkspaceMarkdownFiles(
        string repositoryRoot,
        int maxResults = 200,
        IReadOnlyList<string>? protectedPaths = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repositoryRoot) || !Directory.Exists(repositoryRoot) || maxResults <= 0)
            return [];

        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
        var results = new List<string>();
        var queue = new Queue<string>();
        queue.Enqueue(rootFull);

        while (queue.Count > 0 && results.Count < maxResults)
        {
            ct.ThrowIfCancellationRequested();
            var dir = queue.Dequeue();

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir).OrderBy(static f => f, StringComparer.OrdinalIgnoreCase); }
            catch (Exception) { continue; }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (results.Count >= maxResults) break;
                var ext = Path.GetExtension(file);
                if (!ext.Equals(".md", StringComparison.OrdinalIgnoreCase)
                    && !ext.Equals(".markdown", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (CodingCrystalPathSecurity.IsExistingReparsePoint(file))
                    continue;
                var rel = Path.GetRelativePath(rootFull, file).Replace('\\', '/');
                if (CodingCrystalPathSecurity.IsBlockedPath(rel, file, protectedPaths))
                    continue;
                results.Add(rel);
            }

            if (results.Count >= maxResults) break;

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

        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }
}
