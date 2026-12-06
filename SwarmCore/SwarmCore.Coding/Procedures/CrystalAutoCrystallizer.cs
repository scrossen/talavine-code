using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Context;
using SwarmCore.Coding.Planning;
using SwarmCore.Coding.Projects;

namespace SwarmCore.Coding.Procedures;

/// <summary>Safe typed value readers for <see cref="JsonNode"/> leaves.</summary>
public static class CrystalJsonNodes
{
    public static bool TryGetString(JsonNode? node, out string value)
    {
        if (node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String && jv.TryGetValue<string>(out var s))
        {
            value = s;
            return true;
        }
        value = string.Empty;
        return false;
    }

    public static bool TryGetBoolean(JsonNode? node, out bool value)
    {
        if (node is JsonValue jv && jv.GetValueKind() is JsonValueKind.True or JsonValueKind.False && jv.TryGetValue<bool>(out var b))
        {
            value = b;
            return true;
        }
        value = false;
        return false;
    }

    public static bool TryGetInt64(JsonNode? node, out long value)
    {
        if (node is JsonValue jv && jv.GetValueKind() == JsonValueKind.Number)
        {
            if (jv.TryGetValue<long>(out var l)) { value = l; return true; }
            if (jv.TryGetValue<int>(out var i)) { value = i; return true; }
            if (jv.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var elLong))
            {
                value = elLong;
                return true;
            }
        }
        value = 0;
        return false;
    }

    public static bool TryGetInt32(JsonNode? node, out int value)
    {
        if (TryGetInt64(node, out var l) && l is >= int.MinValue and <= int.MaxValue)
        {
            value = (int)l;
            return true;
        }
        value = 0;
        return false;
    }
}

/// <summary>One observed, host-dispatched tool call within a verified agent turn.</summary>
public sealed record CrystalObservedToolCall(
    string ToolId,
    CrystalSideEffect EffectiveSideEffect,
    JsonObject Arguments,
    JsonNode? NormalizedResult,
    bool IsError,
    bool HostVerified,
    int? ExitCode = null,
    string? OutputTail = null);

/// <summary>One admitted, sanitized verified agent turn stored in <see cref="CrystalTraceObserver"/>.</summary>
public sealed record CrystalVerifiedTrace(
    Guid TraceId,
    string WorkspaceScopeId,
    string PromptText,
    DateTimeOffset ObservedAt,
    long ReportedTokens,
    double ElapsedMs,
    IReadOnlyList<CrystalObservedToolCall> ToolCalls,
    bool FragmentsOnly = false);

/// <summary>A compiled, validated <c>crystal/0.1</c> candidate proposed for human review and local verification.</summary>
public sealed record CrystalProposal(
    string ProposalId,
    CrystalDocument Document,
    JsonObject SampleInputs,
    int ObservedCount,
    double AverageElapsedMs,
    double AverageTokens,
    DateTimeOffset LastObservedAt,
    string? Trigger = null,
    bool IsFragment = false);

/// <summary>
/// Thread-safe, bounded, secret-filtered ring buffer observing verified agent turns per workspace
/// and surfacing auto-crystallization proposals via <see cref="CrystalStructuralDiffer"/>.
/// Implements <see cref="IAgentTurnTraceObserver"/> so any multi-lane agent turn (Assistant, Worker, or Coding)
/// feeds Crystal automatically without host-specific plumbing.
/// </summary>
public sealed class CrystalTraceObserver : IAgentTurnTraceObserver
{
    public const int MaxTracesPerWorkspace = 64;
    public const int MaxWorkspaces = 32;
    public const int MaxPromptChars = 500;
    public const int MaxStepsPerTrace = 12;
    public static readonly TimeSpan TraceTtl = TimeSpan.FromDays(14);

    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<string, WorkspaceBucket> _workspaces = new(StringComparer.Ordinal);

