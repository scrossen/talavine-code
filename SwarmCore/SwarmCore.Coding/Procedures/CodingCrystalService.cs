using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Abstractions.Security;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Actions;
using SwarmCore.Coding.Context;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Projects;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Procedures;

/// <summary>
/// Centralized sensitive/protected path security policy shared across <see cref="CrystalTraceObserver"/>,
/// <see cref="CodingCrystalHost"/>, and <see cref="CodingCrystalService"/>.
/// Blocks <c>.git/</c>, <see cref="CodingAppFiles.Sensitive"/>, and host <see cref="SandboxOptions.ProtectedPaths"/>.
/// </summary>
public static class CodingCrystalPathSecurity
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static readonly HashSet<string> SensitiveDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".env", ".ssh", ".aws", ".gnupg", ".kube", ".docker",
    };

    public static bool IsSensitiveOrGitPath(string? relativeOrPhysicalPath)
    {
        if (string.IsNullOrWhiteSpace(relativeOrPhysicalPath))
            return false;

        var normalized = relativeOrPhysicalPath.Trim().Replace('\\', '/');
        foreach (var rawSeg in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var seg = rawSeg;
            if (OperatingSystem.IsWindows())
            {
                var colon = seg.IndexOf(':');
                if (colon >= 0 && !(colon == 1 && seg.Length == 2 && char.IsAsciiLetter(seg[0])))
                    seg = seg[..colon];
                seg = seg.TrimEnd('.', ' ');
            }
            if (seg.Length == 0) continue;
            if (SensitiveDirectoryNames.Contains(seg)
                || seg.StartsWith(".env", StringComparison.OrdinalIgnoreCase)
                || CodingAppFiles.Sensitive(seg))
            {
                return true;
            }
        }

        return CodingAppFiles.Sensitive(normalized);
    }

    public static bool IsProtectedPhysicalPath(string? physicalPath, IReadOnlyList<string>? protectedPaths)
    {
        if (string.IsNullOrWhiteSpace(physicalPath) || protectedPaths is null || protectedPaths.Count == 0)
            return false;

        string resolvedTarget;
        try
        {
            resolvedTarget = Path.TrimEndingDirectorySeparator(
                SandboxPathResolver.CanonicalPath(SandboxPathResolver.ResolvePhysicalPath(physicalPath)));
        }
        catch (Exception)
        {
            return true; // Fail closed if physical resolution throws
        }

        foreach (var raw in protectedPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try
            {
                var resolvedProtected = Path.TrimEndingDirectorySeparator(
                    SandboxPathResolver.CanonicalPath(SandboxPathResolver.ResolvePhysicalPath(raw)));
                if (string.Equals(resolvedTarget, resolvedProtected, PathComparison)
                    || resolvedTarget.StartsWith(resolvedProtected + Path.DirectorySeparatorChar, PathComparison))
                {
                    return true;
                }
            }
            catch (Exception) { }
        }
        return false;
    }

    public static bool IsBlockedPath(
        string? relativePath,
        string? physicalPath,
        IReadOnlyList<string>? protectedPaths)
    {
        if (IsSensitiveOrGitPath(relativePath) || IsSensitiveOrGitPath(physicalPath))
            return true;
        if (IsProtectedPhysicalPath(physicalPath, protectedPaths))
            return true;
        return false;
    }

    public static bool IsExistingReparsePoint(string physicalPath)
    {
        try
        {
            if (!File.Exists(physicalPath) && !Directory.Exists(physicalPath))
                return false;
            var attrs = File.GetAttributes(physicalPath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                return true;
            return new FileInfo(physicalPath).LinkTarget is not null;
        }
        catch (Exception)
        {
            return true; // Fail closed
        }
    }
}

/// <summary>
/// Harmonizes live coding-turn tool output envelopes (<see cref="ReadFileTool.Output"/>,
/// <see cref="ShellExecTool.Output"/>, <see cref="ListFilesTool"/>) with <see cref="CodingCrystalHost"/>
/// replay output normalization so <c>prior_result</c> JSON Pointers match 1-to-1 between observation and replay.
/// </summary>
public static class CodingCrystalResultAdapter
{
    public static JsonNode NormalizeLiveToolOutput(string toolId, string? rawResult, out int? exitCode)
    {
        exitCode = null;
        if (string.IsNullOrEmpty(rawResult))
            return CrystalResultNormalizer.Normalize(rawText: string.Empty);

        var parsed = TryParseJsonObject(rawResult);

        // 1. Unwrap ReadFileTool.Output { path, byteCount, truncated, content, sha256 } -> normalize inner content directly!
        if (IsReadFileTool(toolId) && parsed is not null
            && TryGetStringIgnoreCase(parsed, "content", out var fileContent)
            && (HasPropertyIgnoreCase(parsed, "path") || HasPropertyIgnoreCase(parsed, "sha256") || HasPropertyIgnoreCase(parsed, "byteCount")))
        {
            return CrystalResultNormalizer.Normalize(rawText: fileContent);
        }

        // 2. Unwrap ShellExecTool.Output { exitCode, stdout, stderr, timedOut, error? } -> combine stdout/stderr + exitCode!
        if (CrystalStructuralDiffer.IsShellTool(toolId) && parsed is not null
            && TryGetInt32IgnoreCase(parsed, "exitCode", out var shellExit)
            && (HasPropertyIgnoreCase(parsed, "stdout") || HasPropertyIgnoreCase(parsed, "stderr")))
        {
            exitCode = shellExit;
            TryGetStringIgnoreCase(parsed, "stdout", out var stdout);
            TryGetStringIgnoreCase(parsed, "stderr", out var stderr);
            var combined = CombineStdoutStderr(stdout, stderr);
            return CrystalResultNormalizer.Normalize(rawText: combined, exitCode: shellExit);
        }

        // 3. Normalize fs.list_files / fs.list_dir consistently into { entries: [names...] } when possible
        if (IsListFilesTool(toolId) && parsed is not null
            && TryGetPropertyIgnoreCase(parsed, "entries", out var entriesNode) && entriesNode is JsonArray entriesArr)
        {
            var normalizedEntries = new JsonArray();
            foreach (var item in entriesArr)
            {
                if (item is JsonObject entryObj && TryGetStringIgnoreCase(entryObj, "path", out var entryPath))
                    normalizedEntries.Add(entryPath);
                else if (CrystalJsonNodes.TryGetString(item, out var entryName))
                    normalizedEntries.Add(entryName);
            }
            return new JsonObject { ["entries"] = normalizedEntries };
        }

        var fallback = CrystalResultNormalizer.Normalize(rawText: rawResult);
        if (fallback is JsonObject obj && TryGetInt32IgnoreCase(obj, "exitCode", out var fallbackExit))
            exitCode = fallbackExit;
        return fallback;
    }

    public static string CombineStdoutStderr(string? stdout, string? stderr)
    {
        var sOut = (stdout ?? string.Empty).Trim();
        var sErr = (stderr ?? string.Empty).Trim();
        if (sErr.Length == 0) return sOut;
        if (sOut.Length == 0) return sErr;
        return $"{sOut}\n--- stderr ---\n{sErr}";
    }

    private static bool IsReadFileTool(string toolId)
        => toolId.Equals("fs.read_file", StringComparison.OrdinalIgnoreCase)
           || toolId.Equals("read_file", StringComparison.OrdinalIgnoreCase)
           || toolId.Equals("Read", StringComparison.OrdinalIgnoreCase)
           || toolId.Equals("view_file", StringComparison.OrdinalIgnoreCase);

    private static bool IsListFilesTool(string toolId)
        => toolId.Equals("fs.list_files", StringComparison.OrdinalIgnoreCase)
           || toolId.Equals("fs.list_dir", StringComparison.OrdinalIgnoreCase)
           || toolId.Equals("list_dir", StringComparison.OrdinalIgnoreCase);

