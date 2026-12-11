using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Security;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Context;
using SwarmCore.Coding.Prompting;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Procedures;

public static class CodingProcedureShell
{
    public static IReadOnlyList<string> Candidates
        => OperatingSystem.IsWindows() ? ["pwsh", "powershell"] : ["/bin/sh"];

    public static IReadOnlyList<string> Arguments(string command)
    {
        if (!OperatingSystem.IsWindows())
            return ["-c", command];

        // Preserve native exit codes and PowerShell command failures.
        var wrapped =
            "[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)\n" +
            "$global:LASTEXITCODE = 0\n" +
            $"{command}\n" +
            "$__ok = $?\n" +
            "if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) { exit $LASTEXITCODE } " +
            "elseif (-not $__ok) { exit 1 } else { exit 0 }";
        return ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", wrapped];
    }
}

/// <summary>One parameterized, precondition-checked command step inside a learned coding procedure.</summary>
public sealed record CodingProcedureStepSpec(
    string Command,
    string? WorkingDirectory = null,
    int ExpectedExitCode = 0,
    string? RequiredOutputSubstring = null,
    IReadOnlyList<string>? RequiredFiles = null,
    int TimeoutSeconds = 120);

/// <summary>Host-owned definition for learning or repairing a repeatable coding procedure.</summary>
public sealed record CodingProcedureDefinition(
    string Slug,
    string Name,
    string Description,
    IReadOnlyList<CodingProcedureStepSpec> Steps,
    IReadOnlyDictionary<string, string>? DefaultParameters = null);

/// <summary>Observed result of executing one step during learning or deterministic replay.</summary>
public sealed record CodingProcedureStepOutcome(
    string Command,
    string? WorkingDirectory,
    int ExitCode,
    bool TimedOut,
    string OutputSnippet,
    TimeSpan Elapsed,
    bool Passed,
    string? FailureMessage = null);

/// <summary>Result of learning or replaying a coding procedure.</summary>
public sealed record CodingProcedureReplayResult(
    string Slug,
    string Name,
    long Version,
    Guid? RevisionId,
    bool IsReplay,
    bool Passed,
    bool NeedsRepair,
    string Summary,
    TimeSpan Elapsed,
    IReadOnlyList<CodingProcedureStepOutcome> Outcomes,
    string? FailureReason = null,
    string? RepairPrompt = null)
{
    public SwarmCore.Agent.Procedures.CrystalEvidenceEnvelope? PreparedEvidence { get; init; }
}

/// <summary>One stored revision in a learned procedure's history (for inspection and rollback).</summary>
public sealed record CodingSavedProcedureRevision(
    Guid RevisionId,
    Guid? ParentRevisionId,
    AgentProcedureRevisionState State,
    DateTimeOffset CreatedAt,
    DateTimeOffset? VerifiedAt,
    string? FailureCode,
    int StepCount);

/// <summary>Summary of a saved learned procedure for UI display and replay.</summary>
public sealed record CodingSavedProcedureSummary(
    string Slug,
    string Name,
    string Description,
    long Version,
    Guid? ActiveRevisionId,
    IReadOnlyList<CodingProcedureStepSpec> ActiveSteps,
    IReadOnlyDictionary<string, string> DefaultParameters,
    DateTimeOffset? LastVerifiedAt,
    IReadOnlyList<CodingSavedProcedureRevision> Revisions,
    bool HasUncertainOutcome = false);

/// <summary>Host-supplied executor for a materialized, workspace-confined procedure command step.</summary>
public delegate Task<CodingProcedureStepOutcome> CodingProcedureStepExecutor(
    CodingProcedureStepSpec resolvedStep,
    string resolvedWorkingDirectory,
    CancellationToken ct);

/// <summary>Optional host authorization hook checked before executing a materialized step. Returns null when allowed, or a denial message.</summary>
public delegate Task<string?> CodingProcedureStepAuthorizer(
    CodingProcedureStepSpec resolvedStep,
    string resolvedWorkingDirectory,
    CancellationToken ct);

/// <summary>
/// Safety, credential, parameter-injection, and workspace-confinement policy for learned coding procedures.
/// Prevents persisting credentials, unsafe external side effects, or path escapes into deterministic replay.
/// </summary>
public static class CodingProcedureSafetyPolicy
{
    public const int MaxSteps = 12;
    public const int MaxCommandChars = 1_000;
    public const int MaxNameChars = 80;
    public const int MaxDescriptionChars = 240;

    private static readonly Regex SlugPattern = new(
        @"^[a-z0-9][a-z0-9-]{1,47}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ParamPlaceholderPattern = new(
        @"\{\{(?<name>[a-zA-Z_][a-zA-Z0-9_]{0,31})\}\}",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Covers common executable extensions, git global flags before subcommands, PowerShell/shell indirection,
    // remote mutations, package publishing, and destructive root deletes in any flag order.
    private static readonly Regex UnsafeExternalActionPattern = new(
        @"(?:" +
        @"\bgit(?:\.exe)?\b(?:\s+(?:-[A-Za-z]\s+\S+|--[a-z-]+(?:=\S+|\s+\S+)?))*\s+(?:push|reset\s+--hard|clean\s+(?:-[a-z]*f|--force)|rebase|tag\s+-d|branch\s+-D)\b|" +
        @"\b(?:dotnet(?:\.exe)?\s+nuget\s+push|npm(?:\.(?:cmd|exe|ps1))?\s+publish|yarn(?:\.(?:cmd|exe))?\s+publish|pnpm(?:\.(?:cmd|exe))?\s+publish|twine(?:\.exe)?\s+upload|cargo(?:\.exe)?\s+publish|docker(?:\.exe)?\s+push)\b|" +
        @"\bgh(?:\.exe)?\s+(?:pr\s+merge|release\s+create|release\s+delete|repo\s+delete)\b|" +
        @"\b(?:kubectl(?:\.exe)?\s+(?:apply|delete|patch)|terraform(?:\.exe)?\s+(?:apply|destroy)|az(?:\.(?:cmd|exe))?\s+.*(?:delete|create|update)|aws(?:\.exe)?\s+.*(?:delete|put|create))\b|" +
        @"\b(?:curl|wget|iwr|irm|Invoke-RestMethod|Invoke-WebRequest)(?:\.exe)?\b[^\r\n]*(?:-X\s*(?:POST|PUT|DELETE|PATCH)|--request\s+(?:POST|PUT|DELETE|PATCH)|-d\S*|--data\b|--post-data\b|-F\b|--form\b|-T\b|--upload-file\b|-Method\s+(?:Post|Put|Delete|Patch))|" +
        @"\b(?:iex|Invoke-Expression|Start-Process|saps)\b|" +
        @"\b(?:pwsh|powershell|cmd|sh|bash)(?:\.exe)?\b[^\r\n]*(?:\s-e(?:nc(?:odedcommand)?)?\b|\s/c\b|\s-c\b)|" +
        @"(?:^|[;\s|&])&\s*[""']|" +
        @"\brm(?:\.exe)?\b[^\r\n]*(?:-[a-z]*r[a-z]*f|-[a-z]*f[a-z]*r|-r\b[^\r\n]*-f\b|-f\b[^\r\n]*-r\b)[^\r\n]*(?:\s(?:/|~|\$HOME|[A-Za-z]:\\))|" +
        @"\b(?:Remove-Item|ri|del|erase|rd|rmdir)\b[^\r\n]*(?:-Recurse[^\r\n]*-Force|-Force[^\r\n]*-Recurse)[^\r\n]*(?:[A-Za-z]:\\|\s/)" +
        @")",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string NormalizeSlug(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var sb = new StringBuilder(raw.Length);
        var lastDash = false;
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash && sb.Length > 0)
            {
                sb.Append('-');
                lastDash = true;
            }
            if (sb.Length >= 48) break;
        }
        return sb.ToString().Trim('-');
    }