    public CrystalTraceObserver(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public void RecordCompletedTurn(AgentTurnTrace trace)
    {
        if (trace is null || !trace.Succeeded || trace.UserDeniedAnyTool
            || trace.ToolCalls.Count is < 1 or > MaxStepsPerTrace)
            return;

        var observed = new List<CrystalObservedToolCall>(trace.ToolCalls.Count);
        foreach (var call in trace.ToolCalls)
        {
            var effect = call.SideEffect is { } se
                ? CrystalWireNames.FromToolSideEffect(se)
                : CrystalSideEffect.ReadOnly;
            var normalized = CodingCrystalResultAdapter.NormalizeLiveToolOutput(call.ToolId, call.Result, out var exitCode);
            if (exitCode is null && effect == CrystalSideEffect.Exec)
                exitCode = call.IsError ? 1 : 0;

            observed.Add(new CrystalObservedToolCall(
                ToolId: call.ToolId,
                EffectiveSideEffect: effect,
                Arguments: call.Arguments,
                NormalizedResult: normalized,
                IsError: call.IsError,
                HostVerified: !call.IsError && call.WasDispatched && !call.PermissionDeniedByUser,
                ExitCode: exitCode,
                OutputTail: CrystalResultNormalizer.ScrubTailSnippet(call.Result)));
        }

        var scope = string.IsNullOrWhiteSpace(trace.ScopeRoot) ? "profile" : trace.ScopeRoot;
        RecordTurn(scope, trace.UserPrompt, 0, 0, observed, scopeRoot: scope);
    }

    private sealed class WorkspaceBucket
    {
        public List<CrystalVerifiedTrace> Traces { get; } = [];
        public HashSet<string> DismissedProposalIds { get; } = new(StringComparer.Ordinal);
        public DateTimeOffset LastTouchedAt { get; set; }
    }

    /// <summary>
    /// Evaluates <paramref name="toolCalls"/> against the strict fail-closed admission filter (<c>COMPILER-GUIDE.md</c> §1)
    /// and appends a sanitized <see cref="CrystalVerifiedTrace"/> when admitted. Returns true when admitted, false when dropped.
    /// Keyed by canonical <paramref name="scopeRoot"/> when provided, else <paramref name="workspaceRoot"/>.
    /// </summary>
    public bool RecordTurn(
        string workspaceRoot,
        string promptText,
        long reportedTokens,
        double elapsedMs,
        IReadOnlyList<CrystalObservedToolCall> toolCalls,
        DateTimeOffset? observedAt = null,
        string? scopeRoot = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || toolCalls is null || toolCalls.Count is < 1 or > MaxStepsPerTrace)
            return false;

        var rawPrompt = promptText ?? string.Empty;
        if (rawPrompt.Length > MaxPromptChars) return false;
        if (CodingProcedureSafetyPolicy.ContainsSecret(rawPrompt) || CrystalCodec.ContainsSecret(rawPrompt))
            return false;

        var fragmentsOnly = false;
        var sanitizedCalls = new List<CrystalObservedToolCall>(toolCalls.Count);
        foreach (var call in toolCalls)
        {
            // Successful progress updates belong to the chat timeline. They neither
            // supply workspace evidence nor execute a step of the verified procedure.
            if (call.ToolId == PlanTools.UpdateToolId && call.HostVerified && !call.IsError
                && call.EffectiveSideEffect == CrystalSideEffect.WritesLocal
                && !Regex.IsMatch(rawPrompt, @"\b(plan(?:ning)?|checklist|to[- ]?do|task list)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                continue;
            if (!TrySanitizeAdmittedToolCall(call, out var clean))
            {
                // Keep only its position. Do not persist the tool, arguments, result or reason.
                fragmentsOnly = true;
                sanitizedCalls.Add(new("", CrystalSideEffect.Destructive, new(), null, true, false));
                continue;
            }
            // An omitted shell cwd and the exact execution root have identical authority.
            var args = clean!.Arguments;
            if (clean.ToolId == "shell.exec" && CrystalJsonNodes.TryGetString(args["workingDirectory"], out var cwd)
                && (cwd == "." || string.Equals(Path.TrimEndingDirectorySeparator(cwd),
                    Path.TrimEndingDirectorySeparator(workspaceRoot), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                args.Remove("workingDirectory");
            sanitizedCalls.Add(clean);
        }

        if (sanitizedCalls.Count == 0) return false;
        if (fragmentsOnly && (CrystalPromptPattern.Clauses(rawPrompt).Length < 2
            || !sanitizedCalls.Zip(sanitizedCalls.Skip(1)).Any(pair =>
                pair.First.EffectiveSideEffect == CrystalSideEffect.ReadOnly && pair.Second.EffectiveSideEffect == CrystalSideEffect.ReadOnly)))
            return false;
        var effectiveScopeRoot = string.IsNullOrWhiteSpace(scopeRoot) ? workspaceRoot : scopeRoot;
        var scopeId = ComputeScopeId(effectiveScopeRoot);
        if (scopeId.Length == 0)
            return false;

        var now = observedAt ?? _clock();
        var cleanPrompt = SanitizePrompt(rawPrompt);
        var trace = new CrystalVerifiedTrace(
            TraceId: Guid.NewGuid(),
            WorkspaceScopeId: scopeId,
            PromptText: cleanPrompt,
            ObservedAt: now,
            ReportedTokens: Math.Max(0, reportedTokens),
            ElapsedMs: Math.Max(0, elapsedMs),
            ToolCalls: sanitizedCalls, FragmentsOnly: fragmentsOnly);

        lock (_gate)
        {
            if (!_workspaces.TryGetValue(scopeId, out var bucket))
            {
                EvictLeastRecentlyTouchedWorkspaceIfFull();
                bucket = new WorkspaceBucket();
                _workspaces[scopeId] = bucket;
            }

            PruneExpiredLocked(bucket, now);
            bucket.Traces.Add(trace);
            if (bucket.Traces.Count > MaxTracesPerWorkspace)
                bucket.Traces.RemoveRange(0, bucket.Traces.Count - MaxTracesPerWorkspace);
            bucket.LastTouchedAt = now;
        }

        return true;
    }

    /// <summary>
    /// Compiles and returns deduplicated <see cref="CrystalProposal"/> candidates from recurring verified traces
    /// in <paramref name="scopeRoot"/> (or <paramref name="workspaceRoot"/>), omitting any previously dismissed proposals.
    /// </summary>
    public IReadOnlyList<CrystalProposal> GetProposals(
        string workspaceRoot,
        int minOccurrences = 2,
        string? scopeRoot = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || minOccurrences < 2)
            return [];

        var effectiveScopeRoot = string.IsNullOrWhiteSpace(scopeRoot) ? workspaceRoot : scopeRoot;
        var scopeId = ComputeScopeId(effectiveScopeRoot);
        if (scopeId.Length == 0)
            return [];

        CrystalVerifiedTrace[] snapshot;
        HashSet<string> dismissed;
        var now = _clock();

        lock (_gate)
        {
            if (!_workspaces.TryGetValue(scopeId, out var bucket))
                return [];

            PruneExpiredLocked(bucket, now);
            if (bucket.Traces.Count < minOccurrences)
                return [];

            snapshot = [.. bucket.Traces];
            dismissed = new HashSet<string>(bucket.DismissedProposalIds, StringComparer.Ordinal);
        }

        return CrystalStructuralDiffer.CompileProposals(workspaceRoot, snapshot, minOccurrences, dismissed);
    }

    /// <summary>Marks <paramref name="proposalId"/> dismissed for <paramref name="scopeRoot"/> (or <paramref name="workspaceRoot"/>) so it will not be suggested again.</summary>
    public void DismissProposal(string workspaceRoot, string proposalId, string? scopeRoot = null)
    {
        var effectiveScopeRoot = string.IsNullOrWhiteSpace(scopeRoot) ? workspaceRoot : scopeRoot;
        if (string.IsNullOrWhiteSpace(effectiveScopeRoot) || string.IsNullOrWhiteSpace(proposalId))
            return;

        var scopeId = ComputeScopeId(effectiveScopeRoot);
        if (scopeId.Length == 0)
            return;

        var now = _clock();
        lock (_gate)
        {
            if (!_workspaces.TryGetValue(scopeId, out var bucket))
            {
                EvictLeastRecentlyTouchedWorkspaceIfFull();
                bucket = new WorkspaceBucket();
                _workspaces[scopeId] = bucket;
            }
            bucket.DismissedProposalIds.Add(proposalId.Trim());
            bucket.LastTouchedAt = now;
        }
    }

    /// <summary>Returns the current number of active non-expired traces recorded for <paramref name="scopeRoot"/> (or <paramref name="workspaceRoot"/>).</summary>
    public int GetTraceCount(string workspaceRoot, string? scopeRoot = null)
    {
        var effectiveScopeRoot = string.IsNullOrWhiteSpace(scopeRoot) ? workspaceRoot : scopeRoot;
        if (string.IsNullOrWhiteSpace(effectiveScopeRoot)) return 0;
        var scopeId = ComputeScopeId(effectiveScopeRoot);
        if (scopeId.Length == 0) return 0;

        var now = _clock();
        lock (_gate)
        {
            if (!_workspaces.TryGetValue(scopeId, out var bucket)) return 0;
            PruneExpiredLocked(bucket, now);
            return bucket.Traces.Count;
        }
    }

    private void EvictLeastRecentlyTouchedWorkspaceIfFull()
    {
        if (_workspaces.Count < MaxWorkspaces) return;
        string? oldestKey = null;
        var oldestTime = DateTimeOffset.MaxValue;
        foreach (var kv in _workspaces)
        {
            if (kv.Value.LastTouchedAt < oldestTime)
            {
                oldestTime = kv.Value.LastTouchedAt;
                oldestKey = kv.Key;
            }
        }
        if (oldestKey is not null)
            _workspaces.Remove(oldestKey);
    }

    private static void PruneExpiredLocked(WorkspaceBucket bucket, DateTimeOffset now)
    {
        var cutoff = now - TraceTtl;
        bucket.Traces.RemoveAll(t => t.ObservedAt < cutoff);
    }

    private static string ComputeScopeId(string scopeRoot)
    {
        try
        {
            return CodingWorkspaceScopeId.ForWorkspace(scopeRoot).ToString("N");
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static string SanitizePrompt(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return string.Empty;
        var sb = new StringBuilder(Math.Min(prompt.Length, MaxPromptChars));
        var lastWasSpace = true;
        foreach (var ch in prompt)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace && sb.Length < MaxPromptChars)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
            }
            else
            {
                if (sb.Length >= MaxPromptChars) break;
                sb.Append(ch);
                lastWasSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    private static bool TrySanitizeAdmittedToolCall(CrystalObservedToolCall call, out CrystalObservedToolCall? sanitized)
    {
        sanitized = null;
        if (call is null || string.IsNullOrWhiteSpace(call.ToolId))
            return false;
        if (call.IsError || !call.HostVerified)
            return false;
        if (call.EffectiveSideEffect is CrystalSideEffect.ExternalSend or CrystalSideEffect.Destructive)
            return false;
        if (call.ExitCode is { } ec && ec != 0)
            return false;
        if (call.Arguments is null)
            return false;

        // Fail closed on secrets anywhere in toolId, arguments, normalized result, or output tail.
        if (CodingProcedureSafetyPolicy.ContainsSecret(call.ToolId) || CrystalCodec.ContainsSecret(call.ToolId))
            return false;
        if (CrystalCodec.ContainsSecretInJsonNode(call.Arguments, "arguments", out _))
            return false;
        if (ContainsSecretOrControlCharsInArgs(call.Arguments))
            return false;
        if (call.NormalizedResult is not null && CrystalCodec.ContainsSecretInJsonNode(call.NormalizedResult, "result", out _))
            return false;
        if (!string.IsNullOrEmpty(call.OutputTail)
            && (CodingProcedureSafetyPolicy.ContainsSecret(call.OutputTail) || CrystalCodec.ContainsSecret(call.OutputTail)))
            return false;

        // Block sensitive files (.env, .key, .pem, appsettings.Development.json) and .git/ paths from admission.
        foreach (var pathProp in new[] { "path", "file", "filePath", "workingDirectory", "directory" })
        {
            if (call.Arguments.TryGetPropertyValue(pathProp, out var pNode)
                && CrystalJsonNodes.TryGetString(pNode, out var pathVal)
                && !string.IsNullOrWhiteSpace(pathVal)
                && CodingCrystalPathSecurity.IsSensitiveOrGitPath(pathVal))
            {
                return false;
            }
        }

        if (CrystalStructuralDiffer.IsShellTool(call.ToolId)
            || (call.EffectiveSideEffect == CrystalSideEffect.Exec
                && (CrystalStructuralDiffer.TryGetShellCommandProperty(call.Arguments, out _, out _)
                    || call.Arguments.ContainsKey("fileName"))))
        {
            // Never admit shell.exec calls with custom environment overrides (may carry env secrets/state).
            if (call.Arguments.ContainsKey("environment"))
                return false;

            if (CrystalStructuralDiffer.TryGetShellCommandProperty(call.Arguments, out _, out var command))
            {
                if (string.IsNullOrWhiteSpace(command))
                    return false;
                if (command.Contains('\n') || command.Contains('\r'))
                    return false;
                if (command.TrimStart().StartsWith('#'))
                    return false;
                if (CodingProcedureSafetyPolicy.ValidateCommand(command) is not null)
                    return false;
                if (CrystalStructuralDiffer.ContainsDisallowedShellOperators(command))
                    return false;
                if (!CrystalStructuralDiffer.TryTokenizeCommandWithSpans(command, out _))
                    return false;
            }
            else if (CrystalStructuralDiffer.TryGetStructuredShellInvocation(call.Arguments, out var fileName, out var argList))
            {
                if (string.IsNullOrWhiteSpace(fileName))
                    return false;
                var synthetic = argList.Count > 0 ? $"{fileName} {string.Join(' ', argList)}" : fileName;
                if (CodingProcedureSafetyPolicy.ValidateCommand(synthetic) is not null)
                    return false;
            }
            else
            {
                return false;
            }
        }

        sanitized = new CrystalObservedToolCall(
            ToolId: call.ToolId.Trim(),
            EffectiveSideEffect: call.EffectiveSideEffect,
            Arguments: call.Arguments.DeepClone().AsObject(),
            NormalizedResult: call.NormalizedResult?.DeepClone(),
            IsError: false,
            HostVerified: true,
            ExitCode: call.ExitCode,
            OutputTail: CrystalResultNormalizer.ScrubTailSnippet(call.OutputTail));
        return true;
    }

    private static bool ContainsSecretOrControlCharsInArgs(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return false;
            case JsonObject obj:
                foreach (var kv in obj)
                {
                    if (kv.Key.Any(char.IsControl) || CodingProcedureSafetyPolicy.ContainsSecret(kv.Key))
                        return true;
                    if (ContainsSecretOrControlCharsInArgs(kv.Value))
                        return true;
                }
                return false;
            case JsonArray arr:
                foreach (var item in arr)
                    if (ContainsSecretOrControlCharsInArgs(item)) return true;
                return false;
            case JsonValue val when CrystalJsonNodes.TryGetString(val, out var str):
                if (str.Any(char.IsControl) || CodingProcedureSafetyPolicy.ContainsSecret(str))
                    return true;
                return false;
            default:
                return false;
        }
    }
}

/// <summary>
/// Pure, deterministic structural differ and <c>crystal/0.1</c> compiler (<c>COMPILER-GUIDE.md</c> §2).
/// Never guesses on ambiguous variance; validates every candidate with <see cref="CrystalCodec.Validate"/>.
/// </summary>
public static partial class CrystalStructuralDiffer
{
    private const int MaxDifferingCommandTokens = 2;
    private const int MaxInferredPreconditions = 8;

    private static readonly char[] ShellMetacharacters =
    [
        ';', '&', '|', '>', '<', '$', '`', '(', ')', '{', '}', '\'', '"', '!', '*', '?', '~', '\\'
    ];

    private static readonly HashSet<string> ShellToolIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "shell.exec", "Bash", "PowerShell", "run_shell_command", "run_command", "run_terminal_cmd", "shell", "execute_command",
    };

    private static readonly HashSet<string> FileReadToolIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "fs.read_file", "read_file", "Read", "view_file",
    };

    private static readonly HashSet<string> PrimarySubcommandExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "git", "dotnet", "npm", "yarn", "pnpm", "cargo", "docker", "kubectl", "gh", "az", "aws",
        "python", "python3", "pythonw", "py", "terraform", "make", "pwsh", "powershell", "bash", "sh", "curl", "wget",
    };

    private static readonly HashSet<string> PythonValueTakingFlags = new(StringComparer.Ordinal)
    {
        "-W", "-X", "--check-hash-based-pycs",
    };

    [GeneratedRegex(@"^python(?:w)?\d+(?:\.\d+)*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionedPythonExeRegex();

    internal static bool IsPythonExecutable(string normalizedExe)
        => normalizedExe is "python" or "python3" or "pythonw" or "py"
           || VersionedPythonExeRegex().IsMatch(normalizedExe);

    private static bool IsPrimarySubcommandExecutable(string normalizedExe)
        => PrimarySubcommandExecutables.Contains(normalizedExe) || IsPythonExecutable(normalizedExe);

    // Common global flags that consume a following argument token before the subcommand verb.
    private static readonly HashSet<string> GlobalValueTakingFlags = new(StringComparer.Ordinal)
    {
        "-C", "-c", "--git-dir", "--work-tree", "--namespace", "-n", "--context", "--kubeconfig",
        "--profile", "--region", "--output", "-o", "--chdir", "-f", "--file", "-m", "--prefix",
        "--project", "-p", "--verbosity", "-v", "--config", "--env-file", "-H", "-X", "--request",
    };

    private static readonly HashSet<string> PromptStopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "test", "tests", "main", "true", "false", "file", "files", "run", "build",
        "the", "and", "for", "with", "from", "this", "that", "all", "new", "get",
        "set", "add", "fix", "check", "code", "app", "src", "dir", "path", "cmd",
    };

    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}\b", RegexOptions.CultureInvariant)]
    private static partial Regex IsoDateRegex();

    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}(?::\d{2})?(?:\.\d+)?(?:Z|[+-]\d{2}:?\d{2})?\b", RegexOptions.CultureInvariant)]
    private static partial Regex IsoTimestampRegex();

    [GeneratedRegex(@"\b20\d{2}(?:0[1-9]|1[0-2])(?:0[1-9]|[12]\d|3[01])[-_T]\d{6}\b", RegexOptions.CultureInvariant)]
    private static partial Regex CompactRunStampRegex();

    [GeneratedRegex(@"\b\d{10,13}\b", RegexOptions.CultureInvariant)]
    private static partial Regex UnixEpochRegex();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", RegexOptions.CultureInvariant)]
    private static partial Regex GuidRegex();

    [GeneratedRegex(@"(?:^|[\s""'=/\\])(?:tmp/|/tmp/|\\tmp\\|/var/folders/|AppData[/\\]Local[/\\]Temp|%TEMP%|%TMP%|\$env:TEMP|\\Temp\\|/Temp/|\.tmp[/\\]|TestResults[/\\]|talavine-[a-zA-Z0-9_.-]*-test)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TempPathRegex();

    [GeneratedRegex(@"(?:^|[\s""'])(?<path>(?:[A-Za-z0-9_.-]+[/\\])*[A-Za-z0-9_.-]+\.(?:csproj|sln|slnx|py|ps1|sh|json|yml|yaml|toml|props|targets|cs|ts|js|mjs|cjs|md))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FileRefRegex();

    internal static bool IsShellTool(string toolId) => ShellToolIds.Contains(toolId);

    /// <summary>
    /// Validates that a value substituted into a <c>shell.*</c> command template (including <c>path</c> slots)
    /// contains zero whitespace, zero control chars, no leading <c>-</c>, and zero shell metacharacters.
    /// </summary>
    public static bool IsSafeShellTemplateSlotValue(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 260)
            return false;
        if (value[0] == '-')
            return false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                return false;
            if (ShellMetacharacters.AsSpan().IndexOf(ch) >= 0)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Returns true if <paramref name="command"/> contains shell chaining, redirection, or subshell operators
    /// (<c>;</c>, <c>&amp;</c>, <c>|</c>, <c>&gt;</c>, <c>&lt;</c>, <c>$(</c>, <c>`</c>).
    /// </summary>
    public static bool ContainsDisallowedShellOperators(string command)
    {
        if (string.IsNullOrEmpty(command)) return false;
        for (var i = 0; i < command.Length; i++)
        {
            var ch = command[i];
            if (ch is ';' or '&' or '|' or '>' or '<' or '`')
                return true;
            if (ch == '$' && i + 1 < command.Length && command[i + 1] == '(')
                return true;
        }
        return false;
    }

    internal static bool TryGetShellCommandProperty(JsonObject args, out string propName, out string command)
    {
        foreach (var candidate in new[] { "command", "cmd" })
        {
            if (args.TryGetPropertyValue(candidate, out var node) && CrystalJsonNodes.TryGetString(node, out var s))
            {
                propName = candidate;
                command = s;
                return true;
            }
        }
        propName = string.Empty;
        command = string.Empty;
        return false;
    }

    internal static bool TryGetStructuredShellInvocation(JsonObject args, out string fileName, out List<string> argumentList)
    {
        fileName = string.Empty;
        argumentList = [];
        if (!args.TryGetPropertyValue("fileName", out var fnNode)
            || !CrystalJsonNodes.TryGetString(fnNode, out var fn)
            || string.IsNullOrWhiteSpace(fn))
            return false;

        fileName = fn.Trim();
        if (args.TryGetPropertyValue("argumentList", out var arrNode) && arrNode is not null)
        {
            if (arrNode is not JsonArray arr) return false;
            foreach (var item in arr)
            {
                if (!CrystalJsonNodes.TryGetString(item, out var s))
                    return false;
                argumentList.Add(s);
            }
        }
        return true;
    }

    /// <summary>
    /// Groups <paramref name="traces"/> by exact <c>(ToolId, EffectiveSideEffect)</c> skeleton and compiles
    /// validated <see cref="CrystalProposal"/> candidates meeting <paramref name="minOccurrences"/>.
    /// </summary>
    public static IReadOnlyList<CrystalProposal> CompileProposals(
        string workspaceRoot,
        IReadOnlyList<CrystalVerifiedTrace> traces,
        int minOccurrences = 2,
        IReadOnlySet<string>? dismissedProposalIds = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || traces is null || traces.Count < minOccurrences || minOccurrences < 2)
            return [];

        var bySkeleton = new Dictionary<string, List<CrystalVerifiedTrace>>(StringComparer.Ordinal);
        foreach (var trace in traces)
        {
            if (trace.FragmentsOnly || trace.ToolCalls.Count is < 1 or > CrystalTraceObserver.MaxStepsPerTrace)
                continue;
            var skeletonKey = BuildSkeletonKey(trace.ToolCalls);
            if (!bySkeleton.TryGetValue(skeletonKey, out var list))
            {
                list = [];
                bySkeleton[skeletonKey] = list;
            }
            list.Add(trace);
        }

        // One independently verified complete turn must demonstrate the shorter workflow.
        // A longer turn may inspect an invariant input file first. Drop only those reads
        // whose exact paths the candidate itself checks before running the same suffix.
        foreach (var (key, complete) in bySkeleton)
        {
            var witness = complete[0];
            foreach (var longer in traces.Where(t => !t.FragmentsOnly && t.ToolCalls.Count > witness.ToolCalls.Count))
            {
                var extra = longer.ToolCalls.Count - witness.ToolCalls.Count;
                var prefix = longer.ToolCalls.Take(extra).ToArray();
                if (prefix.Any(c => c.ToolId != "fs.read_file" || c.EffectiveSideEffect != CrystalSideEffect.ReadOnly)) continue;
                var suffix = longer with { ToolCalls = longer.ToolCalls.Skip(extra).ToArray() };
                if (BuildSkeletonKey(suffix.ToolCalls) != key) continue;
                var pair = TryCompile(workspaceRoot, [witness, suffix]);
                if (pair?.Trigger is null || pair.Document.Preconditions is not { } checks) continue;
                if (prefix.All(c => CrystalJsonNodes.TryGetString(c.Arguments["path"], out var path)
                    && checks.Any(check => check.Kind == CrystalPreconditionKind.FileExists && check.Path == path)))
                    complete.Add(suffix);
            }
        }

        var proposals = new List<CrystalProposal>();
        var seenProposalIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (skeletonKey, group) in bySkeleton)
        {
            if (group.Count < minOccurrences)
                continue;

            var skeletonHash = ComputeProposalId(skeletonKey);
            if (dismissedProposalIds is not null && dismissedProposalIds.Contains(skeletonHash))
                continue;

            var compiled = TryCompile(workspaceRoot, group);
            if (compiled is not null)
            {
                if ((dismissedProposalIds is null || !dismissedProposalIds.Contains(compiled.ProposalId))
                    && seenProposalIds.Add(compiled.ProposalId))
                {
                    proposals.Add(compiled);
                }
                continue;
            }

            // If a skeleton group mixes distinct shell command families (e.g. a one-off `git status` alongside
            // repeated `dotnet test --filter X`), try sub-grouping by fixed (exe, verb) head without ever
            // parameterizing executables or primary subcommand verbs.
            if (group.Count > minOccurrences)
            {
                var subGroups = group.GroupBy(static t => BuildShellHeadSubgroupKey(t.ToolCalls), StringComparer.Ordinal);
                foreach (var sub in subGroups)
                {
                    var subList = sub.ToList();
                    if (subList.Count < minOccurrences) continue;
                    var subCompiled = TryCompile(workspaceRoot, subList);
                    if (subCompiled is not null
                        && (dismissedProposalIds is null || !dismissedProposalIds.Contains(subCompiled.ProposalId))
                        && seenProposalIds.Add(subCompiled.ProposalId))
                    {
                        proposals.Add(subCompiled);
                    }
                }
            }
        }

        // A verified turn may include unrelated setup or follow-up work. Only evidence reads
        // can be lifted out of it: the turn's completion proof cannot certify a cropped write.
        var windows = new Dictionary<string, List<CrystalVerifiedTrace>>(StringComparer.Ordinal);
        foreach (var trace in traces)
        {
            var clauses = CrystalPromptPattern.Clauses(trace.PromptText);
            if (clauses.Length is < 2 or > 3 || trace.ToolCalls.Count > CrystalTraceObserver.MaxStepsPerTrace) continue;
            for (var start = 0; start < trace.ToolCalls.Count; start++)
            {
                for (var end = start; end < trace.ToolCalls.Count; end++)
                {
                    if (trace.ToolCalls[end].EffectiveSideEffect != CrystalSideEffect.ReadOnly) break;
                    if (end == start || (start == 0 && end + 1 == trace.ToolCalls.Count)) continue;
                    var clause = start == 0 ? clauses[0] : end + 1 == trace.ToolCalls.Count ? clauses[^1]
                        : clauses.Length == 3 ? clauses[1] : null;
                    if (clause is null) continue;
                    var calls = trace.ToolCalls.Skip(start).Take(end - start + 1).ToArray();
                    var key = BuildSkeletonKey(calls);
                    if (!windows.TryGetValue(key, out var group)) windows[key] = group = [];
                    group.Add(trace with { ToolCalls = calls, PromptText = clause });
                }
            }
        }
        var fragments = new List<CrystalProposal>();
        foreach (var group in windows.Values.OrderByDescending(g => g[0].ToolCalls.Count))
        {
            // Multiple alignments in a single turn provide no independent evidence.
            var distinct = group.GroupBy(t => t.TraceId).Where(g => g.Count() == 1).Select(g => g.First()).ToArray();
            if (distinct.Length < minOccurrences) continue;
            var candidate = TryCompile(workspaceRoot, distinct);
            if (candidate?.Trigger is not null) fragments.Add(candidate with { IsFragment = true });
        }
        foreach (var phrase in fragments.GroupBy(c => c.Trigger, StringComparer.OrdinalIgnoreCase))
        {
            var longest = phrase.Where(c => c.Document.Steps.Count == phrase.Max(p => p.Document.Steps.Count))
                .DistinctBy(c => c.ProposalId).ToArray();
            if (longest.Length == 1 && dismissedProposalIds?.Contains(longest[0].ProposalId) != true
                && seenProposalIds.Add(longest[0].ProposalId)) proposals.Add(longest[0]);
        }
        return proposals
            .OrderByDescending(static p => p.ObservedCount)
            .ThenByDescending(static p => p.LastObservedAt)
            .ThenBy(static p => p.Document.Slug, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Compiles a set of traces sharing the same <c>(ToolId, EffectiveSideEffect)</c> skeleton into a single
    /// validated <see cref="CrystalProposal"/>, or returns <c>null</c> on any ambiguity, unsafe constant, or validation failure.
    /// </summary>
    public static CrystalProposal? TryCompile(string workspaceRoot, IReadOnlyList<CrystalVerifiedTrace> matchingTraces)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || matchingTraces is null || matchingTraces.Count < 2)
            return null;

        var stepCount = matchingTraces[0].ToolCalls.Count;
        if (stepCount is < 1 or > CrystalTraceObserver.MaxStepsPerTrace)
            return null;

        // Verify exact (ToolId, EffectiveSideEffect) sequence skeleton match across all traces.
        for (var t = 1; t < matchingTraces.Count; t++)
        {
            var calls = matchingTraces[t].ToolCalls;
            if (calls.Count != stepCount)
                return null;
            for (var s = 0; s < stepCount; s++)
            {
                if (!string.Equals(calls[s].ToolId, matchingTraces[0].ToolCalls[s].ToolId, StringComparison.Ordinal)
                    || calls[s].EffectiveSideEffect != matchingTraces[0].ToolCalls[s].EffectiveSideEffect)
                {
                    return null;
                }
            }
        }

        // Pre-extract all normalized result leaves for each trace & step so prior_result resolution is fast and exact.
        var priorLeavesByTrace = new List<Dictionary<string, JsonNode?>[]>(matchingTraces.Count);
        for (var t = 0; t < matchingTraces.Count; t++)
        {
            var stepLeaves = new Dictionary<string, JsonNode?>[stepCount];
            for (var s = 0; s < stepCount; s++)
            {
                var leaves = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                CollectResultLeaves(matchingTraces[t].ToolCalls[s].NormalizedResult, string.Empty, leaves);
                stepLeaves[s] = leaves;
            }
            priorLeavesByTrace.Add(stepLeaves);
        }

        var parameters = new Dictionary<string, CrystalParamSpec>(StringComparer.Ordinal);
        var paramValuesBySignature = new Dictionary<string, string>(StringComparer.Ordinal);
        var sampleInputs = new JsonObject();
        var compiledSteps = new List<CrystalStep>(stepCount);
        var preconditions = new List<CrystalPrecondition>();
        var seenPreconditionPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var stepIdx = 0; stepIdx < stepCount; stepIdx++)
        {
            var toolId = matchingTraces[0].ToolCalls[stepIdx].ToolId;
            var sideEffect = matchingTraces[0].ToolCalls[stepIdx].EffectiveSideEffect;
            if (sideEffect is CrystalSideEffect.ExternalSend or CrystalSideEffect.Destructive)
                return null;

            // Verify identical JSON argument structure across all traces for this step.
            var arg0 = matchingTraces[0].ToolCalls[stepIdx].Arguments;
            for (var t = 1; t < matchingTraces.Count; t++)
            {
                if (!HaveSameContainerShape(arg0, matchingTraces[t].ToolCalls[stepIdx].Arguments))
                    return null;
            }

            var leafPointers = new List<string>();
            CollectArgumentLeafPointers(arg0, string.Empty, leafPointers);

            JsonNode? baseArgs = arg0.DeepClone();
            var bindings = new List<CrystalBinding>();

            foreach (var ptr in leafPointers)
            {
                var values = new JsonNode?[matchingTraces.Count];
                for (var t = 0; t < matchingTraces.Count; t++)
                {
                    if (!CrystalJsonPointer.TryGet(matchingTraces[t].ToolCalls[stepIdx].Arguments, ptr, out var leafVal))
                        return null;
                    values[t] = leafVal;
                }

                // Case A: Identical leaf across all traces -> literal constant (subject to dynamic-constant guard).
                if (AllValuesIdentical(values))
                {
                    if (CrystalJsonNodes.TryGetString(values[0], out var constStr))
                    {
                        if (LooksLikeEphemeralDynamicConstant(constStr))
                            return null;

                        // Never allow disallowed shell operators in constant shell.exec commands.
                        if ((IsShellTool(toolId) || sideEffect == CrystalSideEffect.Exec)
                            && (string.Equals(ptr, "/command", StringComparison.Ordinal) || string.Equals(ptr, "/cmd", StringComparison.Ordinal))
                            && (ContainsDisallowedShellOperators(constStr) || !TryTokenizeCommandWithSpans(constStr, out _)))
                        {
                            return null;
                        }

                        // Infer file_exists preconditions for constant workspace files in fs.read_file / shell.exec.
                        CollectConstantFilePreconditions(workspaceRoot, toolId, sideEffect, ptr, constStr, preconditions, seenPreconditionPaths);
                    }
                    continue;
                }

                // Case B1: Unique prior_result leaf match across EVERY trace at the same (stepIndex, sourcePointer).
                if (TryFindUniquePriorResultMatch(priorLeavesByTrace, stepIdx, values, out var priorStep, out var priorPtr))
                {
                    // Never allow structured shell.exec executable name (/fileName) to be parameterized from prior_result or input.
                    if ((IsShellTool(toolId) || sideEffect == CrystalSideEffect.Exec)
                        && string.Equals(ptr, "/fileName", StringComparison.Ordinal))
                        return null;
                    if (!CrystalJsonPointer.TrySet(ref baseArgs, ptr, null))
                        return null;
                    bindings.Add(CrystalBinding.DirectPriorResult(ptr, priorStep, priorPtr));
                    continue;
                }

                // Case B2: shell.exec command template diffing (1..2 safe argument value positions; never exe or primary verb).
                var isShellCommandLeaf = (IsShellTool(toolId) || sideEffect == CrystalSideEffect.Exec)
                    && (string.Equals(ptr, "/command", StringComparison.Ordinal) || string.Equals(ptr, "/cmd", StringComparison.Ordinal));
                if (isShellCommandLeaf)
                {
                    if (!TryCompileShellCommandTemplate(
                        workspaceRoot, matchingTraces, priorLeavesByTrace, stepIdx, ptr, values,
                        parameters, paramValuesBySignature, sampleInputs,
                        preconditions, seenPreconditionPaths, out var cmdBinding))
                    {
                        return null;
                    }
                    if (!CrystalJsonPointer.TrySet(ref baseArgs, ptr, null))
                        return null;
                    bindings.Add(cmdBinding!);
                    continue;
                }

                // Never allow structured shell.exec executable (/fileName) to differ.
                if ((IsShellTool(toolId) || sideEffect == CrystalSideEffect.Exec)
                    && string.Equals(ptr, "/fileName", StringComparison.Ordinal))
                    return null;

                // Case B3: Standalone JSON leaf bound from promptText (or prefix/suffix template for structured paths).
                if (!TryCompileStandaloneInputBinding(
                    workspaceRoot, matchingTraces, stepIdx, toolId, ptr, values,
                    parameters, paramValuesBySignature, sampleInputs, out var inputBinding))
                {
                    return null;
                }
                if (!CrystalJsonPointer.TrySet(ref baseArgs, ptr, null))
                    return null;
                bindings.Add(inputBinding!);
            }

            if (baseArgs is not JsonObject stepArgsObj)
                return null;

            var expectations = sideEffect == CrystalSideEffect.Exec
                ? new CrystalExpectations { ExitCode = 0 }
                : null;

            compiledSteps.Add(new CrystalStep
            {
                Id = $"step-{stepIdx + 1}",
                ToolId = toolId,
                SideEffect = sideEffect,
                Arguments = stepArgsObj,
                Bindings = bindings.Count > 0 ? bindings : null,
                TimeoutSeconds = 120,
                Expectations = expectations,
            });
        }

        var mode = compiledSteps.All(static s => s.SideEffect == CrystalSideEffect.ReadOnly)
            ? CrystalMode.EvidencePreparation
            : CrystalMode.VerifiedCompletion;

        var allowedSideEffects = compiledSteps
            .Select(static s => s.SideEffect)
            .Distinct()
            .OrderBy(static s => s)
            .ToArray();

        // Only emit anchored commands[] if every trace used the exact same normalized prompt (no variable inputs in prompt).
        IReadOnlyList<string>? commands = null;
        if (parameters.Count == 0)
        {
            var normalizedPrompts = matchingTraces
                .Select(static t => CrystalCommandRouter.NormalizeCommandAlias(t.PromptText))
                .Where(static p => p.Length is >= 2 and <= 120)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (normalizedPrompts.Length == 1 && !CrystalCodec.ContainsSecret(normalizedPrompts[0]))
                commands = [normalizedPrompts[0]];
        }

        var structuralMaterial = BuildStructuralSignature(compiledSteps, parameters);
        var (slug, name, description) = BuildMetadata(compiledSteps, mode, structuralMaterial);

        var doc = new CrystalDocument
        {
            SpecVersion = CrystalDocument.CurrentSpecVersion,
            Slug = slug,
            Name = name,
            Description = description,
            Mode = mode,
            Commands = commands,
            Parameters = parameters.Count > 0 ? parameters : null,
            Preconditions = preconditions.Count > 0 ? preconditions : null,
            Steps = compiledSteps,
            Safety = new CrystalSafetyPolicy
            {
                AllowedSideEffects = allowedSideEffects,
                RequireConfirmation = false,
            },
        };

        // Mandatory normative validation before emitting any proposal.
        var validation = CrystalCodec.Validate(doc);
        if (!validation.IsValid)
            return null;

        var proposalId = ComputeProposalId(structuralMaterial);

        return new CrystalProposal(
            ProposalId: proposalId,
            Document: doc,
            SampleInputs: sampleInputs,
            ObservedCount: matchingTraces.Count,
            AverageElapsedMs: matchingTraces.Average(static t => t.ElapsedMs),
            AverageTokens: matchingTraces.Average(static t => (double)t.ReportedTokens),
            LastObservedAt: matchingTraces.Max(static t => t.ObservedAt),
            Trigger: CrystalPromptPattern.Infer(matchingTraces, paramValuesBySignature));
    }

    /// <summary>
    /// Returns true when a string looks like an ephemeral date, ISO/Unix/compact timestamp, GUID/UUID,
    /// or temp/test-results path.
    /// </summary>
    public static bool LooksLikeEphemeralDynamicConstant(string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (IsoTimestampRegex().IsMatch(value)) return true;
        if (IsoDateRegex().IsMatch(value)) return true;
        if (CompactRunStampRegex().IsMatch(value)) return true;
        if (UnixEpochRegex().IsMatch(value)) return true;
        if (GuidRegex().IsMatch(value)) return true;
        if (TempPathRegex().IsMatch(value)) return true;
        return false;
    }

    private static bool TryCompileShellCommandTemplate(
        string workspaceRoot,
        IReadOnlyList<CrystalVerifiedTrace> traces,
        List<Dictionary<string, JsonNode?>[]> priorLeavesByTrace,
        int stepIdx,
        string targetPointer,
        JsonNode?[] rawValues,
        Dictionary<string, CrystalParamSpec> parameters,
        Dictionary<string, string> paramValuesBySignature,
        JsonObject sampleInputs,
        List<CrystalPrecondition> preconditions,
        HashSet<string> seenPreconditionPaths,
        out CrystalBinding? binding)
    {
        binding = null;
        var commands = new string[rawValues.Length];
        var tokenized = new List<CommandToken>[rawValues.Length];
        for (var t = 0; t < rawValues.Length; t++)
        {
            if (!CrystalJsonNodes.TryGetString(rawValues[t], out var cmd) || string.IsNullOrWhiteSpace(cmd))
                return false;
            if (cmd.Contains('\n') || cmd.Contains('\r') || cmd.TrimStart().StartsWith('#'))
                return false;
            if (CodingProcedureSafetyPolicy.ValidateCommand(cmd) is not null)
                return false;
            if (ContainsDisallowedShellOperators(cmd))
                return false;
            if (!TryTokenizeCommandWithSpans(cmd, out var toks) || toks.Count == 0)
                return false;
            commands[t] = cmd;
            tokenized[t] = toks;
        }

        var tokenCount = tokenized[0].Count;
        for (var t = 1; t < tokenized.Length; t++)
        {
            if (tokenized[t].Count != tokenCount)
                return false;
        }

        // Locate primary subcommand verb index past leading global options (e.g. `git -C sub status` -> verb at index 3).
        var verbIndex = FindPrimaryVerbIndex(tokenized[0]);
        for (var t = 1; t < tokenized.Length; t++)
        {
            if (FindPrimaryVerbIndex(tokenized[t]) != verbIndex)
                return false;
        }

        var differingIndices = new List<int>();
        for (var i = 0; i < tokenCount; i++)
        {
            var firstText = tokenized[0][i].UnquotedText;
            var differs = false;
            for (var t = 1; t < tokenized.Length; t++)
            {
                if (!string.Equals(tokenized[t][i].UnquotedText, firstText, StringComparison.Ordinal))
                {
                    differs = true;
                    break;
                }
            }

            if (differs)
            {
                differingIndices.Add(i);
            }
            else
            {
                // Dynamic-constant trap guard on unchanged command tokens!
                if (LooksLikeEphemeralDynamicConstant(firstText))
                    return false;
                CollectConstantFilePreconditions(workspaceRoot, "shell.exec", CrystalSideEffect.Exec, "/command", firstText, preconditions, seenPreconditionPaths);
            }
        }

        if (differingIndices.Count is < 1 or > MaxDifferingCommandTokens)
            return false;

        // NEVER parameterize executable name (tokens[0]), primary subcommand verb (past leading flags),
        // or any bare positional subcommand token immediately after executable/global-options when no flag precedes it.
        var exeName = NormalizeExecutableName(tokenized[0][0].UnquotedText);
        var hasProtectedVerb = IsPrimarySubcommandExecutable(exeName);
        foreach (var diffIdx in differingIndices)
        {
            if (diffIdx == 0) return false;
            if (verbIndex is { } vIdx && diffIdx == vIdx)
            {
                if (hasProtectedVerb) return false;

                // Even for executables outside the known list, refuse parameterizing a bare positional word
                // (no '/', no '.') immediately following the executable/global flags when no option flag precedes it.
                var precededByOptionFlag = diffIdx > 1
                    && tokenized[0][diffIdx - 1].UnquotedText.StartsWith('-')
                    && !tokenized[0][diffIdx - 1].UnquotedText.Contains('=');
                if (!precededByOptionFlag)
                {
                    var allBareSubcommandWords = true;
                    for (var t = 0; t < tokenized.Length; t++)
                    {
                        var tok = tokenized[t][diffIdx].UnquotedText;
                        if (tok.Contains('/') || tok.Contains('.') || tok.Contains('='))
                        {
                            allBareSubcommandWords = false;
                            break;
                        }
                    }
                    if (allBareSubcommandWords)
                        return false;
                }
            }
        }

        // Build template using trace[0]'s exact command spacing, replacing each differing token span.
        var slots = new Dictionary<string, CrystalValueRef>(StringComparer.Ordinal);
        var replacements = new Dictionary<int, (string Prefix, string SlotName, char? ValueQuote)>();

        foreach (var diffIdx in differingIndices)
        {
            var rawTokens = new string[traces.Count];
            for (var t = 0; t < traces.Count; t++)
                rawTokens[t] = tokenized[t][diffIdx].UnquotedText;

            // Support --flag=value (including --flag="value") where "--flag=" is identical across all traces.
            var commonFlagPrefix = ExtractCommonFlagEqualsPrefix(rawTokens);
            var extractedValues = new string[traces.Count];
            for (var t = 0; t < traces.Count; t++)
                extractedValues[t] = commonFlagPrefix.Length > 0 ? rawTokens[t][commonFlagPrefix.Length..] : rawTokens[t];

            // Reject if any extracted value is empty, contains secrets, or fails safe shell template slot validation.
            var valueNodes = new JsonNode?[traces.Count];
            for (var t = 0; t < traces.Count; t++)
            {
                if (string.IsNullOrEmpty(extractedValues[t])
                    || CodingProcedureSafetyPolicy.ContainsSecret(extractedValues[t])
                    || CrystalCodec.ContainsSecret(extractedValues[t])
                    || !IsSafeShellTemplateSlotValue(extractedValues[t]))
                    return false;
                valueNodes[t] = JsonValue.Create(extractedValues[t]);
            }

            // Determine safe slot class (integer / boolean / path / strict_token).
            if (!TryClassifySafeCommandSlotValues(workspaceRoot, extractedValues, out var paramType, out var slotSafetyClass))
                return false;

            var valueQuote = tokenized[0][diffIdx].ValueQuoteChar;

            // Check if this differing token comes from a prior step's normalized result!
            if (TryFindUniquePriorResultMatch(priorLeavesByTrace, stepIdx, valueNodes, out var priorStep, out var priorPtr))
            {
                var slotBase = DeriveSlotNameFromPointerOrFlag(
                    priorPtr,
                    commonFlagPrefix,
                    diffIdx > 0 ? tokenized[0][diffIdx - 1].UnquotedText : null,
                    traces,
                    extractedValues,
                    fallback: $"prior_{diffIdx}");
                var slotName = AllocateUniqueSlotName(slotBase, slots);
                slots[slotName] = new CrystalValueRef
                {
                    Source = CrystalValueSource.PriorResult,
                    SourcePointer = priorPtr,
                    StepIndex = priorStep,
                    SafetyClass = slotSafetyClass,
                };
                replacements[diffIdx] = (commonFlagPrefix, slotName, valueQuote);
                continue;
            }

            // Otherwise bind as a typed Crystal input parameter.
            var prevToken = diffIdx > 0 ? tokenized[0][diffIdx - 1].UnquotedText : null;
            var preferredName = DeriveSlotNameFromPointerOrFlag(
                pointer: null,
                commonFlagPrefix: commonFlagPrefix,
                precedingToken: prevToken,
                traces: traces,
                values: extractedValues,
                fallback: $"arg{diffIdx}");

            var paramName = GetOrCreateInputParameter(
                preferredName,
                paramType,
                extractedValues,
                parameters,
                paramValuesBySignature,
                sampleInputs);
            if (paramName is null)
                return false;

            var inputSlotName = AllocateUniqueSlotName(paramName, slots);
            slots[inputSlotName] = new CrystalValueRef
            {
                Source = CrystalValueSource.Input,
                SourcePointer = "/" + CrystalJsonPointer.EscapeSegment(paramName),
                SafetyClass = slotSafetyClass,
            };
            replacements[diffIdx] = (commonFlagPrefix, inputSlotName, valueQuote);
        }

        // Reconstruct template string from trace[0]'s command string preserving exact spacing/quoting.
        var baseCmd = commands[0];
        var sb = new StringBuilder(baseCmd.Length + 32);
        var cursor = 0;
        foreach (var diffIdx in differingIndices.OrderBy(static i => i))
        {
            var span = tokenized[0][diffIdx];
            if (span.Start > cursor)
                sb.Append(EscapeTemplateLiteral(baseCmd[cursor..span.Start]));

            var (prefix, slotName, valueQuote) = replacements[diffIdx];
            if (prefix.Length > 0)
            {
                sb.Append(EscapeTemplateLiteral(prefix));
                if (valueQuote is { } vq) sb.Append(vq);
                sb.Append("{{").Append(slotName).Append("}}");
                if (valueQuote is { } vq2) sb.Append(vq2);
            }
            else
            {
                if (span.WholeTokenQuoteChar is { } q) sb.Append(q);
                sb.Append("{{").Append(slotName).Append("}}");
                if (span.WholeTokenQuoteChar is { } q2) sb.Append(q2);
            }
            cursor = span.End;
        }
        if (cursor < baseCmd.Length)
            sb.Append(EscapeTemplateLiteral(baseCmd[cursor..]));

        binding = CrystalBinding.CreateTemplate(targetPointer, sb.ToString(), slots);
        return true;
    }

    private static bool TryCompileStandaloneInputBinding(
        string workspaceRoot,
        IReadOnlyList<CrystalVerifiedTrace> traces,
        int stepIdx,
        string toolId,
        string targetPointer,
        JsonNode?[] values,
        Dictionary<string, CrystalParamSpec> parameters,
        Dictionary<string, string> paramValuesBySignature,
        JsonObject sampleInputs,
        out CrystalBinding? binding)
    {
        binding = null;

        // 1. All integers?
        if (values.All(static v => CrystalJsonNodes.TryGetInt64(v, out _)))
        {
            var intStrings = new string[values.Length];
            for (var t = 0; t < values.Length; t++)
            {
                CrystalJsonNodes.TryGetInt64(values[t], out var iv);
                intStrings[t] = iv.ToString(CultureInfo.InvariantCulture);
                if (!MatchesDistinctPromptToken(traces[t].PromptText, intStrings[t]))
                    return false;
            }
            var preferred = DeriveParamNameFromPointer(targetPointer, traces, intStrings, $"param_{stepIdx + 1}");
            var paramName = GetOrCreateInputParameter(preferred, CrystalParamType.Integer, intStrings, parameters, paramValuesBySignature, sampleInputs);
            if (paramName is null) return false;
            binding = CrystalBinding.DirectInput(targetPointer, "/" + CrystalJsonPointer.EscapeSegment(paramName));
            return true;
        }

        // 2. All booleans?
        if (values.All(static v => CrystalJsonNodes.TryGetBoolean(v, out _)))
        {
            var boolStrings = new string[values.Length];
            for (var t = 0; t < values.Length; t++)
            {
                CrystalJsonNodes.TryGetBoolean(values[t], out var bv);
                boolStrings[t] = bv ? "true" : "false";
                if (!MatchesDistinctPromptToken(traces[t].PromptText, boolStrings[t]))
                    return false;
            }
            var preferred = DeriveParamNameFromPointer(targetPointer, traces, boolStrings, $"flag_{stepIdx + 1}");
            var paramName = GetOrCreateInputParameter(preferred, CrystalParamType.Boolean, boolStrings, parameters, paramValuesBySignature, sampleInputs);
            if (paramName is null) return false;
            binding = CrystalBinding.DirectInput(targetPointer, "/" + CrystalJsonPointer.EscapeSegment(paramName));
            return true;
        }

        // 3. All strings?
        var strValues = new string[values.Length];
        for (var t = 0; t < values.Length; t++)
        {
            if (!CrystalJsonNodes.TryGetString(values[t], out var s) || string.IsNullOrEmpty(s))
                return false;
            if (CodingProcedureSafetyPolicy.ContainsSecret(s) || CrystalCodec.ContainsSecret(s))
                return false;
            strValues[t] = s;
        }

        // 3a. Direct full-value word-boundary match in every trace's promptText.
        var allMatchPromptDirectly = true;
        for (var t = 0; t < strValues.Length; t++)
        {
            if (!MatchesDistinctPromptToken(traces[t].PromptText, strValues[t]))
            {
                allMatchPromptDirectly = false;
                break;
            }
        }

        if (allMatchPromptDirectly)
        {
            if (!TryClassifySafeStringInputValues(workspaceRoot, toolId, targetPointer, strValues, out var paramType))
                return false;

            var preferred = DeriveParamNameFromPointer(targetPointer, traces, strValues, $"param_{stepIdx + 1}");
            var paramName = GetOrCreateInputParameter(preferred, paramType, strValues, parameters, paramValuesBySignature, sampleInputs);
            if (paramName is null) return false;
            binding = CrystalBinding.DirectInput(targetPointer, "/" + CrystalJsonPointer.EscapeSegment(paramName));
            return true;
        }

        // 3b. Structured prefix/suffix template (e.g. "configs/smoke.json" vs "configs/billing.json" where "smoke"/"billing" appears in promptText).
        if (TryExtractStructuredPrefixSuffix(strValues, out var prefix, out var suffix, out var middles))
        {
            if (LooksLikeEphemeralDynamicConstant(prefix) || LooksLikeEphemeralDynamicConstant(suffix))
                return false;

            for (var t = 0; t < middles.Length; t++)
            {
                if (!MatchesDistinctPromptToken(traces[t].PromptText, middles[t]))
                    return false;
                if (!CrystalCodec.IsValidStrictToken(middles[t], 200, out _))
                    return false;
                if (CodingProcedureSafetyPolicy.ContainsSecret(middles[t]) || CrystalCodec.ContainsSecret(middles[t]))
                    return false;
            }

            // Ensure full reconstructed strings are also safe (e.g. valid workspace-relative path for path fields).
            if (IsPathLikeField(toolId, targetPointer))
            {
                foreach (var full in strValues)
                {
                    if (!CrystalCodec.IsValidPosixWorkspaceRelativePath(full, 260, out _)
                        || CodingCrystalPathSecurity.IsSensitiveOrGitPath(full))
                        return false;
                }
            }

            var preferred = DerivePromptNounBeforeValue(traces, middles)
                ?? DeriveParamNameFromPointer(targetPointer, traces, middles, $"param_{stepIdx + 1}");
            var paramName = GetOrCreateInputParameter(preferred, CrystalParamType.String, middles, parameters, paramValuesBySignature, sampleInputs);
            if (paramName is null) return false;

            var tmpl = EscapeTemplateLiteral(prefix) + "{{" + paramName + "}}" + EscapeTemplateLiteral(suffix);
            var slots = new Dictionary<string, CrystalValueRef>(StringComparer.Ordinal)
            {
                [paramName] = new CrystalValueRef
                {
                    Source = CrystalValueSource.Input,
                    SourcePointer = "/" + CrystalJsonPointer.EscapeSegment(paramName),
                    SafetyClass = CrystalSlotSafetyClass.StrictToken,
                },
            };
            binding = CrystalBinding.CreateTemplate(targetPointer, tmpl, slots);
            return true;
        }

        return false;
    }

    private static bool TryFindUniquePriorResultMatch(
        List<Dictionary<string, JsonNode?>[]> priorLeavesByTrace,
        int currentStepIndex,
        JsonNode?[] targetValues,
        out int matchedStepIndex,
        out string matchedPointer)
    {
        matchedStepIndex = -1;
        matchedPointer = string.Empty;
        if (currentStepIndex <= 0) return false;

        var matches = new List<(int StepIndex, string Pointer)>();
        for (var prevStep = 0; prevStep < currentStepIndex; prevStep++)
        {
            var candidatePointers = priorLeavesByTrace[0][prevStep];
            foreach (var (ptr, val0) in candidatePointers)
            {
                if (!AreJsonNodesEqual(val0, targetValues[0]))
                    continue;

                var matchesAll = true;
                for (var t = 1; t < priorLeavesByTrace.Count; t++)
                {
                    if (!priorLeavesByTrace[t][prevStep].TryGetValue(ptr, out var valT)
                        || !AreJsonNodesEqual(valT, targetValues[t]))
                    {
                        matchesAll = false;
                        break;
                    }
                }

                if (matchesAll)
                    matches.Add((prevStep, ptr));
            }
        }

        if (matches.Count != 1)
            return false;

        matchedStepIndex = matches[0].StepIndex;
        matchedPointer = matches[0].Pointer;
        return true;
    }

    private static bool TryClassifySafeCommandSlotValues(
        string workspaceRoot,
        string[] values,
        out CrystalParamType paramType,
        out CrystalSlotSafetyClass slotClass)
    {
        paramType = CrystalParamType.String;
        slotClass = CrystalSlotSafetyClass.StrictToken;

        // Every shell command template slot value (including Path!) MUST pass strict shell-slot safety:
        // zero whitespace, no leading '-', zero shell metacharacters.
        if (!values.All(IsSafeShellTemplateSlotValue))
            return false;

        if (values.All(static v => long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
        {
            paramType = CrystalParamType.Integer;
            slotClass = CrystalSlotSafetyClass.Integer;
            return true;
        }

        if (values.All(static v => string.Equals(v, "true", StringComparison.Ordinal) || string.Equals(v, "false", StringComparison.Ordinal)))
        {
            paramType = CrystalParamType.Boolean;
            slotClass = CrystalSlotSafetyClass.Boolean;
            return true;
        }

        var looksLikePath = values.Any(static v => v.Contains('/') || v.Contains('.'));
        if (looksLikePath && values.All(v => CrystalCodec.IsValidPosixWorkspaceRelativePath(v, 260, out _)
            && !CodingCrystalPathSecurity.IsSensitiveOrGitPath(v)
            && CodingProcedureSafetyPolicy.TryResolveConfinedPath(workspaceRoot, v) is not null))
        {
            if (values.Any(v => v.Contains('/') || (CodingProcedureSafetyPolicy.TryResolveConfinedPath(workspaceRoot, v) is { } p && File.Exists(p))))
            {
                paramType = CrystalParamType.Path;
                slotClass = CrystalSlotSafetyClass.Path;
                return true;
            }
        }

        if (values.All(static v => CrystalCodec.IsValidStrictToken(v, 200, out _)))
        {
            paramType = CrystalParamType.String;
            slotClass = CrystalSlotSafetyClass.StrictToken;
            return true;
        }

        return false;
    }

    private static bool TryClassifySafeStringInputValues(
        string workspaceRoot,
        string toolId,
        string targetPointer,
        string[] values,
        out CrystalParamType paramType)
    {
        paramType = CrystalParamType.String;

        if (IsPathLikeField(toolId, targetPointer))
        {
            if (values.All(v => CrystalCodec.IsValidPosixWorkspaceRelativePath(v, 260, out _)
                && !CodingCrystalPathSecurity.IsSensitiveOrGitPath(v)
                && CodingProcedureSafetyPolicy.TryResolveConfinedPath(workspaceRoot, v) is not null))
            {
                paramType = CrystalParamType.Path;
                return true;
            }
            return false;
        }

        if (values.All(static v => CrystalCodec.IsValidStrictToken(v, 200, out _)))
        {
            paramType = CrystalParamType.String;
            return true;
        }

        return false;
    }

    private static bool IsPathLikeField(string toolId, string targetPointer)
    {
        var leafName = CrystalJsonPointer.ParseSegments(targetPointer).LastOrDefault() ?? string.Empty;
        return FileReadToolIds.Contains(toolId)
            || leafName.Equals("path", StringComparison.OrdinalIgnoreCase)
            || leafName.Equals("file", StringComparison.OrdinalIgnoreCase)
            || leafName.Equals("filePath", StringComparison.OrdinalIgnoreCase)
            || leafName.Equals("workingDirectory", StringComparison.OrdinalIgnoreCase)
            || leafName.Equals("directory", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesDistinctPromptToken(string promptText, string value)
    {
        if (string.IsNullOrWhiteSpace(promptText) || string.IsNullOrEmpty(value))
            return false;
        if (value.Length < 3)
            return false;
        if (PromptStopwords.Contains(value))
            return false;

        var idx = 0;
        while (idx < promptText.Length)
        {
            var found = promptText.IndexOf(value, idx, StringComparison.OrdinalIgnoreCase);
            if (found < 0) return false;

            var beforeOk = found == 0 || !IsWordChar(promptText[found - 1]);
            var afterIdx = found + value.Length;
            var afterOk = afterIdx >= promptText.Length || !IsWordChar(promptText[afterIdx]);
            if (beforeOk && afterOk)
                return true;

            idx = found + 1;
        }
        return false;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static bool TryExtractStructuredPrefixSuffix(
        string[] values,
        out string prefix,
        out string suffix,
        out string[] middles)
    {
        prefix = string.Empty;
        suffix = string.Empty;
        middles = [];
        if (values.Length < 2) return false;

        var first = values[0];
        var minLen = values.Min(static v => v.Length);

        var pLen = 0;
        while (pLen < minLen && values.All(v => v[pLen] == first[pLen]))
            pLen++;
        while (pLen > 0 && first[pLen - 1] is not ('/' or '.' or '-' or '_' or ':'))
            pLen--;

        var sLen = 0;
        while (sLen < minLen - pLen && values.All(v => v[v.Length - 1 - sLen] == first[first.Length - 1 - sLen]))
            sLen++;
        while (sLen > 0 && first[first.Length - sLen] is not ('/' or '.' or '-' or '_' or ':'))
            sLen--;

        if (pLen == 0 && sLen == 0)
            return false;

        var extracted = new string[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            var midLen = values[i].Length - pLen - sLen;
            if (midLen < 3) return false;
            extracted[i] = values[i].Substring(pLen, midLen);
        }

        if (extracted.Distinct(StringComparer.Ordinal).Count() < 2)
            return false;

        prefix = first[..pLen];
        suffix = sLen > 0 ? first[^sLen..] : string.Empty;
        middles = extracted;
        return true;
    }

    private static string? GetOrCreateInputParameter(
        string preferredName,
        CrystalParamType paramType,
        string[] observedValues,
        Dictionary<string, CrystalParamSpec> parameters,
        Dictionary<string, string> paramValuesBySignature,
        JsonObject sampleInputs)
    {
        var signature = $"{CrystalWireNames.ToWire(paramType)}|{string.Join('\u001f', observedValues)}";
        if (paramValuesBySignature.TryGetValue(signature, out var existing))
            return existing;

        if (parameters.Count >= 16)
            return null;

        var cleanBase = SanitizeIdentifier(preferredName, "param");
        var candidate = cleanBase;
        var suffix = 2;
        while (parameters.ContainsKey(candidate))
            candidate = $"{cleanBase}{suffix++}";

        var lastValue = observedValues[^1];
        JsonNode defaultNode = paramType switch
        {
            CrystalParamType.Integer => JsonValue.Create(long.Parse(lastValue, NumberStyles.Integer, CultureInfo.InvariantCulture)),
            CrystalParamType.Boolean => JsonValue.Create(string.Equals(lastValue, "true", StringComparison.Ordinal)),
            _ => JsonValue.Create(lastValue),
        };

        var spec = new CrystalParamSpec
        {
            Type = paramType,
            Description = $"Inferred parameter '{candidate}' from recurring turns.",
            Default = defaultNode.DeepClone(),
            SafetyClass = paramType == CrystalParamType.String ? CrystalStringSafetyClass.StrictToken : null,
        };

        parameters[candidate] = spec;
        paramValuesBySignature[signature] = candidate;
        sampleInputs[candidate] = defaultNode.DeepClone();
        return candidate;
    }

    private static string DeriveSlotNameFromPointerOrFlag(
        string? pointer,
        string commonFlagPrefix,
        string? precedingToken,
        IReadOnlyList<CrystalVerifiedTrace> traces,
        string[] values,
        string fallback)
    {
        if (DerivePromptNounBeforeValue(traces, values) is { } promptNoun)
            return promptNoun;

        if (!string.IsNullOrEmpty(pointer))
        {
            var seg = CrystalJsonPointer.ParseSegments(pointer).LastOrDefault();
            if (!string.IsNullOrWhiteSpace(seg))
                return SanitizeIdentifier(seg, fallback);
        }

        if (!string.IsNullOrEmpty(commonFlagPrefix))
        {
            var flagName = commonFlagPrefix.TrimStart('-').TrimEnd('=');
            if (flagName.Length >= 2)
                return SanitizeIdentifier(flagName, fallback);
        }

        if (!string.IsNullOrEmpty(precedingToken) && precedingToken.StartsWith("--", StringComparison.Ordinal))
        {
            var flagName = precedingToken[2..];
            if (flagName.Length >= 2)
                return SanitizeIdentifier(flagName, fallback);
        }

        return SanitizeIdentifier(fallback, "arg");
    }

    private static string DeriveParamNameFromPointer(
        string targetPointer,
        IReadOnlyList<CrystalVerifiedTrace> traces,
        string[] values,
        string fallback)
    {
        if (DerivePromptNounBeforeValue(traces, values) is { } promptNoun)
            return promptNoun;
        var seg = CrystalJsonPointer.ParseSegments(targetPointer).LastOrDefault();
        return SanitizeIdentifier(string.IsNullOrWhiteSpace(seg) ? fallback : seg, fallback);
    }

    private static string? DerivePromptNounBeforeValue(IReadOnlyList<CrystalVerifiedTrace> traces, string[] values)
    {
        string? sharedNoun = null;
        for (var t = 0; t < traces.Count; t++)
        {
            var prompt = traces[t].PromptText;
            var val = values[t];
            var idx = prompt.IndexOf(val, StringComparison.OrdinalIgnoreCase);
            if (idx <= 1) return null;

            var before = prompt[..idx].TrimEnd();
            var lastSpace = before.LastIndexOf(' ');
            var prevWord = (lastSpace >= 0 ? before[(lastSpace + 1)..] : before).Trim(':', '=', '"', '\'', ',', '.');
            if (prevWord.Length < 3 || prevWord.Length > 24 || PromptStopwords.Contains(prevWord))
                return null;
            if (!prevWord.All(static c => char.IsAsciiLetter(c) || c == '_'))
                return null;

            var lower = prevWord.ToLowerInvariant();
            if (sharedNoun is null)
                sharedNoun = lower;
            else if (!string.Equals(sharedNoun, lower, StringComparison.Ordinal))
                return null;
        }
        return sharedNoun;
    }

    private static string AllocateUniqueSlotName(string preferred, Dictionary<string, CrystalValueRef> existingSlots)
    {
        var baseName = SanitizeIdentifier(preferred, "slot");
        var candidate = baseName;
        var n = 2;
        while (existingSlots.ContainsKey(candidate))
            candidate = $"{baseName}{n++}";
        return candidate;
    }

    private static string SanitizeIdentifier(string raw, string fallback)
    {
        var sb = new StringBuilder(Math.Min(raw.Length, 32));
        foreach (var ch in raw)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch == '_')
                sb.Append(char.ToLowerInvariant(ch));
            else if (ch == '-' && sb.Length > 0 && sb[^1] != '_')
                sb.Append('_');
            if (sb.Length >= 32) break;
        }
        var cleaned = sb.ToString().Trim('_');
        if (cleaned.Length == 0) return fallback;
        if (!(char.IsAsciiLetter(cleaned[0]) || cleaned[0] == '_'))
            cleaned = "_" + cleaned;
        return cleaned.Length > 32 ? cleaned[..32] : cleaned;
    }

    private static string ExtractCommonFlagEqualsPrefix(string[] tokens)
    {
        var first = tokens[0];
        var eq = first.IndexOf('=');
        if (eq <= 1 || !first.StartsWith('-')) return string.Empty;
        var prefix = first[..(eq + 1)];
        for (var i = 1; i < tokens.Length; i++)
        {
            if (!tokens[i].StartsWith(prefix, StringComparison.Ordinal))
                return string.Empty;
        }
        return prefix;
    }

    private static string NormalizeExecutableName(string rawToken)
    {
        var file = rawToken;
        var slash = Math.Max(file.LastIndexOf('/'), file.LastIndexOf('\\'));
        if (slash >= 0) file = file[(slash + 1)..];
        foreach (var ext in new[] { ".exe", ".cmd", ".bat", ".ps1" })
        {
            if (file.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                file = file[..^ext.Length];
                break;
            }
        }
        return file.ToLowerInvariant();
    }

    /// <summary>
    /// Walks past leading global option flags (e.g., <c>git -C sub status</c>, <c>git --git-dir=foo log</c>)
    /// to locate the index of the primary subcommand verb token, or null if none exists.
    /// For <c>python -m &lt;module&gt; ...</c>, the module name following <c>-m</c> is the primary verb itself.
    /// </summary>
    internal static int? FindPrimaryVerbIndex(IReadOnlyList<CommandToken> tokens)
    {
        if (tokens.Count <= 1) return null;
        var exe = NormalizeExecutableName(tokens[0].UnquotedText);
        var isPython = IsPythonExecutable(exe);
        var idx = 1;
        while (idx < tokens.Count && tokens[idx].UnquotedText.StartsWith('-'))
        {
            var flag = tokens[idx].UnquotedText;
            if (isPython)
            {
                var isShortCluster = flag.Length >= 2 && flag[0] == '-' && flag[1] != '-';
                if ((flag == "-m" || (isShortCluster && flag.EndsWith('m'))) && idx + 1 < tokens.Count)
                    return idx + 1;
                if ((flag == "-c" || (isShortCluster && flag.EndsWith('c'))) && idx + 1 < tokens.Count)
                    return idx + 1;
                if (flag.Contains('='))
                {
                    idx++;
                    continue;
                }
                if (PythonValueTakingFlags.Contains(flag) && idx + 1 < tokens.Count && !tokens[idx + 1].UnquotedText.StartsWith('-'))
                {
                    idx += 2;
                    continue;
                }
                idx++;
                continue;
            }

            if (flag.Contains('='))
            {
                idx++;
            }
            else if (GlobalValueTakingFlags.Contains(flag) && idx + 1 < tokens.Count && !tokens[idx + 1].UnquotedText.StartsWith('-'))
            {
                idx += 2;
            }
            else
            {
                idx++;
            }
        }
        return idx < tokens.Count ? idx : null;
    }

    private static void CollectConstantFilePreconditions(
        string workspaceRoot,
        string toolId,
        CrystalSideEffect sideEffect,
        string pointer,
        string constValue,
        List<CrystalPrecondition> preconditions,
        HashSet<string> seenPaths)
    {
        if (preconditions.Count >= MaxInferredPreconditions) return;

        if (FileReadToolIds.Contains(toolId) && IsPathLikeField(toolId, pointer))
        {
            TryAddFilePrecondition(workspaceRoot, constValue, preconditions, seenPaths);
            return;
        }

        if (IsShellTool(toolId) || sideEffect == CrystalSideEffect.Exec)
        {
            foreach (Match m in FileRefRegex().Matches(constValue))
            {
                if (preconditions.Count >= MaxInferredPreconditions) break;
                TryAddFilePrecondition(workspaceRoot, m.Groups["path"].Value, preconditions, seenPaths);
            }
        }
    }

    private static void TryAddFilePrecondition(
        string workspaceRoot,
        string rawPath,
        List<CrystalPrecondition> preconditions,
        HashSet<string> seenPaths)
    {
        var rel = rawPath.Trim().Replace('\\', '/');
        while (rel.StartsWith("./", StringComparison.Ordinal))
            rel = rel[2..];
        rel = rel.TrimStart('/');
        if (rel.Length == 0 || !CrystalCodec.IsValidPosixWorkspaceRelativePath(rel, 260, out _))
            return;
        if (CodingCrystalPathSecurity.IsSensitiveOrGitPath(rel))
            return;
        if (seenPaths.Contains(rel))
            return;

        var full = CodingProcedureSafetyPolicy.TryResolveConfinedPath(workspaceRoot, rel);
        if (full is null || !File.Exists(full))
            return;

        seenPaths.Add(rel);
        preconditions.Add(new CrystalPrecondition
        {
            Kind = CrystalPreconditionKind.FileExists,
            Path = rel,
        });
    }

    private static string BuildStructuralSignature(
        IReadOnlyList<CrystalStep> steps,
        IReadOnlyDictionary<string, CrystalParamSpec> parameters)
    {
        var sb = new StringBuilder(256);
        foreach (var step in steps)
        {
            sb.Append(step.ToolId).Append(':').Append(CrystalWireNames.ToWire(step.SideEffect)).Append('|');
            sb.Append(CrystalJcsCanonicalizer.Serialize(step.Arguments)).Append('|');
            if (step.Bindings is { Count: > 0 })
            {
                foreach (var b in step.Bindings)
                {
                    sb.Append(b.TargetPointer).Append('=').Append(b.Kind).Append(':').Append(b.Template ?? b.SourcePointer ?? "").Append(';');
                }
            }
        }
        foreach (var k in parameters.Keys.OrderBy(static x => x, StringComparer.Ordinal))
            sb.Append("param:").Append(k).Append(';');
        return sb.ToString();
    }

    private static (string Slug, string Name, string Description) BuildMetadata(
        IReadOnlyList<CrystalStep> steps,
        CrystalMode mode,
        string structuralMaterial)
    {
        var labelParts = new List<string>();
        foreach (var step in steps.Take(2))
        {
            if (IsShellTool(step.ToolId))
            {
                var cmdText = step.Bindings?.FirstOrDefault(static b => b.TargetPointer is "/command" or "/cmd")?.Template
                    ?? (step.Arguments.TryGetPropertyValue("command", out var cn) && CrystalJsonNodes.TryGetString(cn, out var cs) ? cs : null)
                    ?? (step.Arguments.TryGetPropertyValue("cmd", out var cmn) && CrystalJsonNodes.TryGetString(cmn, out var cms) ? cms : null);
                if (!string.IsNullOrWhiteSpace(cmdText) && TryTokenizeCommandWithSpans(cmdText, out var toks) && toks.Count > 0)
                {
                    var exe = NormalizeExecutableName(toks[0].UnquotedText);
                    var verbIdx = FindPrimaryVerbIndex(toks);
                    if (verbIdx is { } vi && IsPrimarySubcommandExecutable(exe) && !toks[vi].UnquotedText.Contains("{{", StringComparison.Ordinal))
                        labelParts.Add($"{exe} {toks[vi].UnquotedText}");
                    else
                        labelParts.Add(exe);
                    continue;
                }
            }
            labelParts.Add(step.ToolId.Replace('.', ' '));
        }

        var rawTitle = string.Join(" + ", labelParts.Distinct(StringComparer.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(rawTitle))
            rawTitle = "crystal workflow";

        var name = char.ToUpperInvariant(rawTitle[0]) + rawTitle[1..];
        if (name.Length > 72) name = name[..72].Trim();

        var baseSlug = CodingProcedureSafetyPolicy.NormalizeSlug(rawTitle);
        if (baseSlug.Length < 2) baseSlug = "crystal-workflow";
        var shortHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(structuralMaterial)))[..4];
        if (baseSlug.Length > 43) baseSlug = baseSlug[..43].TrimEnd('-');
        var slug = $"{baseSlug}-{shortHash}";

        var chain = string.Join(" -> ", steps.Select(static s => s.ToolId));
        var modeLabel = mode == CrystalMode.EvidencePreparation ? "read-only evidence" : "verified";
        var description = $"Auto-crystallized {steps.Count}-step {modeLabel} workflow ({chain}).";
        if (description.Length > 240)
            description = description[..237] + "...";

        return (slug, name, description);
    }

    private static string BuildSkeletonKey(IReadOnlyList<CrystalObservedToolCall> calls)
    {
        var sb = new StringBuilder(calls.Count * 24);
        for (var i = 0; i < calls.Count; i++)
        {
            if (i > 0) sb.Append('|');
            sb.Append(calls[i].ToolId).Append(':').Append(CrystalWireNames.ToWire(calls[i].EffectiveSideEffect));
        }
        return sb.ToString();
    }

    private static string BuildShellHeadSubgroupKey(IReadOnlyList<CrystalObservedToolCall> calls)
    {
        var sb = new StringBuilder(calls.Count * 24);
        for (var i = 0; i < calls.Count; i++)
        {
            if (i > 0) sb.Append('|');
            var c = calls[i];
            if ((IsShellTool(c.ToolId) || c.EffectiveSideEffect == CrystalSideEffect.Exec)
                && TryGetShellCommandProperty(c.Arguments, out _, out var cmd)
                && TryTokenizeCommandWithSpans(cmd, out var toks) && toks.Count > 0)
            {
                var exe = NormalizeExecutableName(toks[0].UnquotedText);
                sb.Append(exe);
                var verbIdx = FindPrimaryVerbIndex(toks);
                if (verbIdx is { } vi && IsPrimarySubcommandExecutable(exe))
                    sb.Append(' ').Append(toks[vi].UnquotedText);
            }
            else
            {
                sb.Append(c.ToolId);
            }
        }
        return sb.ToString();
    }

    private static string ComputeProposalId(string material)
        => "prop-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)))[..16];

    private static string EscapeTemplateLiteral(string literal)
        => literal.Replace("{{", "{{{{", StringComparison.Ordinal).Replace("}}", "}}}}", StringComparison.Ordinal);

    private static void CollectArgumentLeafPointers(JsonNode? node, string pointer, List<string> leaves)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var kv in obj)
                {
                    var childPtr = pointer + "/" + CrystalJsonPointer.EscapeSegment(kv.Key);
                    CollectArgumentLeafPointers(kv.Value, childPtr, leaves);
                }
                break;
            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                {
                    var childPtr = pointer + "/" + i.ToString(CultureInfo.InvariantCulture);
                    CollectArgumentLeafPointers(arr[i], childPtr, leaves);
                }
                break;
            default:
                if (pointer.Length > 0)
                    leaves.Add(pointer);
                break;
        }
    }

    private static void CollectResultLeaves(JsonNode? node, string pointer, Dictionary<string, JsonNode?> leaves)
    {
        switch (node)
        {
            case null:
                return;
            case JsonObject obj:
                foreach (var kv in obj)
                {
                    var childPtr = pointer + "/" + CrystalJsonPointer.EscapeSegment(kv.Key);
                    CollectResultLeaves(kv.Value, childPtr, leaves);
                }
                break;
            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                {
                    var childPtr = pointer + "/" + i.ToString(CultureInfo.InvariantCulture);
                    CollectResultLeaves(arr[i], childPtr, leaves);
                }
                break;
            default:
                leaves[pointer] = node;
                break;
        }
    }

    private static bool HaveSameContainerShape(JsonNode? a, JsonNode? b)
    {
        switch (a, b)
        {
            case (JsonObject oa, JsonObject ob):
                if (oa.Count != ob.Count) return false;
                foreach (var kv in oa)
                {
                    if (!ob.TryGetPropertyValue(kv.Key, out var vb)) return false;
                    if (!HaveSameContainerShape(kv.Value, vb)) return false;
                }
                return true;
            case (JsonArray aa, JsonArray ab):
                if (aa.Count != ab.Count) return false;
                for (var i = 0; i < aa.Count; i++)
                {
                    if (!HaveSameContainerShape(aa[i], ab[i])) return false;
                }
                return true;
            case (JsonObject, _) or (_, JsonObject) or (JsonArray, _) or (_, JsonArray):
                return false;
            default:
                return true;
        }
    }

    private static bool AllValuesIdentical(JsonNode?[] values)
    {
        for (var i = 1; i < values.Length; i++)
        {
            if (!AreJsonNodesEqual(values[0], values[i]))
                return false;
        }
        return true;
    }

    private static bool AreJsonNodesEqual(JsonNode? a, JsonNode? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        if (CrystalJsonNodes.TryGetString(a, out var sa) && CrystalJsonNodes.TryGetString(b, out var sb))
            return string.Equals(sa, sb, StringComparison.Ordinal);
        if (CrystalJsonNodes.TryGetBoolean(a, out var ba) && CrystalJsonNodes.TryGetBoolean(b, out var bb))
            return ba == bb;
        if (CrystalJsonNodes.TryGetInt64(a, out var ia) && CrystalJsonNodes.TryGetInt64(b, out var ib))
            return ia == ib;
        return string.Equals(
            CrystalJcsCanonicalizer.Serialize(a),
            CrystalJcsCanonicalizer.Serialize(b),
            StringComparison.Ordinal);
    }

    public readonly record struct CommandToken(
        int Start,
        int End,
        string UnquotedText,
        char? WholeTokenQuoteChar,
        char? ValueQuoteChar);

    /// <summary>
    /// Tokenizes a single-line shell command supporting whole-token quotes (<c>"foo bar"</c>),
    /// mid-token quotes (<c>--filter="Smoke Tests"</c>), and escaped quotes (<c>\"</c>).
    /// Fails closed (returns <c>false</c>) on any unclosed quote.
    /// </summary>
    public static bool TryTokenizeCommandWithSpans(string command, out List<CommandToken> tokens)
    {
        tokens = [];
        if (string.IsNullOrEmpty(command))
            return true;

        var i = 0;
        while (i < command.Length)
        {
            while (i < command.Length && char.IsWhiteSpace(command[i])) i++;
            if (i >= command.Length) break;

            var start = i;
            var sb = new StringBuilder();
            char? quote = null;
            char? wholeTokenQuote = null;
            char? valueQuote = null;
            var openedAtStart = command[i] is '"' or '\'';
            var closedAtEnd = false;

            while (i < command.Length)
            {
                var ch = command[i];
                if (quote is not null)
                {
                    if (ch == '\\' && quote == '"' && i + 1 < command.Length && command[i + 1] is '"' or '\\')
                    {
                        sb.Append(command[i + 1]);
                        i += 2;
                        continue;
                    }
                    if (ch == quote.Value)
                    {
                        quote = null;
                        i++;
                        if (i >= command.Length || char.IsWhiteSpace(command[i]))
                            closedAtEnd = true;
                        continue;
                    }
                    sb.Append(ch);
                    i++;
                }
                else
                {
                    if (char.IsWhiteSpace(ch))
                        break;

                    if (ch is '"' or '\'')
                    {
                        if (i == start)
                            wholeTokenQuote = ch;
                        else if (sb.Length > 0 && sb[^1] == '=')
                            valueQuote = ch;
                        quote = ch;
                        i++;
                        continue;
                    }

                    sb.Append(ch);
                    i++;
                }
            }

            // Unclosed quote -> fail closed!
            if (quote is not null)
            {
                tokens = [];
                return false;
            }

            if (!(openedAtStart && closedAtEnd))
                wholeTokenQuote = null;

            tokens.Add(new CommandToken(start, i, sb.ToString(), wholeTokenQuote, valueQuote));
        }

        return true;
    }
}