    private static JsonObject? TryParseJsonObject(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length < 2 || trimmed[0] != '{') return null;
        try { return JsonNode.Parse(trimmed) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static bool TryGetPropertyIgnoreCase(JsonObject obj, string name, out JsonNode? value)
    {
        if (obj.TryGetPropertyValue(name, out value)) return true;
        foreach (var kv in obj)
        {
            if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = kv.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    private static bool HasPropertyIgnoreCase(JsonObject obj, string name)
        => TryGetPropertyIgnoreCase(obj, name, out _);

    private static bool TryGetStringIgnoreCase(JsonObject obj, string name, out string value)
    {
        if (TryGetPropertyIgnoreCase(obj, name, out var node) && CrystalJsonNodes.TryGetString(node, out value))
            return true;
        value = string.Empty;
        return false;
    }

    private static bool TryGetInt32IgnoreCase(JsonObject obj, string name, out int value)
    {
        if (TryGetPropertyIgnoreCase(obj, name, out var node) && CrystalJsonNodes.TryGetInt32(node, out value))
            return true;
        value = 0;
        return false;
    }
}

/// <summary>
/// Explicit, anchored command router for active <c>crystal/0.1</c> procedures (<c>COMPILER-GUIDE.md</c> §3).
/// Matches ONLY exact normalized <c>commands[]</c> aliases (trimmed, single-spaced, case-insensitive) —
/// NEVER substring-matching arbitrary prose so negative prompts like <c>"don't run deploy"</c> never misfire.
/// </summary>
public static class CrystalCommandRouter
{
    public static string NormalizeCommandAlias(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var tokens = text.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', tokens);
    }

    public static (CodingCrystalSummary Crystal, Dictionary<string, string>? Inputs)? MatchVerified(
        string prompt, IReadOnlyList<CodingCrystalSummary> candidates, bool evidenceOnly = false)
    {
        (CodingCrystalSummary, Dictionary<string, string>?)? found = null;
        foreach (var candidate in candidates.Where(c => c.ActiveRevisionId.HasValue))
        {
            if (evidenceOnly && candidate.Mode != CrystalMode.EvidencePreparation) continue;
            var inputs = candidate.LearnedTrigger is { } trigger ? CrystalPromptPattern.Match(trigger, prompt) : null;
            if (inputs is null && TryMatchExplicitCommand(prompt, [candidate.Document]) is null) continue;
            if (found.HasValue) return null;
            found = (candidate, inputs);
        }
        return found;
    }

    public static (CodingCrystalSummary Crystal, Dictionary<string, string>? Inputs, string? Remainder)? MatchPrompt(
        string prompt, IReadOnlyList<CodingCrystalSummary> candidates)
    {
        if (MatchVerified(prompt, candidates) is { } full)
            return (full.Crystal, full.Inputs, null);
        var boundary = CrystalPromptPattern.ClauseBoundary().Match(prompt);
        if (!boundary.Success) return null;
        var remainder = prompt[(boundary.Index + boundary.Length)..].Trim();
        if (remainder.Length == 0) return null;
        var prefix = MatchVerified(prompt[..boundary.Index].Trim(), candidates, evidenceOnly: true);
        return prefix is { } match ? (match.Crystal, match.Inputs, remainder) : null;
    }

    public static CrystalDocument? TryMatchExplicitCommand(
        string? promptText,
        IReadOnlyList<CrystalDocument> activeCrystals)
    {
        if (activeCrystals is null || activeCrystals.Count == 0)
            return null;

        var normalizedPrompt = NormalizeCommandAlias(promptText);
        if (normalizedPrompt.Length == 0)
            return null;

        foreach (var crystal in activeCrystals)
        {
            if (crystal?.Commands is null || crystal.Commands.Count == 0)
                continue;
            foreach (var alias in crystal.Commands)
            {
                var normalizedAlias = NormalizeCommandAlias(alias);
                if (normalizedAlias.Length > 0
                    && string.Equals(normalizedPrompt, normalizedAlias, StringComparison.OrdinalIgnoreCase))
                {
                    return crystal;
                }
            }
        }

        return null;
    }
}

/// <summary>Result of exporting a portable <c>*.crystal.json</c> inside the workspace.</summary>
public sealed record CrystalFileExportResult(
    bool Succeeded,
    string? ResolvedPath,
    string? Slug,
    string? FailureCode = null,
    string? Error = null);

/// <summary>Result of importing an untrusted <c>*.crystal.json</c> from inside the workspace.</summary>
public sealed record CrystalFileImportResult(
    bool Succeeded,
    CrystalImportResult? ImportResult,
    CrystalDocument? Document,
    string? ResolvedPath,
    IReadOnlyList<string> StepSummaries,
    string? FailureCode = null,
    string? Error = null);

/// <summary>Summary of a Crystal stored in <see cref="IAgentProcedureStore"/> (active, rejected, or unverified import).</summary>
public sealed record CodingCrystalSummary(
    string Slug,
    string Name,
    string Description,
    CrystalMode Mode,
    long Version,
    Guid? ActiveRevisionId,
    bool IsUnverifiedImport,
    bool HasUncertainOutcome,
    CrystalDocument Document,
    DateTimeOffset? LastVerifiedAt,
    IReadOnlyList<string>? QueriedEnvVars = null,
    IReadOnlyList<CodingSavedProcedureRevision>? Revisions = null)
{
    public string? LearnedTrigger { get; init; }
    public IReadOnlyList<string> EffectiveQueriedEnvVars => QueriedEnvVars ?? [];
    public IReadOnlyList<CodingSavedProcedureRevision> EffectiveRevisions => Revisions ?? [];
}

/// <summary>
/// Workspace-confined <see cref="ICrystalHost"/> implementation for Talavine Code.
/// Enforces physical path confinement via <see cref="CodingProcedureSafetyPolicy.TryResolveConfinedPath"/>
/// (backed by <c>SandboxPathResolver</c>), sensitive/protected path blocking, post-materialization command safety
/// (including zero shell chaining/injection operators &amp; Path-slot token-count invariance), and host authorization
/// via <see cref="CodingPermissionPolicy"/>.
/// </summary>
public sealed class CodingCrystalHost : ICrystalHost
{
    public const string DefaultVerifierId = "talavine-code-crystal-host/0.1";
    private const long MaxReadFileBytes = 512 * 1024;
    private const int MaxTailChars = 16_384;

    private readonly Dictionary<string, CrystalToolDescriptor> _tools;
    private readonly Func<CrystalToolInvocationRequest, CancellationToken, Task<CrystalToolExecutionResult>> _dispatchToolAsync;
    private readonly CodingPermissionPolicy _permissionPolicy;
    private readonly bool _userInitiatedConfirmation;
    private readonly IReadOnlyList<string> _protectedPaths;
    private readonly Func<string, JsonObject, CrystalSideEffect>? _resolveEffectiveSideEffect;
    private readonly IReadOnlyList<CrystalSideEffect> _sessionAllowedSideEffects;
    private readonly Func<CancellationToken, Task<string?>>? _getGitBranchAsync;
    private readonly Func<string, bool>? _isEnvPresent;
    private readonly bool _monitorLocalShell;

    public CodingCrystalHost(
        string workspaceRoot,
        IEnumerable<CrystalToolDescriptor> tools,
        Func<CrystalToolInvocationRequest, CancellationToken, Task<CrystalToolExecutionResult>> dispatchToolAsync,
        CodingPermissionPolicy? permissionPolicy = null,
        Func<string, JsonObject, CrystalSideEffect>? resolveEffectiveSideEffect = null,
        IReadOnlyList<CrystalSideEffect>? sessionAllowedSideEffects = null,
        string verifierId = DefaultVerifierId,
        Func<CancellationToken, Task<string?>>? getGitBranchAsync = null,
        Func<string, bool>? isEnvPresent = null,
        bool userInitiatedConfirmation = false,
        IReadOnlyList<string>? protectedPaths = null,
        bool monitorLocalShell = false)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            throw new ArgumentException("A workspace root is required.", nameof(workspaceRoot));
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(dispatchToolAsync);

        WorkspaceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        VerifierId = string.IsNullOrWhiteSpace(verifierId) ? DefaultVerifierId : verifierId;
        _tools = new Dictionary<string, CrystalToolDescriptor>(StringComparer.Ordinal);
        foreach (var t in tools)
        {
            if (t is not null && !string.IsNullOrWhiteSpace(t.ToolId))
                _tools[t.ToolId] = t;
        }
        _dispatchToolAsync = dispatchToolAsync;
        _permissionPolicy = permissionPolicy ?? CodingPermissionPolicy.AutoNoRules;
        _userInitiatedConfirmation = userInitiatedConfirmation;
        _protectedPaths = protectedPaths ?? [];
        _resolveEffectiveSideEffect = resolveEffectiveSideEffect;
        _sessionAllowedSideEffects = sessionAllowedSideEffects ??
        [
            CrystalSideEffect.ReadOnly,
            CrystalSideEffect.WritesLocal,
            CrystalSideEffect.Exec,
        ];
        _getGitBranchAsync = getGitBranchAsync;
        _isEnvPresent = isEnvPresent;
        _monitorLocalShell = monitorLocalShell;
    }

    public bool UsesStepTimeout(string toolId)
        => !_monitorLocalShell || !CrystalStructuralDiffer.IsShellTool(toolId);

    public string VerifierId { get; }

    public string? WorkspaceRoot { get; }

    public Func<string, string?> ResolveWorkspacePath
        => relPath =>
        {
            if (CodingCrystalPathSecurity.IsSensitiveOrGitPath(relPath))
                return null;
            var physical = CodingProcedureSafetyPolicy.TryResolveConfinedPath(WorkspaceRoot!, relPath);
            if (physical is null || CodingCrystalPathSecurity.IsBlockedPath(relPath, physical, _protectedPaths))
                return null;
            return physical;
        };

    public IReadOnlyList<CrystalSideEffect> SessionAllowedSideEffects => _sessionAllowedSideEffects;

    public CrystalToolDescriptor? GetTool(string toolId)
        => _tools.TryGetValue(toolId, out var desc) ? desc : null;

    public bool HasDynamicSideEffect(string toolId) => _resolveEffectiveSideEffect is not null;

    public CrystalSideEffect ResolveEffectiveSideEffect(string toolId, JsonObject materializedArguments)
    {
        if (_resolveEffectiveSideEffect is not null)
            return _resolveEffectiveSideEffect(toolId, materializedArguments);
        return _tools.TryGetValue(toolId, out var desc) ? desc.SideEffect : CrystalSideEffect.Destructive;
    }

    public Task<CrystalAuthorizationDecision> AuthorizeStepAsync(
        CrystalStep step,
        JsonObject materializedArguments,
        CrystalSideEffect effectiveSideEffect,
        CancellationToken ct = default)
    {
        var toolSideEffect = ToToolSideEffect(effectiveSideEffect);
        var decision = _permissionPolicy.Decide(step.ToolId, toolSideEffect);
        return decision.Verdict switch
        {
            CodingPermissionVerdict.Run => Task.FromResult(new CrystalAuthorizationDecision(Allowed: true)),
            // Deny rules ALWAYS win — even on explicit user confirmation.
            CodingPermissionVerdict.Deny => Task.FromResult(new CrystalAuthorizationDecision(
                Allowed: false,
                Reason: decision.Reason,
                IsCallerPermissionError: true)),
            // Explicit user clicks/commands satisfy Ask / AskRisky; unattended callers fail closed.
            CodingPermissionVerdict.Ask when _userInitiatedConfirmation => Task.FromResult(new CrystalAuthorizationDecision(Allowed: true)),
            _ => Task.FromResult(new CrystalAuthorizationDecision(
                Allowed: false,
                Reason: $"Permission approval required for '{step.ToolId}': {decision.Reason}",
                IsCallerPermissionError: true)),
        };
    }

    public Task<string?> ValidateCommandSafetyAsync(
        CrystalStep step,
        JsonObject materializedArguments,
        CancellationToken ct = default)
    {
        if (materializedArguments.ContainsKey("environment"))
            return Task.FromResult<string?>("Custom environment overrides are not allowed in Crystal shell.exec steps.");

        if (CrystalStructuralDiffer.TryGetShellCommandProperty(materializedArguments, out var propName, out var cmd))
        {
            var err = CodingProcedureSafetyPolicy.ValidateCommand(cmd);
            if (err is not null)
                return Task.FromResult<string?>(err);

            // Strictly block shell chaining, redirection, and subshell operators to eliminate command injection
            // (including via Path-typed template slots like "tests/a & calc.exe" or "tests/a; echo pwn").
            if (CrystalStructuralDiffer.ContainsDisallowedShellOperators(cmd))
                return Task.FromResult<string?>("Shell chaining, redirection, or subshell operators (;, &, |, >, <, $(, `) are disallowed in Crystal exec steps.");

            if (!CrystalStructuralDiffer.TryTokenizeCommandWithSpans(cmd, out var matTokens))
                return Task.FromResult<string?>("Command contains unclosed quotes and failed safe tokenization.");

            // If this command was materialized from a template binding, verify no slot expansion injected
            // extra arguments (e.g. a Path parameter containing whitespace) or altered executable/flags.
            var cmdPointer = "/" + propName;
            var tmplBinding = step.Bindings?.FirstOrDefault(b =>
                b.Kind == CrystalBindingKind.Template && string.Equals(b.TargetPointer, cmdPointer, StringComparison.Ordinal));
            if (tmplBinding?.Template is not null)
            {
                if (!CrystalStructuralDiffer.TryTokenizeCommandWithSpans(tmplBinding.Template, out var tmplTokens)
                    || matTokens.Count != tmplTokens.Count)
                {
                    return Task.FromResult<string?>("Expanded command token count diverged from template (whitespace/argument injection blocked).");
                }

                // Verify every template-substituted token value obeys strict shell-safe slot rules
                // (blocks Path-slot flag injection like "--output=foo" or quoted whitespace like "\"tests/a b\"").
                for (var t = 0; t < tmplTokens.Count; t++)
                {
                    var tmplTok = tmplTokens[t].UnquotedText;
                    if (!tmplTok.Contains("{{", StringComparison.Ordinal))
                        continue;

                    var matTok = matTokens[t];
                    if (matTok.WholeTokenQuoteChar != tmplTokens[t].WholeTokenQuoteChar
                        || matTok.ValueQuoteChar != tmplTokens[t].ValueQuoteChar)
                        return Task.FromResult<string?>("Template slot expansion introduced unexpected shell quotes.");

                    var valueSlice = ExtractExpandedSlotSlice(tmplTok, matTok.UnquotedText);
                    if (valueSlice is null || !CrystalStructuralDiffer.IsSafeShellTemplateSlotValue(valueSlice))
                        return Task.FromResult<string?>("Expanded template slot contains disallowed flag prefix, whitespace, quote, or shell metacharacter.");
                }
            }
        }
        else if (CrystalStructuralDiffer.TryGetStructuredShellInvocation(materializedArguments, out var fileName, out var argList))
        {
            if (step.Bindings is { Count: > 0 }
                && step.Bindings.Any(b =>
                    string.Equals(b.TargetPointer, "/fileName", StringComparison.Ordinal)
                    || b.TargetPointer.StartsWith("/fileName/", StringComparison.Ordinal)))
            {
                return Task.FromResult<string?>("Bindings targeting '/fileName' are disallowed in Crystal shell.exec steps; the executable must be static.");
            }

            var structErr = ValidateStructuredShellInvocation(fileName, argList, WorkspaceRoot, _protectedPaths);
            if (structErr is not null)
                return Task.FromResult<string?>(structErr);

            // Enforce bound argumentList slot safety (blocks flag injection such as leading '-' in Path/StrictToken slots).
            if (step.Bindings is { Count: > 0 })
            {
                foreach (var binding in step.Bindings)
                {
                    if (!binding.TargetPointer.StartsWith("/argumentList/", StringComparison.Ordinal))
                        continue;
                    var idxStr = binding.TargetPointer["/argumentList/".Length..];
                    if (!int.TryParse(idxStr, out var idx) || idx < 0 || idx >= argList.Count)
                        continue;

                    var materializedArg = argList[idx];
                    if (binding.Kind == CrystalBindingKind.Direct)
                    {
                        if (string.IsNullOrEmpty(materializedArg) || materializedArg[0] == '-')
                            return Task.FromResult<string?>($"Bound argumentList[{idx}] value '{materializedArg}' cannot be empty or start with '-' (flag injection blocked).");
                    }
                    else if (binding.Kind == CrystalBindingKind.Template && binding.Template is not null)
                    {
                        var slice = ExtractExpandedSlotSlice(binding.Template, materializedArg);
                        if (slice is null || !CrystalStructuralDiffer.IsSafeShellTemplateSlotValue(slice))
                            return Task.FromResult<string?>($"Expanded template slot in argumentList[{idx}] contains disallowed flag prefix, whitespace, quote, or shell metacharacter.");
                    }
                }
            }
        }

        if (materializedArguments.TryGetPropertyValue("workingDirectory", out var wdNode)
            && CrystalJsonNodes.TryGetString(wdNode, out var wd)
            && !string.IsNullOrWhiteSpace(wd))
        {
            var resolved = CodingProcedureSafetyPolicy.TryResolveConfinedPath(WorkspaceRoot!, wd);
            if (resolved is null || CodingCrystalPathSecurity.IsBlockedPath(wd, resolved, _protectedPaths))
                return Task.FromResult<string?>($"Working directory '{wd}' escapes the workspace root or targets a protected path.");
        }

        return Task.FromResult<string?>(null);
    }

    internal static string? ValidateStructuredShellInvocation(
        string fileName,
        IReadOnlyList<string> argList,
        string? workspaceRoot = null,
        IReadOnlyList<string>? protectedPaths = null)
    {
        var synthetic = argList.Count > 0 ? $"{fileName} {string.Join(' ', argList)}" : fileName;
        var err = CodingProcedureSafetyPolicy.ValidateCommand(synthetic);
        if (err is not null)
            return err;

        var exeName = Path.GetFileName(fileName.Trim()).ToLowerInvariant();
        if (exeName is "cmd" or "cmd.exe")
        {
            if (argList.Any(a => a.Equals("/c", StringComparison.OrdinalIgnoreCase) || a.Equals("/k", StringComparison.OrdinalIgnoreCase)))
                return "Shell indirection via cmd.exe (/c or /k) is disallowed in Crystal shell.exec steps.";
        }
        else if (exeName is "pwsh" or "pwsh.exe" or "powershell" or "powershell.exe")
        {
            if (argList.Any(IsPowerShellCodeExecutionFlag))
            {
                return "Shell indirection via PowerShell (-File/-Command/-EncodedCommand) is disallowed in Crystal shell.exec steps.";
            }
        }
        else if (exeName is "sh" or "bash" or "zsh" or "dash" or "bash.exe" or "sh.exe")
        {
            if (argList.Any(a => a.Equals("-c", StringComparison.OrdinalIgnoreCase)))
                return "Shell indirection via POSIX shell (-c) is disallowed in Crystal shell.exec steps.";
        }
        else if (exeName is "python" or "python3" or "py" or "python.exe" or "python3.exe" or "py.exe")
        {
            foreach (var raw in argList)
            {
                var a = raw.Trim();
                if (a.Length >= 2 && a[0] == '-' && a[1] != '-' && a[1..].Contains('c', StringComparison.OrdinalIgnoreCase))
                    return "Inline interpreter execution (python -c) is disallowed in Crystal shell.exec steps.";
            }
        }
        else if (exeName is "node" or "nodejs" or "node.exe")
        {
            foreach (var raw in argList)
            {
                var a = raw.Trim();
                if (a.Equals("--eval", StringComparison.OrdinalIgnoreCase)
                    || a.StartsWith("--eval=", StringComparison.OrdinalIgnoreCase)
                    || a.Equals("--print", StringComparison.OrdinalIgnoreCase)
                    || a.StartsWith("--print=", StringComparison.OrdinalIgnoreCase)
                    || a.Equals("--require", StringComparison.OrdinalIgnoreCase)
                    || a.StartsWith("--require=", StringComparison.OrdinalIgnoreCase)
                    || (a.Length >= 2 && a[0] == '-' && a[1] != '-'
                        && (a[1..].Contains('e', StringComparison.OrdinalIgnoreCase)
                            || a[1..].Contains('p', StringComparison.OrdinalIgnoreCase)
                            || a[1..].Contains('r', StringComparison.OrdinalIgnoreCase))))
                {
                    return "Inline interpreter execution / module preload (node -e/--eval/-p/-r/--require) is disallowed in Crystal shell.exec steps.";
                }
            }
        }
        else if (exeName is "git" or "git.exe")
        {
            var sawCloneSubcommand = false;
            for (var i = 0; i < argList.Count; i++)
            {
                var arg = argList[i];
                if (arg.Equals("clone", StringComparison.OrdinalIgnoreCase))
                    sawCloneSubcommand = true;

                if (arg.Equals("--exec-path", StringComparison.OrdinalIgnoreCase)
                    || arg.StartsWith("--exec-path=", StringComparison.OrdinalIgnoreCase))
                {
                    return "Git --exec-path is disallowed in Crystal shell.exec steps.";
                }
                if (arg.Equals("--config-env", StringComparison.OrdinalIgnoreCase)
                    || arg.StartsWith("--config-env=", StringComparison.OrdinalIgnoreCase))
                {
                    return "Git --config-env is disallowed in Crystal shell.exec steps.";
                }
                if (arg.StartsWith("--upload-pack", StringComparison.OrdinalIgnoreCase)
                    || arg.StartsWith("--receive-pack", StringComparison.OrdinalIgnoreCase))
                {
                    return "Git --upload-pack/--receive-pack command execution flags are disallowed in Crystal shell.exec steps.";
                }
                if (sawCloneSubcommand && (arg.Equals("-u", StringComparison.Ordinal) || (arg.StartsWith("-u", StringComparison.Ordinal) && arg.Length > 2)))
                {
                    return "Git clone -u (--upload-pack) is disallowed in Crystal shell.exec steps.";
                }
                if (arg.Equals("-c", StringComparison.OrdinalIgnoreCase) && i + 1 < argList.Count)
                {
                    var cfg = argList[i + 1];
                    if (IsDangerousGitConfigOverride(cfg))
                        return $"Git config override '{arg} {cfg}' is disallowed in Crystal shell.exec steps.";
                }
                else if (arg.StartsWith("-c", StringComparison.OrdinalIgnoreCase) && arg.Length > 2 && IsDangerousGitConfigOverride(arg[2..]))
                {
                    return $"Git config override '{arg}' is disallowed in Crystal shell.exec steps.";
                }

                // Confine git -C, --git-dir, and --work-tree paths to the workspace root.
                string? gitPathOpt = null;
                string? gitPathVal = null;
                if (arg.Equals("-C", StringComparison.Ordinal)
                    || arg.Equals("--git-dir", StringComparison.Ordinal)
                    || arg.Equals("--work-tree", StringComparison.Ordinal))
                {
                    if (i + 1 >= argList.Count)
                        return $"Git option '{arg}' is missing a path argument.";
                    gitPathOpt = arg;
                    gitPathVal = argList[++i];
                }
                else if (arg.StartsWith("-C", StringComparison.Ordinal) && arg.Length > 2)
                {
                    gitPathOpt = "-C";
                    gitPathVal = arg[2..];
                }
                else if (arg.StartsWith("--git-dir=", StringComparison.Ordinal))
                {
                    gitPathOpt = "--git-dir";
                    gitPathVal = arg["--git-dir=".Length..];
                }
                else if (arg.StartsWith("--work-tree=", StringComparison.Ordinal))
                {
                    gitPathOpt = "--work-tree";
                    gitPathVal = arg["--work-tree=".Length..];
                }

                if (gitPathOpt is not null)
                {
                    var pathErr = ValidateConfinedGitPathOption(gitPathOpt, gitPathVal ?? "", workspaceRoot, protectedPaths);
                    if (pathErr is not null)
                        return pathErr;
                }
            }
        }

        return null;
    }

    private static string? ValidateConfinedGitPathOption(
        string optionName,
        string candidatePath,
        string? workspaceRoot,
        IReadOnlyList<string>? protectedPaths)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
            return $"Git option '{optionName}' path cannot be empty.";

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            if (!SwarmCore.Coding.Crystals.MarkdownCrystalSecurity.TryResolveConfinedPath(
                    workspaceRoot, candidatePath, protectedPaths, out _, out _, out var err, allowRootItself: true))
            {
                return err ?? $"Git option '{optionName}' path '{candidatePath}' escapes the workspace root or targets a protected path.";
            }
            return null;
        }

        var normalized = candidatePath.Trim().Replace('\\', '/');
        if (Path.IsPathRooted(candidatePath.Trim())
            || normalized.StartsWith('/')
            || normalized.Split('/').Any(static s => s == ".."))
        {
            return $"Git option '{optionName}' path '{candidatePath}' must stay within the repository root.";
        }
        return null;
    }