    public static bool ContainsSecret(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (PromptEvidence.ContainsCredential(text)) return true;
        if (CredentialPatterns.Describe(text) is not null) return true;
        if (!string.Equals(CredentialPatterns.Scrub(text, "[redacted]"), text, StringComparison.Ordinal)) return true;
        var tokens = SplitCommandTokens(text);
        if (tokens.Count > 1 && CredentialPatterns.CredentialArgumentValues(tokens).Count > 0) return true;
        return false;
    }

    public static IReadOnlyList<string> ExtractParameterNames(IReadOnlyList<CodingProcedureStepSpec> steps)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>();
        foreach (var step in steps)
        {
            foreach (Match m in ParamPlaceholderPattern.Matches(step.Command))
            {
                var name = m.Groups["name"].Value;
                if (seen.Add(name)) ordered.Add(name);
            }
        }
        return ordered;
    }

    public static string? ValidateDefinition(string workspaceRoot, CodingProcedureDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return "A valid repository root is required.";
        if (!SlugPattern.IsMatch(definition.Slug))
            return "Procedure slug must be 2–48 lowercase letters, digits, or hyphens.";
        if (string.IsNullOrWhiteSpace(definition.Name) || definition.Name.Length > MaxNameChars || definition.Name.Any(char.IsControl))
            return $"Procedure name must be 1–{MaxNameChars} printable characters.";
        if (definition.Description.Length > MaxDescriptionChars || definition.Description.Any(c => char.IsControl(c) && c != '\t'))
            return $"Procedure description must be at most {MaxDescriptionChars} characters.";
        if (ContainsSecret(definition.Name) || ContainsSecret(definition.Description))
            return "Procedure metadata cannot contain credentials or secrets.";
        if (definition.Steps.Count is 0 or > MaxSteps)
            return $"Procedure must contain between 1 and {MaxSteps} steps.";

        foreach (var step in definition.Steps)
        {
            var err = ValidateStep(workspaceRoot, step);
            if (err is not null) return err;
        }

        if (definition.DefaultParameters is not null)
        {
            foreach (var (k, v) in definition.DefaultParameters)
            {
                var pErr = ValidateParameter(k, v);
                if (pErr is not null) return pErr;
            }
        }

        return null;
    }

    public static string? ValidateCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Length > MaxCommandChars)
            return $"Step command must be 1–{MaxCommandChars} characters.";
        if (command.Any(char.IsControl))
            return "Step command cannot contain newline or control characters.";
        if (command.TrimStart().StartsWith('#'))
            return "Step command cannot be a comment.";
        if (ContainsSecret(command))
            return "Step command contains a credential literal and cannot be saved as a learned procedure.";
        if (UnsafeExternalActionPattern.IsMatch(command))
            return "Uncertain or irreversible external actions (push, publish, remote mutation, shell indirection, destructive delete) cannot be saved for deterministic replay.";
        return null;
    }

    public static string? ValidateStep(string workspaceRoot, CodingProcedureStepSpec step)
    {
        var cmdErr = ValidateCommand(step.Command);
        if (cmdErr is not null) return cmdErr;
        if (step.TimeoutSeconds is < 5 or > 600)
            return "Step timeout must be between 5 and 600 seconds.";
        if (step.RequiredOutputSubstring is { Length: > 240 }
            || (step.RequiredOutputSubstring is not null && ContainsSecret(step.RequiredOutputSubstring)))
            return "Required output check is too long or contains sensitive text.";
        if (!string.IsNullOrWhiteSpace(step.WorkingDirectory) && TryResolveConfinedPath(workspaceRoot, step.WorkingDirectory) is null)
            return $"Working directory '{step.WorkingDirectory}' escapes the repository root.";
        if (step.RequiredFiles is not null)
        {
            foreach (var file in step.RequiredFiles)
            {
                if (TryResolveConfinedPath(workspaceRoot, file) is null)
                    return $"Precondition file '{file}' escapes the repository root.";
            }
        }
        return null;
    }

    public static string? ValidateParameter(string name, string value)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 32
            || !(char.IsAsciiLetter(name[0]) || name[0] == '_')
            || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            return $"Invalid parameter name '{name}'.";
        if (string.IsNullOrEmpty(value) || value.Length > 200)
            return $"Parameter '{name}' must be 1–200 characters.";
        if (value[0] == '-')
            return $"Parameter '{name}' cannot start with '-' (flag injection is disallowed).";
        foreach (var ch in value)
        {
            var allowed = char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' or '/' or ':' or '+' or ',' or '=';
            if (!allowed)
                return $"Parameter '{name}' contains disallowed character '{ch}'. Only alphanumeric and . _ - / : + , = are allowed.";
        }
        if (value.Split('/').Any(static seg => seg == ".."))
            return $"Parameter '{name}' cannot contain parent-directory traversal ('..').";
        if (ContainsSecret(value))
            return $"Parameter '{name}' cannot contain credential values.";
        return null;
    }

    public static string MaterializeCommand(string template, IReadOnlyDictionary<string, string> parameters)
    {
        var materialized = ParamPlaceholderPattern.Replace(template, match =>
        {
            var name = match.Groups["name"].Value;
            if (!parameters.TryGetValue(name, out var value))
                throw new InvalidDataException($"Missing required procedure parameter '{name}'.");
            var err = ValidateParameter(name, value);
            if (err is not null) throw new InvalidDataException(err);
            return value;
        });

        var postErr = ValidateCommand(materialized);
        if (postErr is not null)
            throw new InvalidDataException(postErr);

        return materialized;
    }

    public static string? TryResolveConfinedPath(string workspaceRoot, string relativePath)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
            var physicalRoot = Path.TrimEndingDirectorySeparator(SandboxPathResolver.ResolvePhysicalPath(root));
            var trimmed = relativePath.Trim().Replace('\\', '/');
            if (trimmed.Length == 0 || Path.IsPathRooted(trimmed) || trimmed.StartsWith('/'))
                return null;
            if (trimmed.Split('/').Any(static seg => seg == ".."))
                return null;

            var full = Path.GetFullPath(Path.Combine(root, trimmed));
            var rootPrefix = root + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!string.Equals(full, root, comparison) && !full.StartsWith(rootPrefix, comparison))
                return null;

            // Always resolve physical path (walks existing ancestors even when leaf does not exist)
            // so a symlink/junction parent cannot escape the workspace.
            var physical = Path.TrimEndingDirectorySeparator(SandboxPathResolver.ResolvePhysicalPath(full));
            var physicalPrefix = physicalRoot + Path.DirectorySeparatorChar;
            if (!string.Equals(physical, physicalRoot, comparison) && !physical.StartsWith(physicalPrefix, comparison))
                return null;

            return physical;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static List<string> SplitCommandTokens(string command)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        foreach (var ch in command)
        {
            if (quote is not null)
            {
                if (ch == quote.Value) quote = null;
                else current.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }
}

