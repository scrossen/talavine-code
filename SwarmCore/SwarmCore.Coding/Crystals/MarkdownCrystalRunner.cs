using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Abstractions.Security;
using SwarmCore.Agent.Catalog;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Procedures;

namespace SwarmCore.Coding.Crystals;

/// <summary>
/// Deterministic, zero-LLM runtime for compiled Markdown Crystals.
/// Enforces freshness (content SHA-256 AND source modification time) on every run before execution,
/// supports compile-on-first-use and auto-refresh for read-only Knowledge Crystals, and enforces
/// approval, confirmation, live <see cref="CodingPermissionPolicy"/>, input safety, preconditions,
/// and credential scrubbing for procedural Crystals.
/// </summary>
public sealed partial class MarkdownCrystalRunner
{
    private const long MaxReadFileBytes = 512 * 1024;
    private const int MaxProcessOutputChars = 256 * 1024;
    private const int MaxListEntries = 200;
    private const string RedactedMarker = "[redacted]";
    private static readonly TimeSpan TimestampFreshnessTolerance = TimeSpan.FromMilliseconds(50);

    private static readonly char[] DisallowedInputMetachars = ['&', '|', ';', '>', '<', '%', '\r', '\n', '\0', '`', '$'];

    private static readonly HashSet<string> ReadOnlyGitSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "log", "diff", "show", "rev-parse", "describe", "ls-files", "ls-tree",
        "blame", "shortlog", "rev-list", "merge-base", "cat-file", "diff-tree",
        "for-each-ref", "name-rev", "symbolic-ref", "grep", "check-ignore", "version",
    };

    private readonly IMarkdownCrystalStore _store;
    private readonly IMarkdownCrystalPolicyProvider _policy;
    private readonly Func<string, IReadOnlyList<string>, string, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>>? _processExecutor;
    private readonly Func<string, bool> _isEnvPresent;
    private readonly Func<string, CancellationToken, Task<CodingPermissionPolicy>>? _permissionPolicyResolver;
    private readonly Func<CodingPermissionPolicy?>? _ambientPermissionPolicyProvider;
    private readonly Func<bool>? _isPlanModeProvider;

    private static readonly HashSet<string> QueryStopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "for", "from", "in", "into", "is", "it",
        "of", "on", "or", "that", "the", "this", "to", "using", "what", "which", "with",
    };

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+", RegexOptions.CultureInvariant)]
    private static partial Regex QuerySplitRegex();

    [GeneratedRegex(@"(?<=[.!?])\s+(?=[A-Z\x60*])", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceBoundary();

    // Indexes can contain multi-page bullet items. Rank complete excerpts; section lookups still return the whole item.
    private static IEnumerable<string> QueryPassages(string item)
    {
        const int targetChars = 1100;
        if (item.Length <= targetChars)
        {
            yield return item;
            yield break;
        }
        var start = 0;
        var last = 0;
        foreach (Match gap in SentenceBoundary().Matches(item))
        {
            if (gap.Index - start > targetChars && last > start)
            {
                yield return item[start..last].TrimEnd();
                start = last;
            }
            last = gap.Index + gap.Length;
        }
        if (item.Length - start > targetChars && last > start)
        {
            yield return item[start..last].TrimEnd();
            start = last;
        }
        yield return item[start..];
    }

    [GeneratedRegex(@"\{\{\s*inputs\.([A-Za-z_][A-Za-z0-9_-]{0,63})\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex InputPlaceholderRegex();

    public MarkdownCrystalRunner(
        IMarkdownCrystalStore store,
        IMarkdownCrystalPolicyProvider? policyProvider = null,
        Func<string, IReadOnlyList<string>, string, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>>? processExecutor = null,
        Func<string, bool>? isEnvPresent = null,
        Func<string, CancellationToken, Task<CodingPermissionPolicy>>? permissionPolicyResolver = null,
        Func<CodingPermissionPolicy?>? ambientPermissionPolicyProvider = null,
        Func<bool>? isPlanModeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _policy = policyProvider ?? new DefaultMarkdownCrystalPolicyProvider(autoCompileOnFirstUse: true);
        _processExecutor = processExecutor;
        _isEnvPresent = isEnvPresent ?? (static name => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)));
        _permissionPolicyResolver = permissionPolicyResolver;
        _ambientPermissionPolicyProvider = ambientPermissionPolicyProvider;
        _isPlanModeProvider = isPlanModeProvider;
    }

    /// <summary>
    /// Verifies that <paramref name="doc"/> matches its source Markdown file on disk in both SHA-256 content
    /// and modification timestamp, while enforcing strict workspace confinement and reparse-point blocking.
    /// </summary>
    public static MarkdownCrystalFreshness CheckFreshness(
        MarkdownCrystalDocument doc,
        string repositoryRoot,
        IReadOnlyList<string>? protectedPaths = null)
    {
        if (doc is null || doc.Source is null || string.IsNullOrWhiteSpace(doc.Source.File))
        {
            return new MarkdownCrystalFreshness(
                MarkdownCrystalFreshnessStatus.InvalidSource,
                Reason: "Crystal is missing source file provenance metadata.");
        }

        if (!MarkdownCrystalSecurity.TryResolveConfinedPath(
                repositoryRoot, doc.Source.File, protectedPaths,
                out var physicalPath, out _, out var resolveError))
        {
            return new MarkdownCrystalFreshness(
                MarkdownCrystalFreshnessStatus.InvalidSource,
                Reason: resolveError ?? $"Source path '{doc.Source.File}' is outside the repository or blocked.",
                RecordedSha256: doc.Source.Sha256,
                RecordedSourceLastWriteUtc: doc.Source.SourceLastWriteUtc == default ? null : doc.Source.SourceLastWriteUtc,
                CompiledUtc: doc.Source.CompiledUtc == default ? null : doc.Source.CompiledUtc);
        }

        if (!File.Exists(physicalPath))
        {
            return new MarkdownCrystalFreshness(
                MarkdownCrystalFreshnessStatus.SourceMissing,
                Reason: $"Source Markdown file '{doc.Source.File}' no longer exists on disk.",
                RecordedSha256: doc.Source.Sha256,
                RecordedSourceLastWriteUtc: doc.Source.SourceLastWriteUtc == default ? null : doc.Source.SourceLastWriteUtc,
                CompiledUtc: doc.Source.CompiledUtc == default ? null : doc.Source.CompiledUtc);
        }

        if (CodingCrystalPathSecurity.IsExistingReparsePoint(physicalPath))
        {
            return new MarkdownCrystalFreshness(
                MarkdownCrystalFreshnessStatus.InvalidSource,
                Reason: $"Source Markdown file '{doc.Source.File}' is a reparse point / symlink.",
                RecordedSha256: doc.Source.Sha256,
                RecordedSourceLastWriteUtc: doc.Source.SourceLastWriteUtc == default ? null : doc.Source.SourceLastWriteUtc,
                CompiledUtc: doc.Source.CompiledUtc == default ? null : doc.Source.CompiledUtc);
        }

        var info = new FileInfo(physicalPath);
        if (info.Length > MarkdownCrystalCompiler.MaxMarkdownBytes)
        {
            return new MarkdownCrystalFreshness(
                MarkdownCrystalFreshnessStatus.InvalidSource,
                Reason: $"Source Markdown file '{doc.Source.File}' exceeds maximum allowed size ({MarkdownCrystalCompiler.MaxMarkdownBytes} bytes).",
                RecordedSha256: doc.Source.Sha256,
                RecordedSourceLastWriteUtc: doc.Source.SourceLastWriteUtc == default ? null : doc.Source.SourceLastWriteUtc,
                CompiledUtc: doc.Source.CompiledUtc == default ? null : doc.Source.CompiledUtc);
        }

        var actualLastWriteUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(physicalPath), TimeSpan.Zero);
        var rawBytes = File.ReadAllBytes(physicalPath);
        var actualSha256 = Convert.ToHexString(SHA256.HashData(rawBytes)).ToLowerInvariant();

        var baselineUtc = doc.Source.SourceLastWriteUtc != default
            ? doc.Source.SourceLastWriteUtc
            : doc.Source.CompiledUtc;
        var missingTimestamps = baselineUtc == default;
        var isOlderThanSource = !missingTimestamps
            && actualLastWriteUtc > baselineUtc.Add(TimestampFreshnessTolerance);

        var hashChanged = string.IsNullOrWhiteSpace(doc.Source.Sha256)
            || !string.Equals(actualSha256, doc.Source.Sha256, StringComparison.OrdinalIgnoreCase);

        if (hashChanged)
        {
            var shortRecorded = string.IsNullOrEmpty(doc.Source.Sha256) ? "none" : doc.Source.Sha256[..Math.Min(12, doc.Source.Sha256.Length)];
            var shortActual = actualSha256[..Math.Min(12, actualSha256.Length)];
            var reason = isOlderThanSource
                ? $"Crystal is older than source .md file '{doc.Source.File}' and content hash changed ({shortRecorded}... -> {shortActual}...)."
                : $"Source .md file '{doc.Source.File}' content hash changed ({shortRecorded}... -> {shortActual}...).";
            return new MarkdownCrystalFreshness(
                MarkdownCrystalFreshnessStatus.Stale,
                Reason: reason,
                RecordedSha256: doc.Source.Sha256,
                ActualSha256: actualSha256,
                RecordedSourceLastWriteUtc: doc.Source.SourceLastWriteUtc == default ? null : doc.Source.SourceLastWriteUtc,
                ActualSourceLastWriteUtc: actualLastWriteUtc,
                CompiledUtc: doc.Source.CompiledUtc == default ? null : doc.Source.CompiledUtc,
                IsOlderThanSource: isOlderThanSource);
        }

        if (missingTimestamps)
        {
            return new MarkdownCrystalFreshness(
                MarkdownCrystalFreshnessStatus.Stale,
                Reason: $"Crystal for '{doc.Source.File}' is missing source and compile timestamps; recompile to refresh freshness metadata.",
                RecordedSha256: doc.Source.Sha256,
                ActualSha256: actualSha256,
                RecordedSourceLastWriteUtc: null,
                ActualSourceLastWriteUtc: actualLastWriteUtc,
                CompiledUtc: null,
                IsOlderThanSource: true);
        }

        if (isOlderThanSource)
        {
            return new MarkdownCrystalFreshness(
                MarkdownCrystalFreshnessStatus.Stale,
                Reason: $"Crystal is older than source .md file '{doc.Source.File}' (source modified {actualLastWriteUtc:O}, baseline {baselineUtc:O}).",
                RecordedSha256: doc.Source.Sha256,
                ActualSha256: actualSha256,
                RecordedSourceLastWriteUtc: doc.Source.SourceLastWriteUtc == default ? null : doc.Source.SourceLastWriteUtc,
                ActualSourceLastWriteUtc: actualLastWriteUtc,
                CompiledUtc: doc.Source.CompiledUtc == default ? null : doc.Source.CompiledUtc,
                IsOlderThanSource: true);
        }

        return new MarkdownCrystalFreshness(
            MarkdownCrystalFreshnessStatus.Fresh,
            Reason: "Compiled Crystal matches source .md content and timestamp.",
            RecordedSha256: doc.Source.Sha256,
            ActualSha256: actualSha256,
            RecordedSourceLastWriteUtc: doc.Source.SourceLastWriteUtc == default ? null : doc.Source.SourceLastWriteUtc,
            ActualSourceLastWriteUtc: actualLastWriteUtc,
            CompiledUtc: doc.Source.CompiledUtc == default ? null : doc.Source.CompiledUtc,
            IsOlderThanSource: false);
    }

    /// <summary>Runs a compiled or auto-compiled Markdown Crystal (Knowledge or Procedural Steps).</summary>
    public Task<MarkdownCrystalRunResult> RunAsync(MarkdownCrystalRunRequest request, CancellationToken ct = default)
        => RunCoreAsync(request, knowledgeOnly: false, ct);

    /// <summary>
    /// Strictly read-only entry point for <c>crystals.query_md</c>: resolves/compiles/refreshes under the same
    /// policy and freshness gates as <see cref="RunAsync"/>, then executes ONLY in-process Knowledge queries
    /// (sections, tables, links, link verification) and never runs procedural shell steps.
    /// </summary>
    public Task<MarkdownCrystalRunResult> QueryKnowledgeOnlyAsync(MarkdownCrystalRunRequest request, CancellationToken ct = default)
        => RunCoreAsync(request, knowledgeOnly: true, ct);

    private async Task<MarkdownCrystalRunResult> RunCoreAsync(
        MarkdownCrystalRunRequest request,
        bool knowledgeOnly,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(request.RepositoryRoot) || !Directory.Exists(request.RepositoryRoot))
        {
            return new MarkdownCrystalRunResult
            {
                Ok = false,
                Status = MarkdownCrystalRunStatus.Invalid,
                Error = "A valid repository root is required.",
                ElapsedMs = sw.ElapsedMilliseconds,
                LlmTokens = 0,
            };
        }

        var repoRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.RepositoryRoot));
        var protectedPaths = _policy.ProtectedPaths;

        MarkdownCrystalDocument? doc = null;
        var compiledOnFirstUse = false;
        var recompiledBecauseStale = false;

        // 1. Resolve target Crystal by name or markdownFile.
        string? resolvedRequestedMarkdownRel = null;
        if (!string.IsNullOrWhiteSpace(request.MarkdownFile))
        {
            if (!MarkdownCrystalSecurity.TryResolveConfinedPath(
                    repoRoot, request.MarkdownFile, protectedPaths,
                    out _, out var relPath, out var resolveError))
            {
                return new MarkdownCrystalRunResult
                {
                    Ok = false,
                    Status = MarkdownCrystalRunStatus.Invalid,
                    Name = request.Name,
                    SourceFile = request.MarkdownFile,
                    Error = resolveError ?? $"Path '{request.MarkdownFile}' is outside the repository or blocked.",
                    ElapsedMs = sw.ElapsedMilliseconds,
                    LlmTokens = 0,
                };
            }
            resolvedRequestedMarkdownRel = relPath;
        }

        if (!string.IsNullOrWhiteSpace(request.Name))
        {
            doc = await _store.GetByNameAsync(repoRoot, request.Name.Trim(), ct).ConfigureAwait(false);
            if (doc is not null && resolvedRequestedMarkdownRel is not null)
            {
                var pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                var docSourceNormalized = NormalizeRelativePath(doc.Source.File);
                var reqSourceNormalized = NormalizeRelativePath(resolvedRequestedMarkdownRel);
                if (!string.Equals(docSourceNormalized, reqSourceNormalized, pathComparison))
                {
                    return new MarkdownCrystalRunResult
                    {
                        Ok = false,
                        Status = MarkdownCrystalRunStatus.Invalid,
                        Name = doc.Name,
                        SourceFile = resolvedRequestedMarkdownRel,
                        Kind = doc.Kind,
                        Error = $"Crystal '{doc.Name}' compiles '{doc.Source.File}', which does not match requested markdownFile '{resolvedRequestedMarkdownRel}'.",
                        ElapsedMs = sw.ElapsedMilliseconds,
                        LlmTokens = 0,
                    };
                }
            }
        }

        if (doc is null && resolvedRequestedMarkdownRel is not null)
        {
            doc = await _store.FindBySourceFileAsync(repoRoot, resolvedRequestedMarkdownRel, ct).ConfigureAwait(false);

            // Compile on first use when uncompiled and MarkdownFile is supplied.
            if (doc is null)
            {
                if (!_policy.AutoCompileOnFirstUse)
                {
                    return new MarkdownCrystalRunResult
                    {
                        Ok = false,
                        Status = MarkdownCrystalRunStatus.NotFound,
                        Name = request.Name,
                        SourceFile = resolvedRequestedMarkdownRel,
                        Error = $"No compiled Crystal exists for '{resolvedRequestedMarkdownRel}' and auto-compile on first use is disabled. Run crystals.compile_md first or enable AutoCompileOnFirstUse.",
                        ElapsedMs = sw.ElapsedMilliseconds,
                        LlmTokens = 0,
                    };
                }

                var shouldPersist = await ShouldPersistCompiledCrystalAsync(repoRoot, request, ct).ConfigureAwait(false);
                var (compiledDoc, failureResult) = await TryCompileAndMaybeSaveAsync(
                    repoRoot, resolvedRequestedMarkdownRel, request.Name, protectedPaths, shouldPersist, sw, ct).ConfigureAwait(false);
                if (failureResult is not null) return failureResult;
                doc = compiledDoc!;
                compiledOnFirstUse = true;
            }
        }

        if (doc is null)
        {
            return new MarkdownCrystalRunResult
            {
                Ok = false,
                Status = MarkdownCrystalRunStatus.NotFound,
                Name = request.Name,
                SourceFile = request.MarkdownFile,
                Error = $"Crystal '{request.Name ?? request.MarkdownFile ?? "(unspecified)"}' was not found.",
                ElapsedMs = sw.ElapsedMilliseconds,
                LlmTokens = 0,
            };
        }

        // 2. Freshness gate on EVERY run BEFORE executing anything.
        var freshness = CheckFreshness(doc, repoRoot, protectedPaths);
        if (freshness.Status == MarkdownCrystalFreshnessStatus.SourceMissing)
        {
            return new MarkdownCrystalRunResult
            {
                Ok = false,
                Status = MarkdownCrystalRunStatus.SourceMissing,
                Name = doc.Name,
                SourceFile = doc.Source.File,
                Kind = doc.Kind,
                Freshness = freshness,
                Error = freshness.Reason,
                CompiledOnFirstUse = compiledOnFirstUse,
                ElapsedMs = sw.ElapsedMilliseconds,
                LlmTokens = 0,
            };
        }

        if (freshness.Status == MarkdownCrystalFreshnessStatus.InvalidSource)
        {
            return new MarkdownCrystalRunResult
            {
                Ok = false,
                Status = MarkdownCrystalRunStatus.Invalid,
                Name = doc.Name,
                SourceFile = doc.Source.File,
                Kind = doc.Kind,
                Freshness = freshness,
                Error = freshness.Reason,
                CompiledOnFirstUse = compiledOnFirstUse,
                ElapsedMs = sw.ElapsedMilliseconds,
                LlmTokens = 0,
            };
        }

        if (freshness.Status == MarkdownCrystalFreshnessStatus.Stale)
        {
            var isReadOnlyKnowledge = string.Equals(doc.Kind, MarkdownCrystalKinds.Knowledge, StringComparison.OrdinalIgnoreCase) && !doc.Writes;
            // Read-only query_md never lets RecompileIfStale override AutoCompileOnFirstUse == false.
            var canRecompileStale = isReadOnlyKnowledge
                && (knowledgeOnly
                    ? _policy.AutoCompileOnFirstUse
                    : (_policy.AutoCompileOnFirstUse || request.RecompileIfStale));
            if (canRecompileStale)
            {
                var shouldPersist = await ShouldPersistCompiledCrystalAsync(repoRoot, request, ct).ConfigureAwait(false);
                var (recompiledDoc, failureResult) = await TryCompileAndMaybeSaveAsync(
                    repoRoot, doc.Source.File, doc.Name, protectedPaths, shouldPersist, sw, ct).ConfigureAwait(false);
                if (failureResult is not null)
                    return failureResult with { Freshness = freshness };

                doc = recompiledDoc!;
                freshness = CheckFreshness(doc, repoRoot, protectedPaths);
                if (!freshness.IsFresh)
                {
                    return new MarkdownCrystalRunResult
                    {
                        Ok = false,
                        Status = MarkdownCrystalRunStatus.StaleSource,
                        Name = doc.Name,
                        SourceFile = doc.Source.File,
                        Kind = doc.Kind,
                        Freshness = freshness,
                        Error = freshness.Reason ?? $"Crystal '{doc.Name}' remained stale after recompilation.",
                        ElapsedMs = sw.ElapsedMilliseconds,
                        LlmTokens = 0,
                    };
                }
                recompiledBecauseStale = true;
            }
            else
            {
                return new MarkdownCrystalRunResult
                {
                    Ok = false,
                    Status = MarkdownCrystalRunStatus.StaleSource,
                    Name = doc.Name,
                    SourceFile = doc.Source.File,
                    Kind = doc.Kind,
                    Freshness = freshness,
                    Error = freshness.Reason ?? $"Crystal '{doc.Name}' is stale compared to '{doc.Source.File}'.",
                    CompiledOnFirstUse = compiledOnFirstUse,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    LlmTokens = 0,
                };
            }
        }

        // 3. Defense-in-depth Zero-Secret check on the active document before execution.
        if (MarkdownCrystalSecurity.TryFindSecret(doc, out var secretLoc, out var secretReason))
        {
            return new MarkdownCrystalRunResult
            {
                Ok = false,
                Status = MarkdownCrystalRunStatus.SecretDetected,
                Name = doc.Name,
                SourceFile = doc.Source.File,
                Kind = doc.Kind,
                Freshness = freshness,
                Error = $"Secret detected in Crystal '{doc.Name}' at {secretLoc} ({secretReason}).",
                CompiledOnFirstUse = compiledOnFirstUse,
                RecompiledBecauseStale = recompiledBecauseStale,
                ElapsedMs = sw.ElapsedMilliseconds,
                LlmTokens = 0,
            };
        }

        var contentSha256 = MarkdownCrystalJson.ComputeContentSha256(doc);

        // 4. Execute Knowledge Crystal (or read-only Knowledge query).
        if (knowledgeOnly || string.Equals(doc.Kind, MarkdownCrystalKinds.Knowledge, StringComparison.OrdinalIgnoreCase))
        {
            return ExecuteKnowledge(
                doc, repoRoot, protectedPaths, request, freshness, contentSha256,
                compiledOnFirstUse, recompiledBecauseStale, sw);
        }

        // 5. Execute Procedural Steps Crystal.
        if (string.Equals(doc.Kind, MarkdownCrystalKinds.Steps, StringComparison.OrdinalIgnoreCase))
        {
            return await ExecuteStepsAsync(
                doc, repoRoot, protectedPaths, request, freshness, contentSha256,
                compiledOnFirstUse, recompiledBecauseStale, sw, ct).ConfigureAwait(false);
        }

        return new MarkdownCrystalRunResult
        {
            Ok = false,
            Status = MarkdownCrystalRunStatus.Invalid,
            Name = doc.Name,
            SourceFile = doc.Source.File,
            Kind = doc.Kind,
            Freshness = freshness,
            ContentSha256 = contentSha256,
            Error = $"Unsupported Crystal kind '{doc.Kind}'.",
            ElapsedMs = sw.ElapsedMilliseconds,
            LlmTokens = 0,
        };
    }

    private static string NormalizeRelativePath(string path)
        => path.Trim().Replace('\\', '/').TrimStart('.').TrimStart('/');

    private async Task<CodingPermissionPolicy> ResolvePermissionPolicyAsync(string repoRoot, CancellationToken ct)
    {
        var ambient = _ambientPermissionPolicyProvider?.Invoke();
        CodingPermissionPolicy? resolved = _permissionPolicyResolver is not null
            ? await _permissionPolicyResolver(repoRoot, ct).ConfigureAwait(false)
            : null;

        if (ambient is not null && resolved is not null)
        {
            return new CodingPermissionPolicy
            {
                Mode = CodingPermissionPolicy.Stricter(ambient.Mode, resolved.Mode),
                Deny = ambient.Deny.Concat(resolved.Deny).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                Allow = ambient.Allow.Intersect(resolved.Allow, StringComparer.OrdinalIgnoreCase).ToArray(),
            };
        }

        return ambient ?? resolved ?? CodingPermissionPolicy.AutoNoRules;
    }

    private async Task<bool> ShouldPersistCompiledCrystalAsync(
        string repoRoot,
        MarkdownCrystalRunRequest request,
        CancellationToken ct)
    {
        if (!request.PersistIfCompiled)
            return false;
        if (_isPlanModeProvider?.Invoke() == true)
            return false;

        var permissionPolicy = await ResolvePermissionPolicyAsync(repoRoot, ct).ConfigureAwait(false);
        var decision = permissionPolicy.Decide(MarkdownCrystalTools.CompileMdToolId, ToolSideEffect.WritesLocal);
        if (decision.Verdict == CodingPermissionVerdict.Deny)
            return false;
        if (decision.Verdict == CodingPermissionVerdict.Ask && !request.IsUserInitiated)
            return false;
        return true;
    }

    private async Task<(MarkdownCrystalDocument? Doc, MarkdownCrystalRunResult? Failure)> TryCompileAndMaybeSaveAsync(
        string repoRoot,
        string relPath,
        string? explicitName,
        IReadOnlyList<string>? protectedPaths,
        bool persistToDisk,
        Stopwatch sw,
        CancellationToken ct)
    {
        try
        {
            var compiled = MarkdownCrystalCompiler.CompileFile(repoRoot, relPath, explicitName, protectedPaths);
            if (!persistToDisk)
                return (compiled, null);
            var saved = await _store.SaveAsync(repoRoot, compiled, ct).ConfigureAwait(false);
            return (saved, null);
        }
        catch (FileNotFoundException ex)
        {
            return (null, new MarkdownCrystalRunResult
            {
                Ok = false,
                Status = MarkdownCrystalRunStatus.SourceMissing,
                Name = explicitName,
                SourceFile = relPath,
                Error = ex.Message,
                ElapsedMs = sw.ElapsedMilliseconds,
                LlmTokens = 0,
            });
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Secret detected", StringComparison.OrdinalIgnoreCase))
        {
            return (null, new MarkdownCrystalRunResult
            {
                Ok = false,
                Status = MarkdownCrystalRunStatus.SecretDetected,
                Name = explicitName,
                SourceFile = relPath,
                Error = ex.Message,
                ElapsedMs = sw.ElapsedMilliseconds,
                LlmTokens = 0,
            });
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return (null, new MarkdownCrystalRunResult
            {
                Ok = false,
                Status = MarkdownCrystalRunStatus.Invalid,
                Name = explicitName,
                SourceFile = relPath,
                Error = ex.Message,
                ElapsedMs = sw.ElapsedMilliseconds,
                LlmTokens = 0,
            });
        }
    }

    private static MarkdownCrystalRunResult ExecuteKnowledge(
        MarkdownCrystalDocument doc,
        string repoRoot,
        IReadOnlyList<string>? protectedPaths,
        MarkdownCrystalRunRequest request,
        MarkdownCrystalFreshness freshness,
        string contentSha256,
        bool compiledOnFirstUse,
        bool recompiledBecauseStale,
        Stopwatch sw)
    {
        var data = doc.Data;

        // Mode 1: Verify all extracted local links exist inside repoRoot.
        if (request.VerifyLinks)
        {
            var verifiedCount = 0;
            var missing = new List<MarkdownCrystalMissingLink>();

            foreach (var link in data.Links)
            {
                if (!MarkdownCrystalSecurity.TryResolveConfinedPath(
                        repoRoot, link.Path, protectedPaths,
                        out var physical, out _, out var err))
                {
                    missing.Add(new MarkdownCrystalMissingLink(link.Path, link.Label, link.Section, err ?? "Blocked or outside repository"));
                    continue;
                }

                if (File.Exists(physical) || Directory.Exists(physical))
                    verifiedCount++;
                else
                    missing.Add(new MarkdownCrystalMissingLink(link.Path, link.Label, link.Section, "Not found on disk"));
            }

            var ok = missing.Count == 0;
            var summary = ok
                ? $"All {verifiedCount} linked files in {data.SourceFile} verified on disk"
                : $"Found {missing.Count} missing link(s) out of {data.Links.Count} in {data.SourceFile}";

            return new MarkdownCrystalRunResult
            {
                Ok = ok,
                Status = ok ? MarkdownCrystalRunStatus.Succeeded : MarkdownCrystalRunStatus.CheckFailed,
                Name = doc.Name,
                SourceFile = doc.Source.File,
                Kind = doc.Kind,
                Summary = summary,
                Error = ok ? null : summary,
                CompiledOnFirstUse = compiledOnFirstUse,
                RecompiledBecauseStale = recompiledBecauseStale,
                Freshness = freshness,
                ElapsedMs = sw.ElapsedMilliseconds,
                LlmTokens = 0,
                VerifiedLinkCount = verifiedCount,
                MissingLinks = missing,
                ContentSha256 = contentSha256,
            };
        }

        // Mode 2: Filter by section id or heading.
        var sectionArg = request.Section?.Trim();
        if (!string.IsNullOrEmpty(sectionArg))
        {
            var matchedSections = data.Sections
                .Where(s => s.Id.Contains(sectionArg, StringComparison.OrdinalIgnoreCase)
                            || s.Heading.Contains(sectionArg, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            var matchedTopics = new List<MarkdownCrystalMatchedTopic>();
            foreach (var tbl in data.Tables)
            {
                if (!tbl.Key.Contains(sectionArg, StringComparison.OrdinalIgnoreCase)
                    && !(tbl.Heading?.Contains(sectionArg, StringComparison.OrdinalIgnoreCase) ?? false))
                    continue;

                if (tbl.KeyValueRows is not null)
                {
                    foreach (var (k, v) in tbl.KeyValueRows)
                        matchedTopics.Add(new MarkdownCrystalMatchedTopic(10, tbl.Key, k, v, null, ExtractLocalPathsFromText(v)));
                }
                else if (tbl.Rows is not null)
                {
                    foreach (var row in tbl.Rows)
                    {
                        var text = string.Join(' ', row.Values);
                        matchedTopics.Add(new MarkdownCrystalMatchedTopic(10, tbl.Key, null, null, row, ExtractLocalPathsFromText(text)));
                    }
                }
            }

            var matchedLinks = data.Links
                .Where(l => l.Section.Contains(sectionArg, StringComparison.OrdinalIgnoreCase))
                .Select(static l => l.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (matchedSections.Length == 0 && matchedTopics.Count == 0)
            {
                var available = string.Join(", ", data.Sections.Select(static s => s.Id));
                return new MarkdownCrystalRunResult
                {
                    Ok = false,
                    Status = MarkdownCrystalRunStatus.NotFound,
                    Name = doc.Name,
                    SourceFile = doc.Source.File,
                    Kind = doc.Kind,
                    Summary = $"No section matching '{sectionArg}' in {data.SourceFile}",
                    Error = $"No section matching '{sectionArg}' in {data.SourceFile}. Available sections: {available}",
                    CompiledOnFirstUse = compiledOnFirstUse,
                    RecompiledBecauseStale = recompiledBecauseStale,
                    Freshness = freshness,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    LlmTokens = 0,
                    ContentSha256 = contentSha256,
                };
            }

            return new MarkdownCrystalRunResult
            {
                Ok = true,
                Status = MarkdownCrystalRunStatus.Succeeded,
                Name = doc.Name,
                SourceFile = doc.Source.File,
                Kind = doc.Kind,
                Summary = $"Loaded {matchedSections.Length} section(s) and {matchedTopics.Count} table row(s) matching '{sectionArg}' from {data.SourceFile}",
                CompiledOnFirstUse = compiledOnFirstUse,
                RecompiledBecauseStale = recompiledBecauseStale,
                Freshness = freshness,
                ElapsedMs = sw.ElapsedMilliseconds,
                LlmTokens = 0,
                Sections = matchedSections,
                MatchedTopics = matchedTopics,
                RecommendedFiles = matchedLinks,
                ContentSha256 = contentSha256,
            };
        }

        // Mode 3: Ranked keyword query across tables, sections, and links.
        var query = request.Query?.Trim();
        if (!string.IsNullOrEmpty(query))
        {
            var lowerQuery = query.ToLowerInvariant();
            var terms = QuerySplitRegex().Split(lowerQuery)
                .Where(static word => word.Length > 0 && !QueryStopWords.Contains(word))
                .ToHashSet(StringComparer.Ordinal);

            static HashSet<string> TokenizeWords(string? text)
            {
                if (string.IsNullOrWhiteSpace(text)) return [];
                var set = new HashSet<string>(StringComparer.Ordinal);
                foreach (var w in QuerySplitRegex().Split(text.ToLowerInvariant()))
                {
                    if (w.Length > 0) set.Add(w);
                }
                return set;
            }

            // Parameter-free Otsu (1979) 1D variance-maximizing threshold over all N items in the document
            // (including zero-score non-matches). Separates the high-IDF signal cluster from background noise
            // without any arbitrary count cap or tunable magic cutoff.
            static double ComputeOtsuThreshold(double[] allScores)
            {
                if (allScores.Length == 0) return double.PositiveInfinity;
                var distinct = allScores.Distinct().OrderBy(static s => s).ToArray();
                if (distinct.Length <= 1) return distinct[0];

                var n = (double)allScores.Length;
                var bestVar = -1.0;
                var bestThreshold = distinct[1];
                for (var idx = 1; idx < distinct.Length; idx++)
                {
                    var t = distinct[idx];
                    var lowCount = 0;
                    var lowSum = 0.0;
                    var highCount = 0;
                    var highSum = 0.0;
                    foreach (var s in allScores)
                    {
                        if (s < t) { lowCount++; lowSum += s; }
                        else { highCount++; highSum += s; }
                    }
                    if (lowCount == 0 || highCount == 0) continue;
                    var w0 = lowCount / n;
                    var w1 = highCount / n;
                    var diff = (lowSum / lowCount) - (highSum / highCount);
                    var betweenVar = w0 * w1 * diff * diff;
                    if (betweenVar > bestVar)
                    {
                        bestVar = betweenVar;
                        bestThreshold = t;
                    }
                }
                return bestThreshold;
            }

            List<(int Index, int ScaledScore)> RankByIdfOtsu(IReadOnlyList<(string LowerText, HashSet<string> Words)> corpus)
            {
                var n = corpus.Count;
                if (n == 0) return [];

                var scores = new double[n];
                if (terms.Count == 0)
                {
                    for (var idx = 0; idx < n; idx++)
                    {
                        if (corpus[idx].Words.Contains(lowerQuery))
                            scores[idx] = 1.0;
                    }
                }
                else
                {
                    var idf = new Dictionary<string, double>(terms.Count, StringComparer.Ordinal);
                    var totalPresentIdf = 0.0;
                    foreach (var term in terms)
                    {
                        var df = 0;
                        for (var idx = 0; idx < n; idx++)
                        {
                            if (corpus[idx].Words.Contains(term)) df++;
                        }
                        if (df > 0)
                        {
                            var weight = Math.Log((n + 2.0) / (df + 1.0));
                            idf[term] = weight;
                            totalPresentIdf += weight;
                        }
                    }

                    if (idf.Count == 0) return [];

                    for (var idx = 0; idx < n; idx++)
                    {
                        var words = corpus[idx].Words;
                        var sum = 0.0;
                        foreach (var (term, weight) in idf)
                        {
                            if (words.Contains(term)) sum += weight;
                        }
                        if (sum > 0 && corpus[idx].LowerText.Contains(lowerQuery, StringComparison.Ordinal))
                            sum += totalPresentIdf;
                        scores[idx] = sum;
                    }
                }

                var minPositive = double.PositiveInfinity;
                foreach (var s in scores)
                {
                    if (s > 0 && s < minPositive) minPositive = s;
                }
                if (double.IsPositiveInfinity(minPositive)) return [];

                var cutoff = Math.Max(ComputeOtsuThreshold(scores), minPositive);
                var kept = new List<(int Index, int ScaledScore)>();
                for (var idx = 0; idx < n; idx++)
                {
                    if (scores[idx] >= cutoff)
                        kept.Add((idx, Math.Max(1, (int)Math.Round(scores[idx] * 100.0))));
                }
                kept.Sort(static (a, b) => b.ScaledScore.CompareTo(a.ScaledScore));
                return kept;
            }

            var recommendedOrdered = new List<string>();
            var recommendedSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddRecommended(string path)
            {
                if (!string.IsNullOrWhiteSpace(path) && recommendedSeen.Add(path))
                    recommendedOrdered.Add(path);
            }

            var topicCandidates = new List<(string Table, string? Area, string? Detail, IReadOnlyDictionary<string, string>? Row, IReadOnlyList<string> Files, string LowerText, HashSet<string> Words)>();
            foreach (var tbl in data.Tables)
            {
                if (tbl.KeyValueRows is not null)
                {
                    foreach (var (k, v) in tbl.KeyValueRows)
                    {
                        var text = $"{k} {v}";
                        topicCandidates.Add((tbl.Key, k, v, null, ExtractLocalPathsFromText(v), text.ToLowerInvariant(), TokenizeWords(text)));
                    }
                }
                else if (tbl.Rows is not null)
                {
                    foreach (var row in tbl.Rows)
                    {
                        var text = string.Join(' ', row.Values);
                        topicCandidates.Add((tbl.Key, null, null, row, ExtractLocalPathsFromText(text), text.ToLowerInvariant(), TokenizeWords(text)));
                    }
                }
            }

            // Structured fenced blocks are already indexed by the compiler. Return matching
            // values with their keys so facts stored in configuration survive a Markdown query.
            void AddFieldCandidate(string block, string key, string value)
            {
                var text = $"{block} {key} {value}";
                topicCandidates.Add((block, key, value, null, [], text.ToLowerInvariant(), TokenizeWords(text)));
            }
            if (data.YamlBlocks is not null)
                foreach (var (block, fields) in data.YamlBlocks)
                    foreach (var (key, value) in fields)
                        AddFieldCandidate(block, key, value);

            if (data.JsonBlocks is not null)
                foreach (var (block, json) in data.JsonBlocks)
                {
                    try
                    {
                        using var parsed = JsonDocument.Parse(json);
                        if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var field in parsed.RootElement.EnumerateObject())
                                AddFieldCandidate(block, field.Name, field.Value.ToString());
                        }
                        else
                        {
                            AddFieldCandidate(block, block, parsed.RootElement.ToString());
                        }
                    }
                    catch (JsonException)
                    {
                        // Skip malformed structured data in manually edited crystals.
                        continue;
                    }
                }

            var rankedTopics = RankByIdfOtsu(topicCandidates.Select(static c => (c.LowerText, c.Words)).ToArray());
            var topTopics = rankedTopics
                .Select(r =>
                {
                    var c = topicCandidates[r.Index];
                    return new MarkdownCrystalMatchedTopic(r.ScaledScore, c.Table, c.Area, c.Detail, c.Row, c.Files);
                })
                .ToArray();
            foreach (var t in topTopics)
                foreach (var f in t.Files)
                    AddRecommended(f);

            var ruleCandidates = new List<(string Section, string Text, IReadOnlyList<string> Files, string LowerText, HashSet<string> Words)>();
            var seenRuleText = new HashSet<string>(StringComparer.Ordinal);
            foreach (var sec in data.Sections)
            {
                foreach (var item in sec.Items.SelectMany(QueryPassages))
                {
                    if (!seenRuleText.Add(item)) continue;
                    var combined = $"{sec.Heading} {item}";
                    ruleCandidates.Add((sec.Heading, item, ExtractLocalPathsFromText(item), combined.ToLowerInvariant(), TokenizeWords(combined)));
                }
            }

            var rankedRules = RankByIdfOtsu(ruleCandidates.Select(static c => (c.LowerText, c.Words)).ToArray());
            var topRules = rankedRules
                .Select(r =>
                {
                    var c = ruleCandidates[r.Index];
                    return new MarkdownCrystalMatchedRule(r.ScaledScore, c.Section, c.Text, c.Files);
                })
                .ToArray();
            foreach (var r in topRules)
                foreach (var f in r.Files)
                    AddRecommended(f);

            var linkCandidates = data.Links
                .Select(l =>
                {
                    var text = $"{l.Label} {l.Path} {l.Section}";
                    return (Link: l, LowerText: text.ToLowerInvariant(), Words: TokenizeWords(text));
                })
                .ToArray();
            foreach (var r in RankByIdfOtsu(linkCandidates.Select(static c => (c.LowerText, c.Words)).ToArray()))
                AddRecommended(linkCandidates[r.Index].Link.Path);

            var recommendedFiles = recommendedOrdered.ToArray();

            return new MarkdownCrystalRunResult
            {
                Ok = true,
                Status = MarkdownCrystalRunStatus.Succeeded,
                Name = doc.Name,
                SourceFile = doc.Source.File,
                Kind = doc.Kind,
                Summary = $"Matched {topTopics.Length} topic(s), {topRules.Length} rule(s), and {recommendedFiles.Length} file(s).",
                CompiledOnFirstUse = compiledOnFirstUse,
                RecompiledBecauseStale = recompiledBecauseStale,
                Freshness = freshness,
                ElapsedMs = sw.ElapsedMilliseconds,
                LlmTokens = 0,
                MatchedTopics = topTopics,
                MatchedRules = topRules,
                RecommendedFiles = recommendedFiles,
                ContentSha256 = contentSha256,
            };
        }

        // Mode 4: Document overview.
        return new MarkdownCrystalRunResult
        {
            Ok = true,
            Status = MarkdownCrystalRunStatus.Succeeded,
            Name = doc.Name,
            SourceFile = doc.Source.File,
            Kind = doc.Kind,
            Summary = $"{data.Title} ({data.Sections.Count} sections, {data.Tables.Count} tables, {data.Links.Count} links)",
            CompiledOnFirstUse = compiledOnFirstUse,
            RecompiledBecauseStale = recompiledBecauseStale,
            Freshness = freshness,
            ElapsedMs = sw.ElapsedMilliseconds,
            LlmTokens = 0,
            Sections = data.Sections,
            RecommendedFiles = data.Links.Select(static l => l.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            ContentSha256 = contentSha256,
        };
    }

    private async Task<MarkdownCrystalRunResult> ExecuteStepsAsync(
        MarkdownCrystalDocument doc,
        string repoRoot,
        IReadOnlyList<string>? protectedPaths,
        MarkdownCrystalRunRequest request,
        MarkdownCrystalFreshness freshness,
        string contentSha256,
        bool compiledOnFirstUse,
        bool recompiledBecauseStale,
        Stopwatch sw,
        CancellationToken ct)
    {
        // 1. Approval gate for procedural Crystals (must approve exact content SHA-256).
        var isApproved = await _store.IsApprovedAsync(repoRoot, doc.Name, contentSha256, ct).ConfigureAwait(false);
        if (!isApproved)
        {
            return new MarkdownCrystalRunResult
            {
                Ok = false,
                Status = MarkdownCrystalRunStatus.NotApproved,
                Name = doc.Name,
                SourceFile = doc.Source.File,
                Kind = doc.Kind,
                Freshness = freshness,
                ContentSha256 = contentSha256,
                RequiresApproval = true,
                CompiledOnFirstUse = compiledOnFirstUse,
                RecompiledBecauseStale = recompiledBecauseStale,
                Error = $"Procedural Crystal '{doc.Name}' (content {contentSha256[..12]}...) requires approval before execution.",
                ElapsedMs = sw.ElapsedMilliseconds,
                LlmTokens = 0,
            };
        }

        // 2. Confirmation gate (explicit confirm=true OR autonomous execution of a mutating writes=true crystal).
        if (doc.Confirm && !request.Confirmed)
        {
            return new MarkdownCrystalRunResult
            {
                Ok = false,
                Status = MarkdownCrystalRunStatus.ConfirmationRequired,
                Name = doc.Name,
                SourceFile = doc.Source.File,
                Kind = doc.Kind,
                Freshness = freshness,
                ContentSha256 = contentSha256,
                CompiledOnFirstUse = compiledOnFirstUse,
                RecompiledBecauseStale = recompiledBecauseStale,
                Error = $"Crystal '{doc.Name}' requires explicit confirmation before execution.",
                ElapsedMs = sw.ElapsedMilliseconds,
                LlmTokens = 0,
            };
        }

        if (doc.Writes && !request.Confirmed && !request.IsUserInitiated)
        {
            return new MarkdownCrystalRunResult
            {
                Ok = false,
                Status = MarkdownCrystalRunStatus.ConfirmationRequired,
                Name = doc.Name,
                SourceFile = doc.Source.File,
                Kind = doc.Kind,
                Freshness = freshness,
                ContentSha256 = contentSha256,
                CompiledOnFirstUse = compiledOnFirstUse,
                RecompiledBecauseStale = recompiledBecauseStale,
                Error = $"Mutating procedural Crystal '{doc.Name}' requires explicit confirmation or user initiation before execution.",
                ElapsedMs = sw.ElapsedMilliseconds,
                LlmTokens = 0,
            };
        }

        // 3. Validate supplied arguments, default values, path confinement, and required inputs.
        var supplied = request.Arguments ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var resolvedInputs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, spec) in doc.Inputs)
        {
            string? valueToValidate = null;
            if (supplied.TryGetValue(name, out var val) && !string.IsNullOrEmpty(val))
            {
                valueToValidate = val;
            }
            else if (!string.IsNullOrEmpty(spec.DefaultValue))
            {
                valueToValidate = spec.DefaultValue;
            }
            else if (spec.Required)
            {
                return new MarkdownCrystalRunResult
                {
                    Ok = false,
                    Status = MarkdownCrystalRunStatus.Invalid,
                    Name = doc.Name,
                    SourceFile = doc.Source.File,
                    Kind = doc.Kind,
                    Freshness = freshness,
                    ContentSha256 = contentSha256,
                    Error = $"Missing required input '{name}' for Crystal '{doc.Name}'.",
                    ElapsedMs = sw.ElapsedMilliseconds,
                    LlmTokens = 0,
                };
            }

            if (valueToValidate is null)
                continue;

            if (MarkdownCrystalSecurity.ContainsSecret(valueToValidate))
            {
                return new MarkdownCrystalRunResult
                {
                    Ok = false,
                    Status = MarkdownCrystalRunStatus.SecretDetected,
                    Name = doc.Name,
                    SourceFile = doc.Source.File,
                    Kind = doc.Kind,
                    Freshness = freshness,
                    ContentSha256 = contentSha256,
                    Error = $"Input '{name}' contains a credential literal.",
                    ElapsedMs = sw.ElapsedMilliseconds,
                    LlmTokens = 0,
                };
            }

            var inputErr = ValidateInputValue(name, valueToValidate, spec, repoRoot, protectedPaths);
            if (inputErr is not null)
            {
                return new MarkdownCrystalRunResult
                {
                    Ok = false,
                    Status = MarkdownCrystalRunStatus.Invalid,
                    Name = doc.Name,
                    SourceFile = doc.Source.File,
                    Kind = doc.Kind,
                    Freshness = freshness,
                    ContentSha256 = contentSha256,
                    Error = inputErr,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    LlmTokens = 0,
                };
            }

            resolvedInputs[name] = valueToValidate;
        }

        // 4. Resolve live CodingPermissionPolicy and authorize EVERY step + verify no unresolved input placeholders before running anything.
        var permissionPolicy = await ResolvePermissionPolicyAsync(repoRoot, ct).ConfigureAwait(false);
        foreach (var step in doc.Steps)
        {
            var boundPath = step.Path is null ? null : SubstituteInputs(step.Path, resolvedInputs);
            var boundCmd = step.Command is null ? null : SubstituteInputs(step.Command, resolvedInputs);
            var boundArgs = (step.Arguments ?? []).Select(a => SubstituteInputs(a, resolvedInputs)).ToArray();

            if (HasUnresolvedInputPlaceholder(boundPath)
                || HasUnresolvedInputPlaceholder(boundCmd)
                || boundArgs.Any(HasUnresolvedInputPlaceholder))
            {
                return new MarkdownCrystalRunResult
                {
                    Ok = false,
                    Status = MarkdownCrystalRunStatus.Invalid,
                    Name = doc.Name,
                    SourceFile = doc.Source.File,
                    Kind = doc.Kind,
                    Freshness = freshness,
                    ContentSha256 = contentSha256,
                    CompiledOnFirstUse = compiledOnFirstUse,
                    RecompiledBecauseStale = recompiledBecauseStale,
                    Error = $"Step '{step.SaveAs}' contains an unresolved input placeholder after binding.",
                    ElapsedMs = sw.ElapsedMilliseconds,
                    LlmTokens = 0,
                };
            }

            if (!TryClassifyStepPermission(step, boundArgs, out var policyToolId, out var policySideEffect))
            {
                var unsupportedErr = $"Unsupported step tool '{step.Tool}' in step '{step.SaveAs}'.";
                return BuildStepFailure(doc, freshness, contentSha256, compiledOnFirstUse, recompiledBecauseStale, [], unsupportedErr, sw);
            }

            var decision = permissionPolicy.Decide(policyToolId, policySideEffect);
            if (decision.Verdict == CodingPermissionVerdict.Deny)
            {
                return new MarkdownCrystalRunResult
                {
                    Ok = false,
                    Status = MarkdownCrystalRunStatus.NotApproved,
                    Name = doc.Name,
                    SourceFile = doc.Source.File,
                    Kind = doc.Kind,
                    Freshness = freshness,
                    ContentSha256 = contentSha256,
                    CompiledOnFirstUse = compiledOnFirstUse,
                    RecompiledBecauseStale = recompiledBecauseStale,
                    Error = $"Permission policy denied step '{step.SaveAs}' ({policyToolId}): {decision.Reason}",
                    ElapsedMs = sw.ElapsedMilliseconds,
                    LlmTokens = 0,
                };
            }
            if (decision.Verdict == CodingPermissionVerdict.Ask && !request.IsUserInitiated)
            {
                return new MarkdownCrystalRunResult
                {
                    Ok = false,
                    Status = MarkdownCrystalRunStatus.NotApproved,
                    Name = doc.Name,
                    SourceFile = doc.Source.File,
                    Kind = doc.Kind,
                    Freshness = freshness,
                    ContentSha256 = contentSha256,
                    RequiresApproval = true,
                    CompiledOnFirstUse = compiledOnFirstUse,
                    RecompiledBecauseStale = recompiledBecauseStale,
                    Error = $"Permission policy requires interactive approval for step '{step.SaveAs}' ({policyToolId}): {decision.Reason}",
                    ElapsedMs = sw.ElapsedMilliseconds,
                    LlmTokens = 0,
                };
            }
        }

        // 5. Precondition checks (fileExists, dirExists, envSet).
        foreach (var chk in doc.Checks)
        {
            if (!string.IsNullOrWhiteSpace(chk.FileExists))
            {
                if (!MarkdownCrystalSecurity.TryResolveConfinedPath(
                        repoRoot, chk.FileExists, protectedPaths, out var phys, out _, out var err)
                    || !File.Exists(phys))
                {
                    return new MarkdownCrystalRunResult
                    {
                        Ok = false,
                        Status = MarkdownCrystalRunStatus.CheckFailed,
                        Name = doc.Name,
                        SourceFile = doc.Source.File,
                        Kind = doc.Kind,
                        Freshness = freshness,
                        ContentSha256 = contentSha256,
                        Error = err ?? $"Precondition fileExists failed: '{chk.FileExists}' not found.",
                        ElapsedMs = sw.ElapsedMilliseconds,
                        LlmTokens = 0,
                    };
                }
            }
            if (!string.IsNullOrWhiteSpace(chk.DirExists))
            {
                if (!MarkdownCrystalSecurity.TryResolveConfinedPath(
                        repoRoot, chk.DirExists, protectedPaths, out var phys, out _, out var err)
                    || !Directory.Exists(phys))
                {
                    return new MarkdownCrystalRunResult
                    {
                        Ok = false,
                        Status = MarkdownCrystalRunStatus.CheckFailed,
                        Name = doc.Name,
                        SourceFile = doc.Source.File,
                        Kind = doc.Kind,
                        Freshness = freshness,
                        ContentSha256 = contentSha256,
                        Error = err ?? $"Precondition dirExists failed: '{chk.DirExists}' not found.",
                        ElapsedMs = sw.ElapsedMilliseconds,
                        LlmTokens = 0,
                    };
                }
            }
            if (!string.IsNullOrWhiteSpace(chk.EnvSet) && !_isEnvPresent(chk.EnvSet))
            {
                return new MarkdownCrystalRunResult
                {
                    Ok = false,
                    Status = MarkdownCrystalRunStatus.CheckFailed,
                    Name = doc.Name,
                    SourceFile = doc.Source.File,
                    Kind = doc.Kind,
                    Freshness = freshness,
                    ContentSha256 = contentSha256,
                    Error = $"Precondition envSet failed: environment variable '{chk.EnvSet}' is not set.",
                    ElapsedMs = sw.ElapsedMilliseconds,
                    LlmTokens = 0,
                };
            }
        }

        // 6. Execute (or dry-run) steps in order.
        var stepTimeout = TimeSpan.FromSeconds(Math.Clamp(request.StepTimeoutSeconds, 5, 300));
        var outputs = new List<MarkdownCrystalStepOutput>(doc.Steps.Count);
        foreach (var step in doc.Steps)
        {
            ct.ThrowIfCancellationRequested();

            if (step.Tool.Equals("readFile", StringComparison.OrdinalIgnoreCase))
            {
                var relPath = SubstituteInputs(step.Path ?? string.Empty, resolvedInputs);
                if (!MarkdownCrystalSecurity.TryResolveConfinedPath(
                        repoRoot, relPath, protectedPaths, out var physical, out _, out var err))
                {
                    outputs.Add(new MarkdownCrystalStepOutput(step.SaveAs, step.Tool, null, false, string.Empty, err));
                    return BuildStepFailure(doc, freshness, contentSha256, compiledOnFirstUse, recompiledBecauseStale, outputs, err ?? "Blocked path.", sw);
                }
                if (request.DryRun)
                {
                    outputs.Add(new MarkdownCrystalStepOutput(step.SaveAs, step.Tool, 0, true, $"[dry-run] readFile {relPath}"));
                    continue;
                }
                if (!File.Exists(physical))
                {
                    var msg = $"File not found: '{relPath}'.";
                    outputs.Add(new MarkdownCrystalStepOutput(step.SaveAs, step.Tool, null, false, string.Empty, msg));
                    return BuildStepFailure(doc, freshness, contentSha256, compiledOnFirstUse, recompiledBecauseStale, outputs, msg, sw);
                }
                if (new FileInfo(physical).Length > MaxReadFileBytes)
                {
                    var msg = $"File '{relPath}' exceeds maximum Crystal read size ({MaxReadFileBytes} bytes).";
                    outputs.Add(new MarkdownCrystalStepOutput(step.SaveAs, step.Tool, null, false, string.Empty, msg));
                    return BuildStepFailure(doc, freshness, contentSha256, compiledOnFirstUse, recompiledBecauseStale, outputs, msg, sw);
                }
                var text = await File.ReadAllTextAsync(physical, Encoding.UTF8, ct).ConfigureAwait(false);
                if (text.Contains('\0'))
                {
                    var msg = $"File '{relPath}' appears to be binary (contains NUL bytes).";
                    outputs.Add(new MarkdownCrystalStepOutput(step.SaveAs, step.Tool, null, false, string.Empty, msg));
                    return BuildStepFailure(doc, freshness, contentSha256, compiledOnFirstUse, recompiledBecauseStale, outputs, msg, sw);
                }
                outputs.Add(new MarkdownCrystalStepOutput(step.SaveAs, step.Tool, 0, true, MarkdownCrystalSecurity.ScrubOutput(text, RedactedMarker)));
                continue;
            }

            if (step.Tool.Equals("listFiles", StringComparison.OrdinalIgnoreCase))
            {
                var relPath = SubstituteInputs(string.IsNullOrWhiteSpace(step.Path) ? "." : step.Path, resolvedInputs);
                if (!MarkdownCrystalSecurity.TryResolveConfinedPath(
                        repoRoot, relPath, protectedPaths, out var physical, out _, out var err, allowRootItself: true))
                {
                    outputs.Add(new MarkdownCrystalStepOutput(step.SaveAs, step.Tool, null, false, string.Empty, err));
                    return BuildStepFailure(doc, freshness, contentSha256, compiledOnFirstUse, recompiledBecauseStale, outputs, err ?? "Blocked path.", sw);
                }
                if (request.DryRun)
                {
                    outputs.Add(new MarkdownCrystalStepOutput(step.SaveAs, step.Tool, 0, true, $"[dry-run] listFiles {relPath}"));
                    continue;
                }
                if (!Directory.Exists(physical))
                {
                    var msg = $"Directory not found: '{relPath}'.";
                    outputs.Add(new MarkdownCrystalStepOutput(step.SaveAs, step.Tool, null, false, string.Empty, msg));
                    return BuildStepFailure(doc, freshness, contentSha256, compiledOnFirstUse, recompiledBecauseStale, outputs, msg, sw);
                }
                var names = new List<string>();
                foreach (var entry in Directory.EnumerateFileSystemEntries(physical).OrderBy(static e => e, StringComparer.OrdinalIgnoreCase))
                {
                    var entryName = Path.GetFileName(entry);
                    if (CodingCrystalPathSecurity.IsBlockedPath(entryName, entry, protectedPaths)) continue;
                    names.Add(entryName);
                    if (names.Count >= MaxListEntries) break;
                }
                outputs.Add(new MarkdownCrystalStepOutput(step.SaveAs, step.Tool, 0, true, string.Join('\n', names)));
                continue;
            }

            if (step.Tool.Equals("git", StringComparison.OrdinalIgnoreCase)
                || step.Tool.Equals("exec", StringComparison.OrdinalIgnoreCase))
            {
                var exe = step.Tool.Equals("git", StringComparison.OrdinalIgnoreCase)
                    ? "git"
                    : (step.Command ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(exe))
                {
                    var msg = $"Step '{step.SaveAs}' is missing an executable command.";
                    outputs.Add(new MarkdownCrystalStepOutput(step.SaveAs, step.Tool, null, false, string.Empty, msg));
                    return BuildStepFailure(doc, freshness, contentSha256, compiledOnFirstUse, recompiledBecauseStale, outputs, msg, sw);
                }

                var materializedArgs = (step.Arguments ?? [])
                    .Select(a => SubstituteInputs(a, resolvedInputs))
                    .ToArray();

                var safetyErr = ValidateStepInvocation(exe, materializedArgs, repoRoot, protectedPaths);
                if (safetyErr is not null)
                {
                    outputs.Add(new MarkdownCrystalStepOutput(step.SaveAs, step.Tool, null, false, string.Empty, safetyErr));
                    return BuildStepFailure(doc, freshness, contentSha256, compiledOnFirstUse, recompiledBecauseStale, outputs, safetyErr, sw);
                }

                if (request.DryRun)
                {
                    var preview = materializedArgs.Length > 0 ? $"{exe} {string.Join(' ', materializedArgs)}" : exe;
                    outputs.Add(new MarkdownCrystalStepOutput(step.SaveAs, step.Tool, 0, true, $"[dry-run] {preview}"));
                    continue;
                }

                int exitCode;
                string stdout;
                string stderr;
                try
                {
                    (exitCode, stdout, stderr) = _processExecutor is not null
                        ? await _processExecutor(exe, materializedArgs, repoRoot, ct).ConfigureAwait(false)
                        : await RunDirectProcessAsync(exe, materializedArgs, repoRoot, stepTimeout, ct).ConfigureAwait(false);
                }
                catch (TimeoutException ex)
                {
                    outputs.Add(new MarkdownCrystalStepOutput(step.SaveAs, step.Tool, -2, false, string.Empty, ex.Message));
                    return BuildStepFailure(doc, freshness, contentSha256, compiledOnFirstUse, recompiledBecauseStale, outputs, ex.Message, sw);
                }

                var scrubbedOut = MarkdownCrystalSecurity.ScrubOutput(stdout ?? string.Empty, RedactedMarker);
                var scrubbedErr = MarkdownCrystalSecurity.ScrubOutput(stderr ?? string.Empty, RedactedMarker);
                var combined = CodingCrystalResultAdapter.CombineStdoutStderr(scrubbedOut, scrubbedErr);

                var stepOk = !step.ExpectedExitCode.HasValue || exitCode == step.ExpectedExitCode.Value;
                outputs.Add(new MarkdownCrystalStepOutput(
                    step.SaveAs,
                    step.Tool,
                    exitCode,
                    stepOk,
                    combined,
                    stepOk ? null : $"Step '{step.SaveAs}' exited with code {exitCode} (expected {step.ExpectedExitCode})."));

                if (!stepOk)
                {
                    return BuildStepFailure(
                        doc, freshness, contentSha256, compiledOnFirstUse, recompiledBecauseStale, outputs,
                        $"Step '{step.SaveAs}' exited with code {exitCode} (expected {step.ExpectedExitCode}).", sw);
                }
                continue;
            }

            var unsupportedStepErr = $"Unsupported step tool '{step.Tool}' in step '{step.SaveAs}'.";
            outputs.Add(new MarkdownCrystalStepOutput(step.SaveAs, step.Tool, null, false, string.Empty, unsupportedStepErr));
            return BuildStepFailure(doc, freshness, contentSha256, compiledOnFirstUse, recompiledBecauseStale, outputs, unsupportedStepErr, sw);
        }

        return new MarkdownCrystalRunResult
        {
            Ok = true,
            Status = MarkdownCrystalRunStatus.Succeeded,
            Name = doc.Name,
            SourceFile = doc.Source.File,
            Kind = doc.Kind,
            Summary = request.DryRun
                ? $"Dry-run validated {outputs.Count} step(s) for '{doc.Name}'."
                : $"Executed {outputs.Count} step(s) for '{doc.Name}' at 0 LLM tokens.",
            CompiledOnFirstUse = compiledOnFirstUse,
            RecompiledBecauseStale = recompiledBecauseStale,
            Freshness = freshness,
            ElapsedMs = sw.ElapsedMilliseconds,
            LlmTokens = 0,
            StepOutputs = outputs,
            ContentSha256 = contentSha256,
        };
    }

    private static bool TryClassifyStepPermission(
        MarkdownCrystalStep step,
        IReadOnlyList<string> materializedArgs,
        out string toolId,
        out ToolSideEffect sideEffect)
    {
        if (step.Tool.Equals("readFile", StringComparison.OrdinalIgnoreCase))
        {
            toolId = "fs.read_file";
            sideEffect = ToolSideEffect.ReadOnly;
            return true;
        }
        if (step.Tool.Equals("listFiles", StringComparison.OrdinalIgnoreCase))
        {
            toolId = "fs.list_files";
            sideEffect = ToolSideEffect.ReadOnly;
            return true;
        }
        if (step.Tool.Equals("git", StringComparison.OrdinalIgnoreCase))
        {
            var sub = FindGitSubcommand(materializedArgs);
            toolId = string.IsNullOrEmpty(sub) ? "git.exec" : $"git.{sub.ToLowerInvariant()}";
            sideEffect = !string.IsNullOrEmpty(sub)
                && ReadOnlyGitSubcommands.Contains(sub)
                && !MarkdownCrystalCompiler.IsMutatingGitSubcommand(sub)
                ? ToolSideEffect.ReadOnly
                : ToolSideEffect.WritesLocal;
            return true;
        }
        if (step.Tool.Equals("exec", StringComparison.OrdinalIgnoreCase))
        {
            toolId = "shell.exec";
            sideEffect = ToolSideEffect.Exec;
            return true;
        }

        toolId = string.Empty;
        sideEffect = ToolSideEffect.Exec;
        return false;
    }

    private static string? FindGitSubcommand(IReadOnlyList<string> args)
        => MarkdownCrystalCompiler.FindGitSubcommand(args);

    private static bool HasUnresolvedInputPlaceholder(string? text)
        => !string.IsNullOrEmpty(text) && InputPlaceholderRegex().IsMatch(text);

    /// <summary>
    /// Hardened structured process invocation validator for Markdown Crystal procedural steps.
    /// Wraps <see cref="CodingCrystalHost.ValidateStructuredShellInvocation"/> and additionally blocks
    /// clustered POSIX shell <c>-c</c> flags (e.g. <c>-lc</c>, <c>-ec</c>), Windows <c>cmd</c> <c>/c</c>/<c>/k</c>/<c>/r</c>
    /// (including attached forms), PowerShell positional scripts (<c>.ps1</c>), and <c>git -c</c> / <c>git submodule foreach</c>.
    /// </summary>
    internal static string? ValidateStepInvocation(
        string fileName,
        IReadOnlyList<string> argList,
        string? repoRoot = null,
        IReadOnlyList<string>? protectedPaths = null)
    {
        var baseErr = CodingCrystalHost.ValidateStructuredShellInvocation(fileName, argList, repoRoot, protectedPaths);
        if (baseErr is not null)
            return baseErr;

        var exeName = Path.GetFileName(fileName.Trim()).ToLowerInvariant();
        if (exeName.EndsWith(".exe", StringComparison.Ordinal)
            || exeName.EndsWith(".cmd", StringComparison.Ordinal)
            || exeName.EndsWith(".bat", StringComparison.Ordinal))
        {
            exeName = exeName[..^4];
        }

        if (exeName is "bash" or "sh" or "zsh" or "dash" or "ksh")
        {
            foreach (var raw in argList)
            {
                var a = raw.Trim();
                if (a.Equals("--command", StringComparison.OrdinalIgnoreCase))
                    return "Shell indirection via POSIX shell (--command) is disallowed in Markdown Crystal steps.";
                if (a.Length >= 2 && a[0] == '-' && a[1] != '-' && a[1..].Contains('c', StringComparison.OrdinalIgnoreCase))
                    return $"Shell indirection via POSIX shell ('{a}') is disallowed in Markdown Crystal steps.";
            }
        }
        else if (exeName == "cmd")
        {
            foreach (var raw in argList)
            {
                var a = raw.Trim();
                if (a.Length >= 2 && (a[0] == '/' || a[0] == '-')
                    && a[1] is 'c' or 'C' or 'k' or 'K' or 'r' or 'R')
                {
                    return $"Shell indirection via cmd.exe ('{a}') is disallowed in Markdown Crystal steps.";
                }
            }
        }
        else if (exeName is "pwsh" or "powershell")
        {
            foreach (var raw in argList)
            {
                var a = raw.Trim();
                if (a.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
                    || a.EndsWith(".psm1", StringComparison.OrdinalIgnoreCase)
                    || a.EndsWith(".psd1", StringComparison.OrdinalIgnoreCase))
                {
                    return $"PowerShell script execution ('{a}') is disallowed in Markdown Crystal steps.";
                }
                if (a.Length > 0 && a[0] != '-' && a[0] != '/')
                {
                    return $"Positional PowerShell command/script argument ('{a}') is disallowed in Markdown Crystal steps.";
                }
            }
        }
        else if (exeName == "git")
        {
            var sawSubmodule = false;
            foreach (var raw in argList)
            {
                var a = raw.Trim();
                if (a.Equals("-c", StringComparison.Ordinal)
                    || (a.StartsWith("-c", StringComparison.Ordinal) && a.Length > 2))
                {
                    return $"Git config override '{a}' is disallowed in Markdown Crystal steps.";
                }
                if (a.Equals("submodule", StringComparison.OrdinalIgnoreCase))
                    sawSubmodule = true;
                else if (sawSubmodule && a.Equals("foreach", StringComparison.OrdinalIgnoreCase))
                    return "Git 'submodule foreach' command execution is disallowed in Markdown Crystal steps.";
            }
        }

        return null;
    }

    private static MarkdownCrystalRunResult BuildStepFailure(
        MarkdownCrystalDocument doc,
        MarkdownCrystalFreshness freshness,
        string contentSha256,
        bool compiledOnFirstUse,
        bool recompiledBecauseStale,
        IReadOnlyList<MarkdownCrystalStepOutput> outputs,
        string error,
        Stopwatch sw) => new()
        {
            Ok = false,
            Status = MarkdownCrystalRunStatus.Failed,
            Name = doc.Name,
            SourceFile = doc.Source.File,
            Kind = doc.Kind,
            Summary = error,
            Error = error,
            CompiledOnFirstUse = compiledOnFirstUse,
            RecompiledBecauseStale = recompiledBecauseStale,
            Freshness = freshness,
            ElapsedMs = sw.ElapsedMilliseconds,
            LlmTokens = 0,
            StepOutputs = outputs,
            ContentSha256 = contentSha256,
        };

    private static string? ValidateInputValue(
        string name,
        string value,
        MarkdownCrystalInputSpec spec,
        string repoRoot,
        IReadOnlyList<string>? protectedPaths)
    {
        if (value.Any(char.IsControl))
            return $"Input '{name}' cannot contain control characters.";
        if (value.Length > 512)
            return $"Input '{name}' exceeds maximum length (512 characters).";
        if (value.StartsWith('-'))
            return $"Input '{name}' cannot start with '-' (flag injection blocked).";
        if (value.StartsWith('/'))
            return $"Input '{name}' cannot start with '/' (switch/root injection blocked).";
        if (value.IndexOfAny(DisallowedInputMetachars) >= 0)
            return $"Input '{name}' cannot contain shell metacharacters (& | ; > < % ` $ or control characters).";
        if (spec.Type.Equals("path", StringComparison.OrdinalIgnoreCase))
        {
            var normalized = value.Replace('\\', '/');
            if (Path.IsPathRooted(value) || normalized.StartsWith('/') || normalized.Split('/').Any(static s => s == ".."))
                return $"Path input '{name}' must be a repository-relative path without '..' traversal.";
            if (!MarkdownCrystalSecurity.TryResolveConfinedPath(
                    repoRoot, value, protectedPaths, out _, out _, out var pathErr, allowRootItself: true))
            {
                return pathErr ?? $"Path input '{name}' targets a blocked, sensitive, or symlinked path.";
            }
        }
        if (spec.Choices is { Count: > 0 } && !spec.Choices.Contains(value, StringComparer.Ordinal))
            return $"Input '{name}' value '{value}' is not among allowed choices.";
        return null;
    }

    private static string SubstituteInputs(string template, IReadOnlyDictionary<string, string> inputs)
    {
        if (string.IsNullOrEmpty(template) || !template.Contains("{{", StringComparison.Ordinal))
            return template;
        return InputPlaceholderRegex().Replace(template, m =>
        {
            var name = m.Groups[1].Value;
            return inputs.TryGetValue(name, out var val) ? val : m.Value;
        });
    }

    private static IReadOnlyList<string> ExtractLocalPathsFromText(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("](", StringComparison.Ordinal))
            return [];
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in MarkdownCrystalCompiler.MarkdownLinkRegex().Matches(text))
        {
            var normalized = MarkdownCrystalCompiler.NormalizeLocalLinkPath(m.Groups[2].Value);
            if (normalized is not null && seen.Add(normalized))
                list.Add(normalized);
        }
        return list;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunDirectProcessAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GCM_INTERACTIVE"] = "never";

        using var process = ChildProcessLauncher.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{executable}'.");
        try { process.StandardInput.Close(); } catch { }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxProcessOutputChars, timeoutCts.Token);
        var stderrTask = ReadBoundedAsync(process.StandardError, MaxProcessOutputChars, timeoutCts.Token);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false); } catch { }
            throw new TimeoutException($"Process '{executable}' timed out after {(int)timeout.TotalSeconds}s.");
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buffer = new char[2048];
        var truncated = false;
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read <= 0) break;
                if (sb.Length < maxChars)
                {
                    var remaining = maxChars - sb.Length;
                    if (read <= remaining)
                        sb.Append(buffer, 0, read);
                    else
                    {
                        sb.Append(buffer, 0, remaining);
                        truncated = true;
                    }
                }
                else
                {
                    truncated = true;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
        if (truncated)
            sb.Append("\n... (output truncated)");
        return sb.ToString();
    }
}