    private static bool IsPowerShellCodeExecutionFlag(string arg)
    {
        var trimmed = arg.Trim();
        if (trimmed.Length < 2 || (trimmed[0] != '-' && trimmed[0] != '/'))
            return false;
        var flag = trimmed[0] == '/'
            ? trimmed[1..]
            : trimmed.TrimStart('-');
        var colonIdx = flag.IndexOf(':');
        if (colonIdx >= 0)
            flag = flag[..colonIdx];
        if (flag.Length == 0)
            return false;
        var lower = flag.ToLowerInvariant();
        if (lower == "ec")
            return true;
        return "command".StartsWith(lower, StringComparison.Ordinal)
            || "file".StartsWith(lower, StringComparison.Ordinal)
            || "encodedcommand".StartsWith(lower, StringComparison.Ordinal);
    }

    private static bool IsDangerousGitConfigOverride(string cfg)
    {
        var lower = cfg.Trim().ToLowerInvariant();
        return lower.StartsWith("core.fsmonitor", StringComparison.Ordinal)
            || lower.StartsWith("core.sshcommand", StringComparison.Ordinal)
            || lower.StartsWith("core.pager", StringComparison.Ordinal)
            || lower.StartsWith("core.hookspath", StringComparison.Ordinal)
            || lower.StartsWith("core.editor", StringComparison.Ordinal)
            || lower.StartsWith("core.askpass", StringComparison.Ordinal)
            || lower.StartsWith("credential.helper", StringComparison.Ordinal)
            || lower.StartsWith("diff.external", StringComparison.Ordinal)
            || lower.StartsWith("protocol.ext.allow", StringComparison.Ordinal)
            || lower.StartsWith("filter.", StringComparison.Ordinal)
            || lower.StartsWith("alias.", StringComparison.Ordinal)
            || lower.StartsWith("uploadpack.", StringComparison.Ordinal)
            || lower.StartsWith("receivepack.", StringComparison.Ordinal);
    }