/// <summary>
/// Shared learned-procedure service for Talavine Code built directly on <see cref="AgentProcedureRuntime"/>
/// and <see cref="IAgentProcedureStore"/>: learn &amp; verify once, replay deterministically with zero LLM calls,
/// detect changed preconditions with fresh-evidence repair prompts, and roll back across versioned revisions.
/// </summary>
public sealed class CodingLearnedProcedureService(IAgentProcedureStore store)
{
    public const string AgentId = "coding-learned-procedures";
    public const string StepToolId = "coding.procedure.run_step";
    public const string VerifierId = "coding-workflow-procedure-v1";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record StoredStepPayload(
        string Slug,
        string Name,
        string Description,
        CodingProcedureStepSpec Step,
        IReadOnlyDictionary<string, string> DefaultParameters,
        IReadOnlyDictionary<string, string>? Parameters);

    private sealed record PreparedStep(
        CodingProcedureStepSpec Spec,
        CodingProcedureStepSpec ResolvedStep,
        string ResolvedWorkDir,
        JsonObject ArgsObject);

    private static readonly ToolDescriptor StepToolDescriptor = ToolDescriptor.Create<StoredStepPayload, CodingProcedureStepOutcome>(
        StepToolId,
        AgentId,
        "Run one workspace-confined learned procedure step deterministically.",
        ToolCostClass.Cheap,
        ToolSideEffect.Exec,
        (_, _) => throw new NotSupportedException("Executed through host-owned CodingProcedureStepExecutor."))
        with { ImplementationFingerprint = VerifierId };

    public static string ComputeBindingFingerprint(string scopeRoot, string slug)
    {
        var scope = CodingWorkspaceScopeId.ForWorkspace(scopeRoot).ToString("N");
        return Sha256Hex($"{VerifierId}|scope:{scope}|slug:{slug}");
    }

    public static AgentProcedureKey BuildKey(string scopeRoot, string slug)
        => new(CodingWorkspaceScopeId.ForWorkspace(scopeRoot).ToString("N"), AgentId, slug);

    public async Task<IReadOnlyList<CodingSavedProcedureSummary>> ListAsync(
        string workspaceRoot,
        CancellationToken ct = default,
        string? scopeRoot = null)
    {
        var effectiveScope = string.IsNullOrWhiteSpace(scopeRoot) ? workspaceRoot : scopeRoot;
        if (string.IsNullOrWhiteSpace(effectiveScope) || !Directory.Exists(effectiveScope))
            return [];

        var profileId = CodingWorkspaceScopeId.ForWorkspace(effectiveScope).ToString("N");
        var histories = await store.ListAsync(profileId, AgentId, ct).ConfigureAwait(false);
        var summaries = new List<CodingSavedProcedureSummary>(histories.Count);

        foreach (var history in histories)
        {
            var active = history.Revisions.FirstOrDefault(r => r.Id == history.ActiveRevisionId)
                         ?? history.Revisions.LastOrDefault(r => r.Verification?.VerifierId == VerifierId && r.Steps.Count > 0);
            if (active is null) continue;

            var parsed = TryParseRevision(active);
            if (parsed is null) continue;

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

            var hasUncertainBarrier = history.ActiveRevisionId is null
                && history.Revisions.LastOrDefault() is { State: AgentProcedureRevisionState.Rejected, FailureCode: "outcome_uncertain" or "effect_checkpoint_required" };

            summaries.Add(new CodingSavedProcedureSummary(
                history.Key.TaskId,
                parsed.Value.Name,
                parsed.Value.Description,
                history.Version,
                history.ActiveRevisionId,
                parsed.Value.Steps,
                parsed.Value.DefaultParameters,
                active.Verification?.VerifiedAt,
                revisions,
                hasUncertainBarrier));
        }

        return summaries
            .OrderByDescending(static s => s.LastVerifiedAt ?? DateTimeOffset.MinValue)
            .ThenBy(static s => s.Slug, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Executes and verifies <paramref name="definition"/> against live workspace state; if every step
    /// passes verification, atomically promotes a new versioned <see cref="AgentProcedureRevision"/> via CAS
    /// (preserving <c>ParentRevisionId</c> lineage and marking any prior active revision <c>Superseded</c>).
    /// </summary>
    public async Task<CodingProcedureReplayResult> LearnAndVerifyAsync(
        string workspaceRoot,
        CodingProcedureDefinition definition,
        IReadOnlyDictionary<string, string>? runtimeParameters,
        CodingProcedureStepExecutor executor,
        CancellationToken ct = default,
        long? expectedVersion = null,
        CodingProcedureStepAuthorizer? authorizeStepAsync = null,
        string? scopeRoot = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(executor);

        var validationError = CodingProcedureSafetyPolicy.ValidateDefinition(workspaceRoot, definition);
        if (validationError is not null)
            throw new ArgumentException(validationError, nameof(definition));

        var effectiveScope = string.IsNullOrWhiteSpace(scopeRoot) ? workspaceRoot : scopeRoot;
        var key = BuildKey(effectiveScope, definition.Slug);
        var binding = ComputeBindingFingerprint(effectiveScope, definition.Slug);
        var effectiveParams = MergeParameters(definition.DefaultParameters, runtimeParameters);
        var started = System.Diagnostics.Stopwatch.StartNew();

        var existing = await store.GetAsync(key, ct).ConfigureAwait(false);
        if (expectedVersion is { } ev && (existing?.Version ?? 0) != ev)
            throw new InvalidOperationException("The saved procedure changed. Read its current revision before saving.");
        if (existing is { ActiveRevisionId: null } && existing.Revisions.LastOrDefault() is
            { State: AgentProcedureRevisionState.Rejected, FailureCode: "outcome_uncertain" or "effect_checkpoint_required" })
        {
            throw new InvalidOperationException(
                "A previous step in this procedure timed out or left an uncertain outcome. Inspect the workspace and confirm unlock (/procedure unlock "
                + definition.Slug + ") before re-saving or rolling back.");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var preconditionsBuilder = new StringBuilder();

        // Pre-flight ALL steps before executing step 0 (parameters, post-materialization safety, working dir, required files, authorization).
        var preparedSteps = new List<PreparedStep>(definition.Steps.Count);
        foreach (var step in definition.Steps)
        {
            ct.ThrowIfCancellationRequested();
            if (!CheckStepPreconditions(root, step, out var resolvedWorkDir, out var preErr, preconditionsBuilder))
            {
                started.Stop();
                var outcomesFail = new[] { new CodingProcedureStepOutcome(step.Command, step.WorkingDirectory, -1, false, preErr!, TimeSpan.Zero, false, preErr) };
                return new CodingProcedureReplayResult(
                    definition.Slug, definition.Name, existing?.Version ?? 0, existing?.ActiveRevisionId, IsReplay: false,
                    Passed: false, NeedsRepair: true, Summary: preErr!, Elapsed: started.Elapsed,
                    Outcomes: outcomesFail, FailureReason: "precondition_failed",
                    RepairPrompt: BuildRepairPrompt(definition.Slug, definition.Name, "precondition_failed", outcomesFail, preErr));
            }

            string materializedCmd;
            try
            {
                materializedCmd = CodingProcedureSafetyPolicy.MaterializeCommand(step.Command, effectiveParams);
            }
            catch (InvalidDataException ex)
            {
                started.Stop();
                var outcomesFail = new[] { new CodingProcedureStepOutcome(step.Command, step.WorkingDirectory, -1, false, ex.Message, TimeSpan.Zero, false, ex.Message) };
                return new CodingProcedureReplayResult(
                    definition.Slug, definition.Name, existing?.Version ?? 0, existing?.ActiveRevisionId, IsReplay: false,
                    Passed: false, NeedsRepair: true, Summary: ex.Message, Elapsed: started.Elapsed,
                    Outcomes: outcomesFail, FailureReason: "invalid_parameters_or_policy",
                    RepairPrompt: BuildRepairPrompt(definition.Slug, definition.Name, "invalid_parameters_or_policy", outcomesFail, ex.Message));
            }

            var resolvedStep = step with { Command = materializedCmd };
            if (authorizeStepAsync is not null)
            {
                var denial = await authorizeStepAsync(resolvedStep, resolvedWorkDir, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(denial))
                    throw new UnauthorizedAccessException(denial);
            }

            var payload = new StoredStepPayload(
                definition.Slug,
                definition.Name,
                definition.Description,
                step,
                definition.DefaultParameters ?? new Dictionary<string, string>(),
                effectiveParams);
            preparedSteps.Add(new PreparedStep(step, resolvedStep, resolvedWorkDir, SerializeToNode(payload).AsObject()));
        }

        // Execute and verify all steps BEFORE committing anything to the store (existing active revision stays intact if any step fails).
        var outcomes = new List<CodingProcedureStepOutcome>(preparedSteps.Count);
        var receiptsToRecord = new List<AgentProcedureToolReceipt>(preparedSteps.Count);

        foreach (var prepared in preparedSteps)
        {
            ct.ThrowIfCancellationRequested();
            var outcome = await executor(prepared.ResolvedStep, prepared.ResolvedWorkDir, ct).ConfigureAwait(false);
            var verifiedOutcome = EvaluateStepOutcome(prepared.Spec, outcome);
            outcomes.Add(verifiedOutcome);

            receiptsToRecord.Add(new AgentProcedureToolReceipt(
                StepToolId,
                prepared.ArgsObject,
                Result: null,
                IsError: !verifiedOutcome.Passed,
                WasDispatched: true,
                MayHaveSideEffects: true,
                HostCompletionVerified: verifiedOutcome.Passed,
                OutcomeUncertain: verifiedOutcome.TimedOut));

            if (!verifiedOutcome.Passed)
            {
                started.Stop();
                var summary = verifiedOutcome.FailureMessage ?? $"Step failed with exit code {verifiedOutcome.ExitCode}.";
                return new CodingProcedureReplayResult(
                    definition.Slug, definition.Name, existing?.Version ?? 0, existing?.ActiveRevisionId, IsReplay: false,
                    Passed: false, NeedsRepair: true, Summary: summary, Elapsed: started.Elapsed,
                    Outcomes: outcomes, FailureReason: verifiedOutcome.TimedOut ? "outcome_uncertain" : "step_failed",
                    RepairPrompt: BuildRepairPrompt(definition.Slug, definition.Name, verifiedOutcome.TimedOut ? "outcome_uncertain" : "step_failed", outcomes, summary));
            }
        }

        var evidenceDigest = ComputeEvidenceDigest(key, outcomes);
        var verification = new AgentProcedureVerification(VerifierId, evidenceDigest, DateTimeOffset.UtcNow)
        {
            PreconditionsFingerprint = Sha256Hex(preconditionsBuilder.ToString())
        };

        var planner = new ParameterizedStepPlanner();
        var context = new AgentProcedureContext
        {
            Key = key,
            ExpectedHistoryVersion = existing?.Version ?? 0,
            BindingFingerprint = binding,
            Inputs = new JsonObject { ["parameters"] = SerializeToNode(effectiveParams) },
            Store = store,
            Mode = AgentProcedureMode.VerifiedCompletion,
            ForceLearn = true,
            Planner = planner,
            AllowTool = (tool, _) => tool.ToolId == StepToolId,
            AllowLiteral = (toolId, pointer, _) => toolId == StepToolId
                && !pointer.Equals("/parameters", StringComparison.Ordinal)
                && !pointer.StartsWith("/parameters/", StringComparison.Ordinal),
            VerifyAsync = (evidence, _) => Task.FromResult<AgentProcedureVerification?>(
                evidence.Receipts.Count == definition.Steps.Count
                && evidence.Receipts.All(static r => r.WasDispatched && !r.IsError && r.HostCompletionVerified)
                    ? verification
                    : null),
            FormatResult = _ => $"Verified learned procedure '{definition.Name}'."
        };

        var runtime = await AgentProcedureRuntime.StartAsync(context, [StepToolDescriptor], ct).ConfigureAwait(false);
        if (runtime.StopReason is not null)
            throw new InvalidOperationException(runtime.StopReason);

        foreach (var receipt in receiptsToRecord)
            await runtime.RecordAsync(receipt, ct).ConfigureAwait(false);

        if (await runtime.TryCompleteAsync(ct).ConfigureAwait(false) is null)
            throw new InvalidOperationException("Learned procedure verification failed to produce a promotable revision.");

        var candidate = context.ExportPendingCandidate();
        if (candidate is null || !await context.AcceptAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException("Saved procedure changed concurrently while committing. Retry saving.");

        started.Stop();
        var updated = await store.GetAsync(key, ct).ConfigureAwait(false);
        return new CodingProcedureReplayResult(
            definition.Slug,
            definition.Name,
            updated?.Version ?? candidate.ExpectedVersion + 1,
            candidate.TargetRevisionId,
            IsReplay: false,
            Passed: true,
            NeedsRepair: false,
            Summary: $"Verified and saved '{definition.Name}' (v{updated?.Version ?? 1}, {definition.Steps.Count} step(s)) in {started.Elapsed.TotalSeconds:0.0}s.",
            Elapsed: started.Elapsed,
            Outcomes: outcomes);
    }

    /// <summary>
    /// Replays the active verified revision of <paramref name="slug"/> deterministically with ZERO LLM calls.
    /// If a precondition changed or a step fails, rejects the stale revision and returns a fresh-evidence
    /// <see cref="CodingProcedureReplayResult.RepairPrompt"/> so the model can repair and save a new revision.
    /// </summary>
    public async Task<CodingProcedureReplayResult> ReplayAsync(
        string workspaceRoot,
        string slug,
        IReadOnlyDictionary<string, string>? runtimeParameters,
        CodingProcedureStepExecutor executor,
        CancellationToken ct = default,
        long? expectedVersion = null,
        CodingProcedureStepAuthorizer? authorizeStepAsync = null,
        string? scopeRoot = null)
    {
        ArgumentNullException.ThrowIfNull(executor);
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            throw new ArgumentException("A valid repository root is required.", nameof(workspaceRoot));

        var normalizedSlug = CodingProcedureSafetyPolicy.NormalizeSlug(slug);
        if (normalizedSlug.Length < 2)
            throw new ArgumentException("Procedure slug must be 2–48 lowercase letters, digits, or hyphens.", nameof(slug));

        var effectiveScope = string.IsNullOrWhiteSpace(scopeRoot) ? workspaceRoot : scopeRoot;
        var key = BuildKey(effectiveScope, normalizedSlug);
        var history = await store.GetAsync(key, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"No saved learned procedure named '{normalizedSlug}' exists for this repository.");
        if (expectedVersion is { } ev && history.Version != ev)
            throw new InvalidOperationException("The saved procedure changed. Read its current revision before replaying.");

        var active = history.Revisions.FirstOrDefault(r => r.Id == history.ActiveRevisionId);
        if (active is null)
        {
            var last = history.Revisions.LastOrDefault();
            var fallbackName = last is not null ? TryParseRevision(last)?.Name ?? normalizedSlug : normalizedSlug;
            var code = last?.FailureCode ?? "no_active_revision";
            return new CodingProcedureReplayResult(
                normalizedSlug, fallbackName, history.Version, null, IsReplay: true,
                Passed: false, NeedsRepair: true,
                Summary: $"Procedure '{fallbackName}' has no active revision (last status: {code}). Repair with AI or roll back to a prior verified revision.",
                Elapsed: TimeSpan.Zero, Outcomes: [],
                FailureReason: code,
                RepairPrompt: BuildRepairPrompt(normalizedSlug, fallbackName, code, []));
        }

        var parsed = TryParseRevision(active)
            ?? throw new InvalidDataException($"Saved procedure '{normalizedSlug}' uses an unrecognized step contract.");

        var effectiveParams = MergeParameters(parsed.DefaultParameters, runtimeParameters);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var binding = ComputeBindingFingerprint(effectiveScope, normalizedSlug);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var outcomes = new List<CodingProcedureStepOutcome>(parsed.Steps.Count);
        var preconditionsBuilder = new StringBuilder();
        string? failedPreconditionMessage = null;
        AgentProcedureVerification? replayVerification = null;

        // Pre-flight all steps' parameters and post-materialization safety BEFORE executing step 0.
        // Missing/disallowed caller parameters do NOT invalidate a healthy procedure revision.
        var preMaterialized = new List<(CodingProcedureStepSpec ResolvedStep, string ResolvedWorkDir)>(parsed.Steps.Count);
        foreach (var spec in parsed.Steps)
        {
            var materializedCmd = CodingProcedureSafetyPolicy.MaterializeCommand(spec.Command, effectiveParams);
            var workDir = string.IsNullOrWhiteSpace(spec.WorkingDirectory)
                ? root
                : CodingProcedureSafetyPolicy.TryResolveConfinedPath(root, spec.WorkingDirectory)
                  ?? throw new InvalidDataException($"Working directory '{spec.WorkingDirectory}' escapes workspace.");
            var resolved = spec with { Command = materializedCmd };
            if (authorizeStepAsync is not null)
            {
                var denial = await authorizeStepAsync(resolved, workDir, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(denial))
                    throw new UnauthorizedAccessException(denial);
            }
            preMaterialized.Add((resolved, workDir));
        }

        var context = new AgentProcedureContext
        {
            Key = key,
            ExpectedHistoryVersion = expectedVersion ?? history.Version,
            BindingFingerprint = binding,
            Inputs = new JsonObject { ["parameters"] = SerializeToNode(effectiveParams) },
            Store = store,
            Mode = AgentProcedureMode.VerifiedCompletion,
            AllowTool = (tool, _) => tool.ToolId == StepToolId,
            AllowLiteral = (toolId, pointer, _) => toolId == StepToolId
                && !pointer.Equals("/parameters", StringComparison.Ordinal)
                && !pointer.StartsWith("/parameters/", StringComparison.Ordinal),
            CheckPreconditionAsync = (step, args, _ct) =>
            {
                StoredStepPayload? payload;
                try { payload = args.Deserialize<StoredStepPayload>(Json); }
                catch (JsonException) { payload = null; }
                if (payload is null)
                {
                    failedPreconditionMessage = "Stored step payload is invalid.";
                    return Task.FromResult(false);
                }
                if (CodingProcedureSafetyPolicy.ValidateStep(root, payload.Step) is { } safetyErr)
                {
                    failedPreconditionMessage = safetyErr;
                    return Task.FromResult(false);
                }
                if (!CheckStepPreconditions(root, payload.Step, out _, out var preErr, preconditionsBuilder))
                {
                    failedPreconditionMessage = preErr;
                    return Task.FromResult(false);
                }
                try
                {
                    var stepParams = MergeParameters(payload.DefaultParameters, payload.Parameters);
                    _ = CodingProcedureSafetyPolicy.MaterializeCommand(payload.Step.Command, stepParams);
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
                {
                    failedPreconditionMessage = ex.Message;
                    return Task.FromResult(false);
                }
                return Task.FromResult(true);
            },
            VerifyAsync = (evidence, _) => Task.FromResult(
                evidence.Receipts.Count == parsed.Steps.Count
                && evidence.Receipts.All(static r => r.WasDispatched && !r.IsError && r.HostCompletionVerified)
                    ? replayVerification
                    : null),
            FormatResult = _ => $"Replayed '{parsed.Name}' deterministically (0 LLM tokens)."
        };

        var runtime = await AgentProcedureRuntime.StartAsync(context, [StepToolDescriptor], ct).ConfigureAwait(false);
        if (runtime.StopReason is not null)
            throw new InvalidOperationException(runtime.StopReason);
        if (!runtime.IsReplaying)
        {
            return new CodingProcedureReplayResult(
                normalizedSlug, parsed.Name, history.Version, active.Id, IsReplay: true,
                Passed: false, NeedsRepair: true,
                Summary: $"Saved procedure '{parsed.Name}' no longer matches the current workspace contract and needs repair.",
                Elapsed: started.Elapsed, Outcomes: [],
                FailureReason: "binding_or_tool_changed",
                RepairPrompt: BuildRepairPrompt(normalizedSlug, parsed.Name, "binding_or_tool_changed", []));
        }

        var stepIndex = 0;
        while (runtime.IsReplaying)
        {
            var next = await runtime.NextAsync(ct).ConfigureAwait(false);
            if (next is null)
            {
                if (!string.IsNullOrWhiteSpace(runtime.RepairReason) || !string.IsNullOrWhiteSpace(runtime.StopReason))
                {
                    started.Stop();
                    var latest = await store.GetAsync(key, ct).ConfigureAwait(false);
                    var reason = runtime.RepairReason ?? "precondition_failed";
                    var summary = runtime.StopReason ?? failedPreconditionMessage ?? $"Precondition changed ({reason}).";
                    return new CodingProcedureReplayResult(
                        normalizedSlug, parsed.Name, latest?.Version ?? history.Version, active.Id, IsReplay: true,
                        Passed: false, NeedsRepair: true, Summary: summary, Elapsed: started.Elapsed,
                        Outcomes: outcomes, FailureReason: reason,
                        RepairPrompt: BuildRepairPrompt(normalizedSlug, parsed.Name, reason, outcomes, summary));
                }
                break;
            }

            var payload = next.Value.Arguments.Deserialize<StoredStepPayload>(Json)
                ?? throw new InvalidDataException("Materialized procedure step is invalid.");
            var (resolvedStep, resolvedWorkDir) = preMaterialized[stepIndex++];

            var outcome = await executor(resolvedStep, resolvedWorkDir, ct).ConfigureAwait(false);
            var verifiedOutcome = EvaluateStepOutcome(payload.Step, outcome);
            outcomes.Add(verifiedOutcome);

            await runtime.RecordAsync(new AgentProcedureToolReceipt(
                StepToolId,
                next.Value.Arguments,
                Result: null,
                IsError: !verifiedOutcome.Passed,
                WasDispatched: true,
                MayHaveSideEffects: true,
                HostCompletionVerified: verifiedOutcome.Passed,
                OutcomeUncertain: verifiedOutcome.TimedOut), ct).ConfigureAwait(false);

            if (!verifiedOutcome.Passed)
            {
                started.Stop();
                var latest = await store.GetAsync(key, ct).ConfigureAwait(false);
                var failureReason = verifiedOutcome.TimedOut || runtime.StopReason is not null
                    ? "outcome_uncertain"
                    : runtime.RepairReason ?? "tool_failed";
                var summary = runtime.StopReason ?? verifiedOutcome.FailureMessage ?? $"Step failed with exit code {verifiedOutcome.ExitCode}.";
                return new CodingProcedureReplayResult(
                    normalizedSlug, parsed.Name, latest?.Version ?? history.Version, active.Id, IsReplay: true,
                    Passed: false, NeedsRepair: true, Summary: summary, Elapsed: started.Elapsed,
                    Outcomes: outcomes, FailureReason: failureReason,
                    RepairPrompt: BuildRepairPrompt(normalizedSlug, parsed.Name, failureReason, outcomes, summary));
            }
        }

        replayVerification = new AgentProcedureVerification(VerifierId, ComputeEvidenceDigest(key, outcomes), DateTimeOffset.UtcNow)
        {
            PreconditionsFingerprint = Sha256Hex(preconditionsBuilder.ToString())
        };
        var completed = await runtime.TryCompleteAsync(ct).ConfigureAwait(false);
        started.Stop();
        if (completed is null)
        {
            var latest = await store.GetAsync(key, ct).ConfigureAwait(false);
            var reason = runtime.RepairReason ?? "verification_failed";
            return new CodingProcedureReplayResult(
                normalizedSlug, parsed.Name, latest?.Version ?? history.Version, active.Id, IsReplay: true,
                Passed: false, NeedsRepair: true, Summary: runtime.StopReason ?? "Replay verification did not match all steps.",
                Elapsed: started.Elapsed, Outcomes: outcomes, FailureReason: reason,
                RepairPrompt: BuildRepairPrompt(normalizedSlug, parsed.Name, reason, outcomes));
        }

        return new CodingProcedureReplayResult(
            normalizedSlug,
            parsed.Name,
            history.Version,
            active.Id,
            IsReplay: true,
            Passed: true,
            NeedsRepair: false,
            Summary: $"Replayed '{parsed.Name}' ({outcomes.Count} step(s)) in {started.Elapsed.TotalSeconds:0.0}s with 0 LLM tokens.",
            Elapsed: started.Elapsed,
            Outcomes: outcomes);
    }

    public Task<bool> RollbackAsync(
        string workspaceRoot,
        string slug,
        long expectedVersion,
        Guid targetRevisionId,
        CancellationToken ct = default,
        string? scopeRoot = null)
    {
        var effectiveScope = string.IsNullOrWhiteSpace(scopeRoot) ? workspaceRoot : scopeRoot;
        var normalizedSlug = CodingProcedureSafetyPolicy.NormalizeSlug(slug);
        if (normalizedSlug.Length < 2) return Task.FromResult(false);
        var key = BuildKey(effectiveScope, normalizedSlug);
        var binding = ComputeBindingFingerprint(effectiveScope, normalizedSlug);
        var toolFp = AgentProcedureRuntime.FingerprintTools([StepToolDescriptor]);
        return AgentProcedureRuntime.RollbackAsync(store, key, expectedVersion, targetRevisionId, binding, toolFp, ct);
    }

    /// <summary>
    /// Host-owned uncertainty release after a human/host inspects the workspace following a timed-out
    /// or interrupted procedure step. Unlocks rollback and re-learning on this slug via CAS.
    /// </summary>
    public Task<bool> ResolveUncertaintyAsync(
        string workspaceRoot,
        string slug,
        long expectedVersion,
        string inspectionNote,
        CancellationToken ct = default,
        string? scopeRoot = null)
    {
        var effectiveScope = string.IsNullOrWhiteSpace(scopeRoot) ? workspaceRoot : scopeRoot;
        var normalizedSlug = CodingProcedureSafetyPolicy.NormalizeSlug(slug);
        if (normalizedSlug.Length < 2 || string.IsNullOrWhiteSpace(inspectionNote))
            return Task.FromResult(false);
        var key = BuildKey(effectiveScope, normalizedSlug);
        var scrubbedNote = CredentialPatterns.Scrub(inspectionNote.Trim(), "[redacted]");
        var inspection = new AgentProcedureVerification(
            VerifierId + "-inspection",
            Sha256Hex($"{key.ProfileId}|{key.TaskId}|v{expectedVersion}|{scrubbedNote}"),
            DateTimeOffset.UtcNow);
        return AgentProcedureRuntime.ResolveUncertaintyAsync(store, key, expectedVersion, inspection, ct);
    }

    /// <summary>
    /// Extracts a clean, safety-filtered learned procedure candidate from the current conversation's
    /// successful single-line commands recorded in <see cref="CodingWorkingSetStore"/>.
    /// </summary>
    public static CodingProcedureDefinition? ExtractCandidateFromWorkingSet(
        CodingWorkingSetStore workingSetStore,
        string? conversationId,
        string workspaceRoot,
        string name)
    {
        var snapshot = workingSetStore.TryGetSnapshot(conversationId, workspaceRoot);
        if (snapshot is null || snapshot.Commands.Count == 0)
            return null;

        var slug = CodingProcedureSafetyPolicy.NormalizeSlug(name);
        if (slug.Length < 2) return null;

        var steps = new List<CodingProcedureStepSpec>();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        // Commands in WorkingSetStore are newest-first; reverse to replay in chronological order.
        foreach (var cmd in snapshot.Commands.Reverse())
        {
            if (cmd.Failed || cmd.WasMultiLine) continue;
            if (cmd.Command.EndsWith(" ...", StringComparison.Ordinal)) continue;
            if (cmd.Command.TrimStart().StartsWith('#')) continue;
            if (CodingProcedureSafetyPolicy.ValidateCommand(cmd.Command) is not null) continue;
            if (steps.Count > 0 && string.Equals(steps[^1].Command, cmd.Command, StringComparison.Ordinal))
                continue;

            var reqFiles = ExtractReferencedExistingFiles(root, cmd.Command);
            steps.Add(new CodingProcedureStepSpec(
                Command: cmd.Command,
                RequiredFiles: reqFiles.Count > 0 ? reqFiles : null));
            if (steps.Count == CodingProcedureSafetyPolicy.MaxSteps) break;
        }

        if (steps.Count == 0) return null;
        var cleanName = name.Trim();
        if (cleanName.Length > CodingProcedureSafetyPolicy.MaxNameChars)
            cleanName = cleanName[..CodingProcedureSafetyPolicy.MaxNameChars];

        return new CodingProcedureDefinition(
            slug,
            cleanName,
            $"Learned {steps.Count}-step procedure captured from verified session commands.",
            steps);
    }

    private sealed class ParameterizedStepPlanner : IAgentProcedurePlanner
    {
        public Task<AgentProcedureCandidate?> CreateCandidateAsync(
            AgentProcedureContext context,
            AgentProcedureRunEvidence evidence,
            CancellationToken ct)
        {
            var steps = new List<AgentProcedureStep>(evidence.Receipts.Count);
            foreach (var receipt in evidence.Receipts)
            {
                var args = receipt.Arguments.DeepClone().AsObject();
                args["parameters"] = null;
                steps.Add(new AgentProcedureStep(
                    receipt.ToolId,
                    args,
                    [new AgentProcedureBinding("/parameters", AgentProcedureValueSource.Input, "/parameters")]));
            }
            return Task.FromResult<AgentProcedureCandidate?>(new AgentProcedureCandidate(steps));
        }
    }

    private static (string Name, string Description, IReadOnlyList<CodingProcedureStepSpec> Steps, IReadOnlyDictionary<string, string> DefaultParameters)? TryParseRevision(
        AgentProcedureRevision revision)
    {
        if (revision.Steps.Count == 0) return null;
        var steps = new List<CodingProcedureStepSpec>(revision.Steps.Count);
        string? name = null;
        string? description = null;
        IReadOnlyDictionary<string, string>? defaultParams = null;

        foreach (var step in revision.Steps)
        {
            if (step.ToolId != StepToolId) return null;
            StoredStepPayload? payload;
            try { payload = step.Arguments.Deserialize<StoredStepPayload>(Json); }
            catch (JsonException) { return null; }
            if (payload is null) return null;
            name ??= payload.Name;
            description ??= payload.Description;
            defaultParams ??= payload.DefaultParameters;
            steps.Add(payload.Step);
        }

        return (name ?? "Saved procedure", description ?? string.Empty, steps, defaultParams ?? new Dictionary<string, string>());
    }

    private static IReadOnlyDictionary<string, string> MergeParameters(
        IReadOnlyDictionary<string, string>? defaults,
        IReadOnlyDictionary<string, string>? overrides)
    {
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        if (defaults is not null)
        {
            foreach (var (k, v) in defaults)
            {
                var err = CodingProcedureSafetyPolicy.ValidateParameter(k, v);
                if (err is not null) throw new ArgumentException(err, nameof(defaults));
                merged[k] = v;
            }
        }
        if (overrides is not null)
        {
            foreach (var (k, v) in overrides)
            {
                var err = CodingProcedureSafetyPolicy.ValidateParameter(k, v);
                if (err is not null) throw new ArgumentException(err, nameof(overrides));
                merged[k] = v;
            }
        }
        return merged;
    }

    private static bool CheckStepPreconditions(
        string workspaceRoot,
        CodingProcedureStepSpec step,
        out string resolvedWorkDir,
        out string? errorMessage,
        StringBuilder fingerprintBuilder)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(step.WorkingDirectory))
        {
            resolvedWorkDir = workspaceRoot;
        }
        else
        {
            var confined = CodingProcedureSafetyPolicy.TryResolveConfinedPath(workspaceRoot, step.WorkingDirectory);
            if (confined is null || !Directory.Exists(confined))
            {
                resolvedWorkDir = workspaceRoot;
                errorMessage = $"Working directory missing or outside workspace: {step.WorkingDirectory}";
                return false;
            }
            resolvedWorkDir = confined;
            fingerprintBuilder.Append("dir:").Append(step.WorkingDirectory).Append('\n');
        }

        if (step.RequiredFiles is null || step.RequiredFiles.Count == 0) return true;
        foreach (var rel in step.RequiredFiles)
        {
            var full = CodingProcedureSafetyPolicy.TryResolveConfinedPath(workspaceRoot, rel);
            if (full is null || !File.Exists(full))
            {
                errorMessage = $"Precondition file missing or relocated: {rel}";
                return false;
            }
            fingerprintBuilder.Append(rel).Append('|').Append(new FileInfo(full).Length).Append('\n');
        }
        return true;
    }

    private static CodingProcedureStepOutcome EvaluateStepOutcome(
        CodingProcedureStepSpec spec,
        CodingProcedureStepOutcome raw)
    {
        var scrubbedSnippet = CredentialPatterns.Scrub(raw.OutputSnippet ?? string.Empty, "[redacted]");
        if (raw.TimedOut)
            return raw with { OutputSnippet = scrubbedSnippet, Passed = false, FailureMessage = $"Timed out after {spec.TimeoutSeconds}s." };
        if (!raw.Passed && raw.ExitCode < 0)
        {
            var startFailure = string.IsNullOrWhiteSpace(raw.FailureMessage)
                ? "Could not start shell process."
                : CredentialPatterns.Scrub(raw.FailureMessage, "[redacted]");
            return raw with { OutputSnippet = scrubbedSnippet, Passed = false, FailureMessage = startFailure };
        }
        if (raw.ExitCode != spec.ExpectedExitCode)
            return raw with { OutputSnippet = scrubbedSnippet, Passed = false, FailureMessage = $"Exited with code {raw.ExitCode} (expected {spec.ExpectedExitCode})." };
        if (!string.IsNullOrWhiteSpace(spec.RequiredOutputSubstring)
            && !scrubbedSnippet.Contains(spec.RequiredOutputSubstring, StringComparison.OrdinalIgnoreCase))
        {
            return raw with
            {
                OutputSnippet = scrubbedSnippet,
                Passed = false,
                FailureMessage = $"Output did not contain expected verification marker '{spec.RequiredOutputSubstring}'."
            };
        }
        return raw with { OutputSnippet = scrubbedSnippet, Passed = true, FailureMessage = null };
    }

    private static string BuildRepairPrompt(
        string slug,
        string name,
        string failureReason,
        IReadOnlyList<CodingProcedureStepOutcome> outcomes,
        string? detail = null)
    {
        var sb = new StringBuilder(512);
        sb.AppendLine($"The saved learned procedure '{name}' (`{slug}`) failed deterministic replay and needs repair.");
        sb.AppendLine($"Failure reason: `{failureReason}`{(string.IsNullOrWhiteSpace(detail) ? "" : $" — {CredentialPatterns.Scrub(detail, "[redacted]")}")}");
        if (outcomes.Count > 0)
        {
            sb.AppendLine("Observed fresh step outcomes:");
            for (var i = 0; i < outcomes.Count; i++)
            {
                var o = outcomes[i];
                sb.AppendLine($"{i + 1}. `{CredentialPatterns.Scrub(o.Command, "[redacted]")}` -> {(o.Passed ? "PASSED" : $"FAILED (exit {o.ExitCode})")} {o.FailureMessage}");
                if (!o.Passed && !string.IsNullOrWhiteSpace(o.OutputSnippet))
                {
                    var scrubbed = CredentialPatterns.Scrub(o.OutputSnippet, "[redacted]");
                    sb.AppendLine($"   Output: {scrubbed[..Math.Min(320, scrubbed.Length)]}");
                }
            }
        }
        sb.AppendLine("Inspect the current workspace, fix or update the workflow steps, verify they pass, and let me save the repaired revision with `/procedure save " + slug + "`.");
        return sb.ToString();
    }

    // Matches both forward/backslash relative paths and root-level build/config files.
    private static readonly Regex FileRefPattern = new(
        @"(?:^|[\s""'])(?<path>(?:[A-Za-z0-9_.-]+[/\\])*[A-Za-z0-9_.-]+\.(?:csproj|sln|slnx|py|ps1|sh|json|yml|yaml|toml|props|targets|cs|ts|js))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static List<string> ExtractReferencedExistingFiles(string root, string command)
    {
        var list = new List<string>();
        foreach (Match m in FileRefPattern.Matches(command))
        {
            var rel = m.Groups["path"].Value.Replace('\\', '/').TrimStart('/');
            if (list.Contains(rel, StringComparer.OrdinalIgnoreCase)) continue;
            var full = CodingProcedureSafetyPolicy.TryResolveConfinedPath(root, rel);
            if (full is not null && File.Exists(full))
                list.Add(rel);
            if (list.Count == 4) break;
        }
        return list;
    }

    private static string ComputeEvidenceDigest(AgentProcedureKey key, IReadOnlyList<CodingProcedureStepOutcome> outcomes)
    {
        var sb = new StringBuilder(256);
        sb.Append(key.ProfileId).Append('|').Append(key.TaskId);
        foreach (var o in outcomes)
            sb.Append('\n').Append(o.Command).Append('|').Append(o.ExitCode).Append('|').Append(o.Passed);
        return Sha256Hex(sb.ToString());
    }

    private static JsonNode SerializeToNode<T>(T value)
        => JsonSerializer.SerializeToNode(value, Json) ?? new JsonObject();

    private static string Sha256Hex(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

public enum CodingProcedureSlashAction { List, Save, Run, Rollback, Unlock, Export, Import, Verify }

public sealed record CodingProcedureSlashCommand(
    CodingProcedureSlashAction Action,
    string? Target,
    IReadOnlyDictionary<string, string> Parameters,
    Guid? TargetRevisionId = null,
    string? FilePath = null);

/// <summary>Parses <c>/procedure</c> slash commands (<c>list</c>, <c>save &lt;name&gt;</c>, <c>run &lt;slug&gt; [k=v]</c>, <c>rollback &lt;slug&gt; &lt;rev&gt;</c>, <c>unlock &lt;slug&gt;</c>, <c>verify &lt;slug&gt;</c>, <c>export &lt;slug&gt; &lt;path&gt;</c>, <c>import &lt;path&gt;</c>).</summary>
public static class CodingProcedureSlashParser
{
    public const string CommandName = "procedure";

    public static bool TryParse(string? arguments, out CodingProcedureSlashCommand? parsed, out string? error)
    {
        parsed = null;
        error = null;
        var trimmed = (arguments ?? string.Empty).Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, "list", StringComparison.OrdinalIgnoreCase))
        {
            parsed = new CodingProcedureSlashCommand(CodingProcedureSlashAction.List, null, new Dictionary<string, string>());
            return true;
        }

        var parts = trimmed.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts[0].ToLowerInvariant();
        var rest = parts.Length > 1 ? parts[1].Trim() : string.Empty;

        switch (verb)
        {
            case "save":
                if (string.IsNullOrWhiteSpace(rest) || CodingProcedureSafetyPolicy.NormalizeSlug(rest).Length < 2)
                {
                    error = "Usage: /procedure save <name> (2–48 letters/digits, e.g. /procedure save context-tests)";
                    return false;
                }
                parsed = new CodingProcedureSlashCommand(CodingProcedureSlashAction.Save, rest, new Dictionary<string, string>());
                return true;

            case "run":
            case "replay":
                if (string.IsNullOrWhiteSpace(rest))
                {
                    error = "Usage: /procedure run <slug> [param=value ...]";
                    return false;
                }
                var runTokens = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var slug = CodingProcedureSafetyPolicy.NormalizeSlug(runTokens[0]);
                if (slug.Length < 2)
                {
                    error = "Procedure slug must contain at least 2 letters or digits.";
                    return false;
                }
                var paramMap = new Dictionary<string, string>(StringComparer.Ordinal);
                for (var i = 1; i < runTokens.Length; i++)
                {
                    var eq = runTokens[i].IndexOf('=');
                    if (eq <= 0 || eq + 1 >= runTokens[i].Length)
                    {
                        error = $"Invalid parameter '{runTokens[i]}'. Use key=value format.";
                        return false;
                    }
                    var k = runTokens[i][..eq];
                    var v = runTokens[i][(eq + 1)..];
                    if (CodingProcedureSafetyPolicy.ValidateParameter(k, v) is { } pErr)
                    {
                        error = pErr;
                        return false;
                    }
                    paramMap[k] = v;
                }
                parsed = new CodingProcedureSlashCommand(CodingProcedureSlashAction.Run, slug, paramMap);
                return true;

            case "rollback":
                var rbTokens = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var rbSlug = rbTokens.Length > 0 ? CodingProcedureSafetyPolicy.NormalizeSlug(rbTokens[0]) : string.Empty;
                if (rbTokens.Length != 2 || rbSlug.Length < 2 || !Guid.TryParse(rbTokens[1], out var revId))
                {
                    error = "Usage: /procedure rollback <slug> <revision-guid>";
                    return false;
                }
                parsed = new CodingProcedureSlashCommand(
                    CodingProcedureSlashAction.Rollback,
                    rbSlug,
                    new Dictionary<string, string>(),
                    revId);
                return true;

            case "unlock":
                var unlockSlug = CodingProcedureSafetyPolicy.NormalizeSlug(rest);
                if (unlockSlug.Length < 2)
                {
                    error = "Usage: /procedure unlock <slug>";
                    return false;
                }
                parsed = new CodingProcedureSlashCommand(CodingProcedureSlashAction.Unlock, unlockSlug, new Dictionary<string, string>());
                return true;

            case "export":
                var exportParts = rest.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                var exportSlug = exportParts.Length > 0 ? CodingProcedureSafetyPolicy.NormalizeSlug(exportParts[0]) : string.Empty;
                var exportPath = exportParts.Length == 2 ? exportParts[1].Trim().Trim('"', '\'') : string.Empty;
                if (exportParts.Length != 2 || exportSlug.Length < 2 || string.IsNullOrWhiteSpace(exportPath))
                {
                    error = "Usage: /procedure export <slug> <relative-path.crystal.json>";
                    return false;
                }
                parsed = new CodingProcedureSlashCommand(
                    CodingProcedureSlashAction.Export,
                    exportSlug,
                    new Dictionary<string, string>(),
                    FilePath: exportPath);
                return true;

            case "import":
                var importPath = rest.Trim().Trim('"', '\'');
                if (string.IsNullOrWhiteSpace(importPath))
                {
                    error = "Usage: /procedure import <relative-path.crystal.json>";
                    return false;
                }
                parsed = new CodingProcedureSlashCommand(
                    CodingProcedureSlashAction.Import,
                    null,
                    new Dictionary<string, string>(),
                    FilePath: importPath);
                return true;

            case "verify":
                var verifySlug = CodingProcedureSafetyPolicy.NormalizeSlug(rest);
                if (verifySlug.Length < 2)
                {
                    error = "Usage: /procedure verify <slug>";
                    return false;
                }
                parsed = new CodingProcedureSlashCommand(CodingProcedureSlashAction.Verify, verifySlug, new Dictionary<string, string>());
                return true;

            default:
                error = "Usage: /procedure [list | save <name> | run <slug> [k=v ...] | rollback <slug> <revision-guid> | unlock <slug> | verify <slug> | export <slug> <path> | import <path>]";
                return false;
        }
    }
}