    private static string? ExtractExpandedSlotSlice(string tmplTok, string matTok)
    {
        var open = tmplTok.IndexOf("{{", StringComparison.Ordinal);
        var close = tmplTok.LastIndexOf("}}", StringComparison.Ordinal);
        if (open < 0 || close < open) return null;
        var prefix = tmplTok[..open];
        var suffix = tmplTok[(close + 2)..];
        if (!matTok.StartsWith(prefix, StringComparison.Ordinal) || !matTok.EndsWith(suffix, StringComparison.Ordinal))
            return null;
        var sliceLen = matTok.Length - prefix.Length - suffix.Length;
        return sliceLen > 0 ? matTok.Substring(prefix.Length, sliceLen) : null;
    }

    public bool IsEnvironmentVariablePresent(string name)
        => _isEnvPresent is not null
            ? _isEnvPresent(name)
            : !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name));

    public Task<string?> GetGitBranchAsync(CancellationToken ct = default)
        => _getGitBranchAsync is not null ? _getGitBranchAsync(ct) : Task.FromResult<string?>(null);

    public Task<CrystalToolExecutionResult> DispatchToolAsync(
        CrystalToolInvocationRequest request,
        CancellationToken ct = default)
        => _dispatchToolAsync(request, ct);

    /// <summary>
    /// Standard portable tool descriptors for built-in Talavine Code workspace tools actually dispatched by
    /// <see cref="CreateLocalDispatcher"/>.
    /// </summary>
    public static IReadOnlyList<CrystalToolDescriptor> CreateBuiltInToolDescriptors() =>
    [
        new("fs.read_file", CrystalSideEffect.ReadOnly, ImplementationFingerprint: "talavine-fs-read/1"),
        new("fs.list_files", CrystalSideEffect.ReadOnly, ImplementationFingerprint: "talavine-fs-list/1"),
        new("fs.list_dir", CrystalSideEffect.ReadOnly, ImplementationFingerprint: "talavine-fs-list/1"),
        new("code.glob", CrystalSideEffect.ReadOnly, ImplementationFingerprint: "talavine-code-glob/1"),
        new("shell.exec", CrystalSideEffect.Exec, ImplementationFingerprint: "talavine-shell-exec/1"),
    ];

    /// <summary>
    /// Creates a real workspace-confined dispatcher for <c>fs.read_file</c>, <c>fs.list_files</c>/<c>fs.list_dir</c>,
    /// and <c>shell.exec</c> (both command mode via <paramref name="shellExecutor"/> and structured <c>fileName</c>+<c>argumentList</c> mode).
    /// Blocks <c>.git/</c>, <see cref="CodingAppFiles.Sensitive"/>, host <paramref name="protectedPaths"/>, and binary NUL bytes,
    /// and scrubs credentials on output.
    /// </summary>
    public static Func<CrystalToolInvocationRequest, CancellationToken, Task<CrystalToolExecutionResult>> CreateLocalDispatcher(
        string workspaceRoot,
        CodingProcedureStepExecutor? shellExecutor,
        IReadOnlyList<string>? protectedPaths = null,
        Action<string>? onProcessOutput = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        if (onProcessOutput is null)
            ArgumentNullException.ThrowIfNull(shellExecutor);
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var protectedList = protectedPaths ?? [];

        return async (request, ct) =>
        {
            if (string.Equals(request.ToolId, "fs.read_file", StringComparison.OrdinalIgnoreCase))
            {
                if (!request.Arguments.TryGetPropertyValue("path", out var pathNode)
                    || !CrystalJsonNodes.TryGetString(pathNode, out var relPath)
                    || string.IsNullOrWhiteSpace(relPath))
                {
                    return new CrystalToolExecutionResult(IsError: true, FailureMessage: "fs.read_file requires a 'path' string argument.");
                }

                if (CodingCrystalPathSecurity.IsSensitiveOrGitPath(relPath))
                {
                    return new CrystalToolExecutionResult(IsError: true, FailureMessage: $"Blocked sensitive or repository-metadata file: '{relPath}'.");
                }

                var physical = CodingProcedureSafetyPolicy.TryResolveConfinedPath(normalizedRoot, relPath);
                if (physical is null || CodingCrystalPathSecurity.IsBlockedPath(relPath, physical, protectedList))
                {
                    return new CrystalToolExecutionResult(IsError: true, FailureMessage: $"File is outside the workspace or protected: '{relPath}'.");
                }

                if (!File.Exists(physical))
                {
                    return new CrystalToolExecutionResult(IsError: true, FailureMessage: $"File not found: '{relPath}'.");
                }

                var info = new FileInfo(physical);
                if (info.Length > MaxReadFileBytes)
                {
                    return new CrystalToolExecutionResult(IsError: true, FailureMessage: $"File '{relPath}' exceeds maximum Crystal read size ({MaxReadFileBytes} bytes).");
                }

                var text = await File.ReadAllTextAsync(physical, Encoding.UTF8, ct).ConfigureAwait(false);
                if (text.Contains('\0'))
                {
                    return new CrystalToolExecutionResult(IsError: true, FailureMessage: $"File '{relPath}' appears to be binary (contains NUL bytes) and cannot be read by a Crystal.");
                }

                var scrubbed = CredentialPatterns.Scrub(text, CrystalResultNormalizer.RedactedMarker);
                return new CrystalToolExecutionResult(RawText: scrubbed, IsError: false, WasDispatched: true, HostCompletionVerified: true);
            }

            if (string.Equals(request.ToolId, "fs.list_files", StringComparison.OrdinalIgnoreCase)
                || string.Equals(request.ToolId, "fs.list_dir", StringComparison.OrdinalIgnoreCase))
            {
                var relPath = request.Arguments.TryGetPropertyValue("path", out var pNode)
                    && CrystalJsonNodes.TryGetString(pNode, out var p) && !string.IsNullOrWhiteSpace(p)
                    ? p
                    : ".";
                if (relPath != "." && CodingCrystalPathSecurity.IsSensitiveOrGitPath(relPath))
                {
                    return new CrystalToolExecutionResult(IsError: true, FailureMessage: $"Blocked sensitive or repository-metadata directory: '{relPath}'.");
                }

                var physical = relPath == "."
                    ? normalizedRoot
                    : CodingProcedureSafetyPolicy.TryResolveConfinedPath(normalizedRoot, relPath);
                if (physical is null || CodingCrystalPathSecurity.IsBlockedPath(relPath == "." ? null : relPath, physical, protectedList))
                {
                    return new CrystalToolExecutionResult(IsError: true, FailureMessage: $"Directory is outside the workspace or protected: '{relPath}'.");
                }
                if (!Directory.Exists(physical))
                {
                    return new CrystalToolExecutionResult(IsError: true, FailureMessage: $"Directory not found: '{relPath}'.");
                }

                var entries = new JsonArray();
                foreach (var entry in Directory.EnumerateFileSystemEntries(physical).OrderBy(static e => e, StringComparer.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileName(entry);
                    if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase)
                        || CodingCrystalPathSecurity.IsBlockedPath(name, entry, protectedList))
                        continue;
                    entries.Add(name);
                    if (entries.Count >= 200) break;
                }
                return new CrystalToolExecutionResult(
                    StructuredContent: new JsonObject { ["entries"] = entries },
                    IsError: false,
                    WasDispatched: true,
                    HostCompletionVerified: true);
            }

            if (string.Equals(request.ToolId, "code.glob", StringComparison.OrdinalIgnoreCase))
            {
                if (!request.Arguments.TryGetPropertyValue("pattern", out var patNode)
                    || !CrystalJsonNodes.TryGetString(patNode, out var pattern)
                    || string.IsNullOrWhiteSpace(pattern))
                {
                    return new CrystalToolExecutionResult(IsError: true, FailureMessage: "code.glob requires a non-empty 'pattern' string argument.");
                }

                var relBase = request.Arguments.TryGetPropertyValue("path", out var pNode)
                    && CrystalJsonNodes.TryGetString(pNode, out var p) && !string.IsNullOrWhiteSpace(p)
                    ? p
                    : ".";
                if (relBase != "." && CodingCrystalPathSecurity.IsSensitiveOrGitPath(relBase))
                {
                    return new CrystalToolExecutionResult(IsError: true, FailureMessage: $"Blocked sensitive or repository-metadata directory: '{relBase}'.");
                }

                var start = relBase == "."
                    ? normalizedRoot
                    : CodingProcedureSafetyPolicy.TryResolveConfinedPath(normalizedRoot, relBase);
                if (start is null || CodingCrystalPathSecurity.IsBlockedPath(relBase == "." ? null : relBase, start, protectedList) || !Directory.Exists(start))
                {
                    return new CrystalToolExecutionResult(IsError: true, FailureMessage: $"Directory not found, protected, or outside workspace: '{relBase}'.");
                }

                var max = 200;
                if (request.Arguments.TryGetPropertyValue("maxResults", out var maxNode)
                    && maxNode is JsonValue maxVal && maxVal.TryGetValue<int>(out var reqMax))
                {
                    max = Math.Clamp(reqMax, 1, 500);
                }

                var regex = SwarmCore.Coding.Tools.RepoWalk.GlobToRegex(pattern);
                var matched = new List<string>();
                foreach (var file in SwarmCore.Coding.Tools.RepoWalk.EnumerateFiles(start))
                {
                    ct.ThrowIfCancellationRequested();
                    var relFromStart = SwarmCore.Coding.Tools.RepoWalk.Relative(start, file);
                    if (!regex.IsMatch(relFromStart)) continue;
                    var relFromRoot = SwarmCore.Coding.Tools.RepoWalk.Relative(normalizedRoot, file);
                    if (CodingCrystalPathSecurity.IsBlockedPath(relFromRoot, file, protectedList)) continue;
                    matched.Add(relFromRoot);
                }

                matched.Sort(StringComparer.OrdinalIgnoreCase);
                var truncated = matched.Count > max;
                var filesArr = new JsonArray();
                foreach (var item in matched.Take(max))
                    filesArr.Add(item);

                return new CrystalToolExecutionResult(
                    StructuredContent: new JsonObject
                    {
                        ["files"] = filesArr,
                        ["total"] = matched.Count,
                        ["truncated"] = truncated,
                    },
                    IsError: false,
                    WasDispatched: true,
                    HostCompletionVerified: true);
            }

            if (CrystalStructuralDiffer.IsShellTool(request.ToolId))
            {
                var workDir = normalizedRoot;
                string? relWorkDir = null;
                if (request.Arguments.TryGetPropertyValue("workingDirectory", out var wdNode)
                    && CrystalJsonNodes.TryGetString(wdNode, out var wd)
                    && !string.IsNullOrWhiteSpace(wd))
                {
                    var confined = CodingProcedureSafetyPolicy.TryResolveConfinedPath(normalizedRoot, wd);
                    if (confined is null || CodingCrystalPathSecurity.IsBlockedPath(wd, confined, protectedList) || !Directory.Exists(confined))
                    {
                        return new CrystalToolExecutionResult(IsError: true, FailureMessage: $"Working directory missing, protected, or outside workspace: '{wd}'.");
                    }
                    workDir = confined;
                    relWorkDir = wd;
                }

                if (CrystalStructuralDiffer.TryGetShellCommandProperty(request.Arguments, out _, out var cmd)
                    && !string.IsNullOrWhiteSpace(cmd))
                {
                    if (onProcessOutput is not null)
                    {
                        var args = CodingProcedureShell.Arguments(cmd);
                        CrystalToolExecutionResult? result = null;
                        foreach (var executable in CodingProcedureShell.Candidates)
                        {
                            result = await MonitorProcessAsync(executable, args, workDir, onProcessOutput, ct).ConfigureAwait(false);
                            if (result.WasDispatched) return result;
                        }
                        return result!;
                    }
                    var spec = new CodingProcedureStepSpec(
                        Command: cmd,
                        WorkingDirectory: relWorkDir,
                        ExpectedExitCode: 0,
                        TimeoutSeconds: Math.Clamp(request.TimeoutSeconds, 5, 600));
                    var outcome = await shellExecutor!(spec, workDir, ct).ConfigureAwait(false);
                    return new CrystalToolExecutionResult(
                        RawText: outcome.OutputSnippet,
                        ExitCode: outcome.ExitCode,
                        IsError: !outcome.Passed,
                        WasDispatched: true,
                        HostCompletionVerified: !outcome.TimedOut && outcome.ExitCode >= 0,
                        OutcomeUncertain: outcome.TimedOut ? true : false,
                        TimedOut: outcome.TimedOut,
                        FailureMessage: outcome.FailureMessage);
                }

                if (CrystalStructuralDiffer.TryGetStructuredShellInvocation(request.Arguments, out var fileName, out var argList))
                {
                    if (onProcessOutput is not null)
                        return await MonitorProcessAsync(fileName, argList, workDir, onProcessOutput, ct).ConfigureAwait(false);
                    return await ExecuteStructuredProcessAsync(fileName, argList, workDir, request.TimeoutSeconds, ct).ConfigureAwait(false);
                }

                return new CrystalToolExecutionResult(IsError: true, FailureMessage: "shell.exec requires a 'command' or 'fileName' argument.");
            }

            return new CrystalToolExecutionResult(
                IsError: true,
                WasDispatched: false,
                HostCompletionVerified: false,
                FailureMessage: $"Unsupported tool '{request.ToolId}' in local Crystal dispatcher.");
        };
    }

    private static async Task<CrystalToolExecutionResult> MonitorProcessAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        Action<string> onOutput,
        CancellationToken ct)
    {
        var env = new Dictionary<string, string> { ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1" };
        var result = await CodingActionRunner.RunChildProcessAsync(
            executable, arguments, workingDirectory, env, onOutput, ct, keepOutputTail: true, outputEncoding: Encoding.UTF8).ConfigureAwait(false);
        var output = CodingCrystalResultAdapter.CombineStdoutStderr(result.Stdout, result.Stderr);
        if (output.Length > MaxTailChars)
            output = output[^MaxTailChars..];
        return new CrystalToolExecutionResult(
            RawText: CredentialPatterns.Scrub(output, CrystalResultNormalizer.RedactedMarker),
            ExitCode: result.ExitCode,
            IsError: !result.Succeeded,
            WasDispatched: result.ExitCode >= 0,
            HostCompletionVerified: result.ExitCode >= 0,
            OutcomeUncertain: false,
            FailureMessage: result.Succeeded ? null
                : result.ExitCode < 0 ? result.Stderr : $"Exited with code {result.ExitCode}.");
    }

    private static async Task<CrystalToolExecutionResult> ExecuteStructuredProcessAsync(
        string fileName,
        IReadOnlyList<string> argumentList,
        string workingDirectory,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        foreach (var arg in argumentList)
            psi.ArgumentList.Add(arg);

        IChildProcess owned;
        try
        {
            owned = ChildProcessLauncher.Start(psi)
                ?? throw new InvalidOperationException($"Could not start '{fileName}'.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return new CrystalToolExecutionResult(IsError: true, WasDispatched: false, HostCompletionVerified: false, FailureMessage: $"Could not start '{fileName}': {ex.Message}");
        }

        using (owned)
        {
            try { owned.StandardInput.Close(); } catch (Exception) { }
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 600)));

            var stdoutTask = owned.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = owned.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await owned.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                var stdout = await stdoutTask.ConfigureAwait(false);
                var stderr = await stderrTask.ConfigureAwait(false);
                var combined = CodingCrystalResultAdapter.CombineStdoutStderr(stdout, stderr);
                if (combined.Length > MaxTailChars) combined = combined[^MaxTailChars..];
                var scrubbed = CredentialPatterns.Scrub(combined, CrystalResultNormalizer.RedactedMarker);
                var ok = owned.ExitCode == 0;
                return new CrystalToolExecutionResult(
                    RawText: scrubbed,
                    ExitCode: owned.ExitCode,
                    IsError: !ok,
                    WasDispatched: true,
                    HostCompletionVerified: true,
                    OutcomeUncertain: false,
                    TimedOut: false,
                    FailureMessage: ok ? null : $"Exited with code {owned.ExitCode}.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { owned.Kill(entireProcessTree: true); } catch (Exception) { }
                return new CrystalToolExecutionResult(
                    RawText: $"Timed out after {timeoutSeconds}s.",
                    ExitCode: -2,
                    IsError: true,
                    WasDispatched: true,
                    HostCompletionVerified: false,
                    OutcomeUncertain: true,
                    TimedOut: true,
                    FailureMessage: $"Timed out after {timeoutSeconds}s.");
            }
            catch (OperationCanceledException)
            {
                try { owned.Kill(entireProcessTree: true); } catch (Exception) { }
                throw;
            }
        }
    }

    private static ToolSideEffect ToToolSideEffect(CrystalSideEffect sideEffect) => sideEffect switch
    {
        CrystalSideEffect.ReadOnly => ToolSideEffect.ReadOnly,
        CrystalSideEffect.WritesLocal => ToolSideEffect.WritesLocal,
        CrystalSideEffect.Exec => ToolSideEffect.Exec,
        CrystalSideEffect.ExternalSend => ToolSideEffect.ExternalSend,
        CrystalSideEffect.Destructive => ToolSideEffect.Destructive,
        _ => ToolSideEffect.Destructive,
    };
}

/// <summary>
/// High-level coding host service bridging <see cref="CrystalRuntime"/>, <see cref="CrystalTraceObserver"/>,
/// anchored explicit command routing, and workspace-confined portable <c>*.crystal.json</c> import/export.
/// </summary>
public sealed partial class CodingCrystalService
{
    public const string CrystalFileExtension = ".crystal.json";
    private const long MaxImportFileBytes = 512 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly CrystalRuntime _runtime;
    private readonly CrystalTraceObserver _observer;
    private readonly IAgentProcedureStore _store;

    public CodingCrystalService(
        CrystalRuntime runtime,
        CrystalTraceObserver observer,
        IAgentProcedureStore store)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _observer = observer ?? throw new ArgumentNullException(nameof(observer));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public CrystalRuntime Runtime => _runtime;

    public CrystalTraceObserver Observer => _observer;

    public static string ScopeIdFor(string scopeRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeRoot);
        return CodingWorkspaceScopeId.ForWorkspace(scopeRoot).ToString("N");
    }

    public IReadOnlyList<CrystalProposal> GetProposals(
        string workspaceRoot,
        int minOccurrences = 2,
        string? scopeRoot = null)
        => _observer.GetProposals(workspaceRoot, minOccurrences, scopeRoot);

    public void DismissProposal(string workspaceRoot, string proposalId, string? scopeRoot = null)
        => _observer.DismissProposal(workspaceRoot, proposalId, scopeRoot);

    /// <summary>Returns all active, locally verified <c>crystal/0.1</c> documents for <paramref name="scopeRoot"/>.</summary>
    public async Task<IReadOnlyList<CrystalDocument>> ListActiveCrystalsAsync(
        string scopeRoot,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(scopeRoot) || !Directory.Exists(scopeRoot))
            return [];

        var histories = await _store.ListAsync(ScopeIdFor(scopeRoot), CrystalRuntime.DefaultAgentId, ct).ConfigureAwait(false);
        var activeDocs = new List<CrystalDocument>(histories.Count);
        foreach (var history in histories)
        {
            if (history.ActiveRevisionId is null) continue;
            var active = history.Revisions.SingleOrDefault(r => r.Id == history.ActiveRevisionId);
            if (active is not { State: AgentProcedureRevisionState.Active, Verification: not null, CrystalDefinitionJson: not null })
                continue;
            if (CrystalCodec.TryParse(active.CrystalDefinitionJson, out var doc, out _) && doc is not null)
                activeDocs.Add(doc);
        }
        return activeDocs;
    }

    /// <summary>Returns summaries of all Crystals (active, rejected, and unverified imports) stored for <paramref name="scopeRoot"/>.</summary>
    public async Task<IReadOnlyList<CodingCrystalSummary>> ListCrystalsAsync(
        string scopeRoot,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(scopeRoot) || !Directory.Exists(scopeRoot))
            return [];

        var histories = await _store.ListAsync(ScopeIdFor(scopeRoot), CrystalRuntime.DefaultAgentId, ct).ConfigureAwait(false);
        var results = new List<CodingCrystalSummary>(histories.Count);
        foreach (var history in histories)
        {
            var chosen = history.ActiveRevisionId is { } aid
                ? history.Revisions.SingleOrDefault(r => r.Id == aid)
                : history.Revisions.LastOrDefault(r => r.CrystalDefinitionJson is not null);
            if (chosen?.CrystalDefinitionJson is null) continue;
            if (!CrystalCodec.TryParse(chosen.CrystalDefinitionJson, out var doc, out _) || doc is null)
                continue;

            var hasVerifiedLineage = history.Revisions.Any(r => r.Verification is not null && r.Steps.Count > 0);
            var isUnverified = history.ActiveRevisionId is null
                && !hasVerifiedLineage
                && chosen.State == AgentProcedureRevisionState.Candidate
                && chosen.Verification is null;
            var hasUncertain = history.ActiveRevisionId is null
                && history.Revisions.LastOrDefault() is { State: AgentProcedureRevisionState.Rejected, FailureCode: "outcome_uncertain" or "effect_checkpoint_required" };

            var queriedEnvVars = doc.Preconditions?
                .Where(static p => p.Kind == CrystalPreconditionKind.EnvPresent && !string.IsNullOrEmpty(p.Name))
                .Select(static p => p.Name!)
                .Distinct(StringComparer.Ordinal)
                .ToArray() ?? [];

            var revisions = history.Revisions
                .OrderByDescending(static r => r.CreatedAt)
                .Select(static r => new CodingSavedProcedureRevision(
                    r.Id,
                    r.ParentRevisionId,
                    r.State,
                    r.CreatedAt,
                    r.Verification?.VerifiedAt,
                    r.FailureCode,
                    r.Steps.Count))
                .ToArray();

            results.Add(new CodingCrystalSummary(
                Slug: doc.Slug,
                Name: doc.Name,
                Description: doc.Description,
                Mode: doc.Mode,
                Version: history.Version,
                ActiveRevisionId: history.ActiveRevisionId,
                IsUnverifiedImport: isUnverified,
                HasUncertainOutcome: hasUncertain,
                Document: doc,
                LastVerifiedAt: chosen.Verification?.VerifiedAt,
                QueriedEnvVars: queriedEnvVars,
                Revisions: revisions) { LearnedTrigger = chosen.LearnedTrigger });
        }

        return results
            .OrderByDescending(static s => s.LastVerifiedAt ?? DateTimeOffset.MinValue)
            .ThenBy(static s => s.Slug, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Live-verifies an auto-crystallized <paramref name="proposal"/> through <see cref="CrystalRuntime.LearnAndVerifyAsync"/>
    /// and dismisses the proposal once activated.
    /// </summary>
    public async Task<CrystalRunResult> VerifyAndActivateProposalAsync(
        string workspaceRoot,
        CrystalProposal proposal,
        ICrystalHost host,
        CancellationToken ct = default,
        string? scopeRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(host);

        var effectiveScope = string.IsNullOrWhiteSpace(scopeRoot) ? workspaceRoot : scopeRoot;
        var result = await _runtime.LearnAndVerifyAsync(
            ScopeIdFor(effectiveScope),
            proposal.Document,
            proposal.SampleInputs,
            host,
            ct, expectedVersion: 0, learnedTrigger: proposal.Trigger).ConfigureAwait(false);

        if (result.Succeeded)
        {
            _observer.DismissProposal(workspaceRoot, proposal.ProposalId, scopeRoot: effectiveScope);
        }

        return result;
    }

    /// <summary>
    /// Live-verifies and activates an unverified imported Crystal stored under <paramref name="slug"/>.
    /// </summary>
    public async Task<CrystalRunResult> VerifyAndActivateImportedAsync(
        string scopeRoot,
        string slug,
        JsonObject? runtimeInputs,
        ICrystalHost host,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        ArgumentNullException.ThrowIfNull(host);

        var normalizedSlug = CodingProcedureSafetyPolicy.NormalizeSlug(slug);
        var scopeId = ScopeIdFor(scopeRoot);
        var history = await _store.GetAsync(_runtime.KeyFor(scopeId, normalizedSlug), ct).ConfigureAwait(false);
        var candidate = history?.Revisions.LastOrDefault(r => r.CrystalDefinitionJson is not null);
        if (candidate?.CrystalDefinitionJson is null || !CrystalCodec.TryParse(candidate.CrystalDefinitionJson, out var doc, out _) || doc is null)
        {
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: "not_found",
                FailureMessage: $"No Crystal named '{normalizedSlug}' exists to verify.",
                CallerError: false,
                RevisionId: null,
                HistoryVersion: history?.Version ?? 0);
        }

        return await _runtime.LearnAndVerifyAsync(
            scopeId,
            doc,
            runtimeInputs,
            host,
            ct,
            expectedVersion: history!.Version,
            parentRevisionId: candidate.Id).ConfigureAwait(false);
    }

    /// <summary>
    /// Exports an active Crystal to a workspace-confined <c>*.crystal.json</c> file via
    /// <see cref="CrystalRuntime.ExportPortableAsync"/>. Strictly enforces the <c>.crystal.json</c> extension,
    /// rejects path escapes, <c>.git/</c>, sensitive/protected paths, and overwriting symlinks/reparse points.
    /// </summary>
    public async Task<CrystalFileExportResult> ExportCrystalToFileAsync(
        string scopeRoot,
        string slug,
        string workspaceRoot,
        string relativePath,
        CancellationToken ct = default,
        IReadOnlyList<string>? protectedPaths = null)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(scopeRoot) || string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return new CrystalFileExportResult(false, null, slug, "invalid_workspace", "A valid workspace directory is required.");

        var normalizedSlug = CodingProcedureSafetyPolicy.NormalizeSlug(slug);
        if (normalizedSlug.Length < 2)
            return new CrystalFileExportResult(false, null, slug, "invalid_slug", "Crystal slug must be 2–48 lowercase letters, digits, or hyphens.");

        var normalizedRel = NormalizeRelativePath(relativePath);
        if (!CrystalCodec.IsValidPosixWorkspaceRelativePath(normalizedRel, 260, out var pathErr))
            return new CrystalFileExportResult(false, null, normalizedSlug, "path_escape", pathErr ?? $"Path '{relativePath}' is not a valid workspace-relative path.");

        if (!normalizedRel.EndsWith(CrystalFileExtension, StringComparison.OrdinalIgnoreCase))
            return new CrystalFileExportResult(false, null, normalizedSlug, "invalid_extension", $"Export path '{relativePath}' must end with '{CrystalFileExtension}'.");

        if (CodingCrystalPathSecurity.IsSensitiveOrGitPath(normalizedRel))
            return new CrystalFileExportResult(false, null, normalizedSlug, "protected_path", $"Cannot export into sensitive or repository-metadata path '{relativePath}'.");

        var physicalTarget = CodingProcedureSafetyPolicy.TryResolveConfinedPath(workspaceRoot, normalizedRel);
        if (physicalTarget is null)
            return new CrystalFileExportResult(false, null, normalizedSlug, "path_escape", $"Export path '{relativePath}' escapes the workspace root.");

        if (CodingCrystalPathSecurity.IsBlockedPath(normalizedRel, physicalTarget, protectedPaths))
            return new CrystalFileExportResult(false, null, normalizedSlug, "protected_path", $"Export path '{relativePath}' targets a protected path.");

        if (CodingCrystalPathSecurity.IsExistingReparsePoint(physicalTarget))
            return new CrystalFileExportResult(false, null, normalizedSlug, "path_escape", $"Refusing to overwrite symlink or reparse point '{relativePath}'.");

        var portableJson = await _runtime.ExportPortableAsync(ScopeIdFor(scopeRoot), normalizedSlug, ct, indented: true).ConfigureAwait(false);
        if (portableJson is null)
            return new CrystalFileExportResult(false, null, normalizedSlug, "not_found", $"No active Crystal named '{normalizedSlug}' was found to export.");

        var parentDir = Path.GetDirectoryName(physicalTarget);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        // Re-verify confinement and reparse-point safety after directory creation.
        var verifiedTarget = CodingProcedureSafetyPolicy.TryResolveConfinedPath(workspaceRoot, normalizedRel);
        if (verifiedTarget is null || CodingCrystalPathSecurity.IsBlockedPath(normalizedRel, verifiedTarget, protectedPaths)
            || CodingCrystalPathSecurity.IsExistingReparsePoint(verifiedTarget))
        {
            return new CrystalFileExportResult(false, null, normalizedSlug, "path_escape", $"Export path '{relativePath}' escapes the workspace root or targets a symlink.");
        }

        await File.WriteAllTextAsync(verifiedTarget, portableJson, Utf8NoBom, ct).ConfigureAwait(false);
        return new CrystalFileExportResult(true, verifiedTarget, normalizedSlug);
    }

    /// <summary>
    /// Reads a workspace-confined <c>*.crystal.json</c> file and imports it via <see cref="CrystalRuntime.ImportUntrustedAsync"/>.
    /// Imported Crystals ALWAYS enter the <c>unverified</c> candidate state and surface <see cref="CrystalImportResult.QueriedEnvVars"/>
    /// and step summaries for explicit local approval before they can execute.
    /// </summary>
    public async Task<CrystalFileImportResult> ImportUntrustedCrystalFromFileAsync(
        string scopeRoot,
        string workspaceRoot,
        string relativePath,
        CancellationToken ct = default,
        IReadOnlyList<string>? protectedPaths = null)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(scopeRoot) || string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return new CrystalFileImportResult(false, null, null, null, [], "invalid_workspace", "A valid workspace directory is required.");

        var normalizedRel = NormalizeRelativePath(relativePath);
        if (!CrystalCodec.IsValidPosixWorkspaceRelativePath(normalizedRel, 260, out var pathErr))
            return new CrystalFileImportResult(false, null, null, null, [], "path_escape", pathErr ?? $"Path '{relativePath}' is not a valid workspace-relative path.");

        if (CodingCrystalPathSecurity.IsSensitiveOrGitPath(normalizedRel))
            return new CrystalFileImportResult(false, null, null, null, [], "protected_path", $"Cannot import from sensitive or repository-metadata path '{relativePath}'.");

        var physicalPath = CodingProcedureSafetyPolicy.TryResolveConfinedPath(workspaceRoot, normalizedRel);
        if (physicalPath is null || CodingCrystalPathSecurity.IsBlockedPath(normalizedRel, physicalPath, protectedPaths))
            return new CrystalFileImportResult(false, null, null, null, [], "path_escape", $"Import path '{relativePath}' escapes the workspace root or targets a protected path.");

        if (!File.Exists(physicalPath))
            return new CrystalFileImportResult(false, null, null, physicalPath, [], "file_not_found", $"Crystal file not found: '{relativePath}'.");

        var fileInfo = new FileInfo(physicalPath);
        if (fileInfo.Length > MaxImportFileBytes)
            return new CrystalFileImportResult(false, null, null, physicalPath, [], "file_too_large", $"Crystal file '{relativePath}' exceeds maximum import size ({MaxImportFileBytes} bytes).");

        var json = await File.ReadAllTextAsync(physicalPath, Encoding.UTF8, ct).ConfigureAwait(false);
        var importResult = await _runtime.ImportUntrustedAsync(ScopeIdFor(scopeRoot), json, ct).ConfigureAwait(false);
        if (!importResult.Succeeded)
        {
            return new CrystalFileImportResult(
                Succeeded: false,
                ImportResult: importResult,
                Document: null,
                ResolvedPath: physicalPath,
                StepSummaries: [],
                FailureCode: importResult.FailureCode,
                Error: string.Join("; ", importResult.Errors));
        }

        CrystalCodec.TryParse(json, out var doc, out _);
        var stepSummaries = doc?.Steps
            .Select(static s => $"{s.Id}: {s.ToolId} ({CrystalWireNames.ToWire(s.SideEffect)})")
            .ToArray() ?? [];

        return new CrystalFileImportResult(
            Succeeded: true,
            ImportResult: importResult,
            Document: doc,
            ResolvedPath: physicalPath,
            StepSummaries: stepSummaries);
    }

    private static string NormalizeRelativePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim().Trim('"', '\'').Replace('\\', '/');
        while (s.StartsWith("./", StringComparison.Ordinal))
            s = s[2..];
        return s;
    }
}
