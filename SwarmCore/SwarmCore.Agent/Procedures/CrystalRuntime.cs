using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace SwarmCore.Agent.Procedures;

public sealed record CrystalToolInvocationRequest(
    string StepId,
    string ToolId,
    string InvocationId,
    JsonObject Arguments,
    CrystalSideEffect DeclaredSideEffect,
    CrystalSideEffect EffectiveSideEffect,
    int TimeoutSeconds);

public sealed record CrystalToolExecutionResult(
    JsonNode? StructuredContent = null,
    JsonArray? McpContent = null,
    string? RawText = null,
    int? ExitCode = null,
    bool IsError = false,
    bool WasDispatched = true,
    bool HostCompletionVerified = true,
    bool? OutcomeUncertain = null,
    bool TimedOut = false,
    string? FailureMessage = null,
    AgentProcedureVerification? EffectInspection = null);

public sealed record CrystalAuthorizationDecision(
    bool Allowed,
    string? Reason = null,
    bool IsCallerPermissionError = false);

/// <summary>
/// Host-supplied authority, tool catalog, workspace confinement, and dispatch contract for <c>crystal/0.1</c>.
/// </summary>
public interface ICrystalHost
{
    /// <summary>Stable host verifier identity used in <c>bindingFingerprint</c> and verification receipts.</summary>
    string VerifierId { get; }

    /// <summary>Host safety policy version string used in <c>safetyFingerprint</c>.</summary>
    string PolicyVersion => "crystal-host/0.1";

    /// <summary>Physical workspace root directory for confinement checks (optional if <see cref="ResolveWorkspacePath"/> is supplied).</summary>
    string? WorkspaceRoot { get; }

    /// <summary>
    /// Optional host-supplied canonical workspace path resolver (for example backed by <c>SandboxPathResolver</c>).
    /// Given a workspace-relative POSIX path, returns the canonical physical path if inside the workspace,
    /// or null / throws <see cref="UnauthorizedAccessException"/> if outside.
    /// </summary>
    Func<string, string?>? ResolveWorkspacePath => null;

    /// <summary>Returns the host-authoritative portable tool descriptor for <paramref name="toolId"/>, or null if absent/disabled.</summary>
    CrystalToolDescriptor? GetTool(string toolId);

    /// <summary>
    /// Computes the host-authoritative effective side effect for <paramref name="toolId"/> with <paramref name="materializedArguments"/>.
    /// A Crystal's declared <c>sideEffect</c> is an assertion checked against this method — never authority.
    /// </summary>
    CrystalSideEffect ResolveEffectiveSideEffect(string toolId, JsonObject materializedArguments);

    /// <summary>
    /// Returns true when <paramref name="toolId"/> computes its effective side effect dynamically from materialized arguments
    /// (such that static <see cref="CrystalToolDescriptor.SideEffect"/> may be legitimately overridden per-invocation).
    /// Defaults to false so Pre-Flight enforces static <c>tool.SideEffect == step.SideEffect</c> even on <c>prior_result</c> steps.
    /// </summary>
    bool HasDynamicSideEffect(string toolId) => false;

    /// <summary>Host-permitted side-effect tiers for the active session when <c>crystal.safety</c> is omitted.</summary>
    IReadOnlyList<CrystalSideEffect> SessionAllowedSideEffects =>
    [
        CrystalSideEffect.ReadOnly,
        CrystalSideEffect.WritesLocal,
        CrystalSideEffect.Exec,
        CrystalSideEffect.ExternalSend,
        CrystalSideEffect.Destructive,
    ];

    /// <summary>Authorizes a materialized step against host permissionPolicy / <c>IToolInvocationGuard</c>.</summary>
    Task<CrystalAuthorizationDecision> AuthorizeStepAsync(
        CrystalStep step,
        JsonObject materializedArguments,
        CrystalSideEffect effectiveSideEffect,
        CancellationToken ct = default);

    /// <summary>
    /// Optional host command safety check run post-materialization on <c>exec</c> steps.
    /// Return null or empty when safe, or a denial message when unsafe.
    /// </summary>
    Task<string?> ValidateCommandSafetyAsync(
        CrystalStep step,
        JsonObject materializedArguments,
        CancellationToken ct = default) => Task.FromResult<string?>(null);

    /// <summary>Checks whether an environment variable is present and non-empty without exposing its value.</summary>
    bool IsEnvironmentVariablePresent(string name)
        => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name));

    /// <summary>Returns the current Git branch name for the workspace, or null if unavailable.</summary>
    Task<string?> GetGitBranchAsync(CancellationToken ct = default)
        => Task.FromResult<string?>(null);

    /// <summary>Dispatches the materialized tool invocation through the host's live dispatcher.</summary>
    Task<CrystalToolExecutionResult> DispatchToolAsync(
        CrystalToolInvocationRequest request,
        CancellationToken ct = default);

    /// <summary>Whether the runtime applies the portable deadline to this tool. A monitoring host may own cancellation instead.</summary>
    bool UsesStepTimeout(string toolId) => true;

    /// <summary>Optional observability/fault-injection hook invoked immediately after Phase 1 <c>BeforeDispatch</c> CAS commits.</summary>
    Task OnAfterIntentCheckpointAsync(string stepId, string invocationId, CancellationToken ct = default)
        => Task.CompletedTask;
}

/// <summary>
/// Compliant <c>crystal/0.1</c> runtime built over <see cref="IAgentProcedureStore"/> and <see cref="ICrystalHost"/>.
/// Implements the 7-point Pre-Flight checklist, single-pass template materialization, second-order
/// <c>prior_result</c> re-validation, two-phase write-ahead uncertainty barriers, untrusted import gate,
/// and atomic single-CAS learning/rollback.
/// </summary>
public sealed class CrystalRuntime
{
    public const string DefaultAgentId = "crystal";

    private readonly IAgentProcedureStore _store;
    private readonly string _agentId;

    public CrystalRuntime(IAgentProcedureStore store, string agentId = DefaultAgentId)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        _agentId = agentId;
    }

    public AgentProcedureKey KeyFor(string scopeId, string slug)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        return new AgentProcedureKey(scopeId, _agentId, slug);
    }

    /// <summary>
    /// Validates a portable <c>*.crystal.json</c> from an untrusted source and stores it as an unverified
    /// <see cref="AgentProcedureRevisionState.Candidate"/> revision without modifying <c>ActiveRevisionId</c>.
    /// Imported Crystals refuse execution until explicitly approved and locally verified via <see cref="LearnAndVerifyAsync"/>.
    /// </summary>
    public async Task<CrystalImportResult> ImportUntrustedAsync(
        string scopeId,
        string crystalJson,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        ct.ThrowIfCancellationRequested();

        if (!CrystalCodec.TryParse(crystalJson, out var doc, out var validation))
        {
            return new CrystalImportResult(
                Succeeded: false,
                RevisionId: null,
                HistoryVersion: 0,
                FailureCode: validation.FirstFailureCode ?? "schema_invalid",
                Errors: validation.Errors,
                QueriedEnvVars: []);
        }

        var queriedEnvVars = doc!.Preconditions?
            .Where(p => p.Kind == CrystalPreconditionKind.EnvPresent && !string.IsNullOrEmpty(p.Name))
            .Select(p => p.Name!)
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? [];

        var key = KeyFor(scopeId, doc.Slug);
        var history = await _store.GetAsync(key, ct).ConfigureAwait(false);
        if (TryGetUnresolvedBarrier(history, out var barrierCode))
        {
            return new CrystalImportResult(
                Succeeded: false,
                RevisionId: null,
                HistoryVersion: history!.Version,
                FailureCode: barrierCode,
                Errors: [$"Cannot import while an unresolved '{barrierCode}' barrier is present."],
                QueriedEnvVars: queriedEnvVars);
        }

        var portableJson = CrystalCodec.Serialize(doc);
        var candidate = new AgentProcedureRevision(
            Id: Guid.NewGuid(),
            ParentRevisionId: history?.ActiveRevisionId,
            BindingFingerprint: string.Empty,
            ToolFingerprint: string.Empty,
            Steps: ProjectSteps(doc),
            CreatedAt: DateTimeOffset.UtcNow,
            State: AgentProcedureRevisionState.Candidate,
            Verification: null,
            FailureCode: "unverified")
        {
            CrystalDefinitionJson = portableJson,
        };

        var baseline = history ?? new AgentProcedureHistory(key, 0, null, []);
        var replacement = baseline with
        {
            Version = baseline.Version + 1,
            // Untrusted-Import Invariant: NEVER activate automatically.
            ActiveRevisionId = baseline.ActiveRevisionId,
            Revisions = [.. baseline.Revisions, candidate],
        };

        if (!await _store.CompareExchangeAsync(key, baseline.Version, replacement, ct).ConfigureAwait(false))
        {
            return new CrystalImportResult(
                Succeeded: false,
                RevisionId: null,
                HistoryVersion: baseline.Version,
                FailureCode: "cas_conflict",
                Errors: ["Concurrent modification detected while storing untrusted Crystal import."],
                QueriedEnvVars: queriedEnvVars);
        }

        return new CrystalImportResult(
            Succeeded: true,
            RevisionId: candidate.Id,
            HistoryVersion: replacement.Version,
            FailureCode: null,
            Errors: [],
            QueriedEnvVars: queriedEnvVars);
    }

    /// <summary>
    /// Exports the portable <c>crystal/0.1</c> JSON for the active (or specified) revision,
    /// containing zero host CAS state and zero secrets, with <c>x-*</c> extensions preserved losslessly.
    /// </summary>
    public async Task<string?> ExportPortableAsync(
        string scopeId,
        string slug,
        CancellationToken ct = default,
        Guid? revisionId = null,
        bool indented = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        ct.ThrowIfCancellationRequested();

        var history = await _store.GetAsync(KeyFor(scopeId, slug), ct).ConfigureAwait(false);
        if (history is null) return null;

        var targetId = revisionId ?? history.ActiveRevisionId;
        if (targetId is null) return null;

        var rev = history.Revisions.SingleOrDefault(r => r.Id == targetId);
        if (rev?.CrystalDefinitionJson is null) return null;

        var doc = CrystalCodec.ParseAndValidate(rev.CrystalDefinitionJson);
        return CrystalCodec.Serialize(doc, indented);
    }

    /// <summary>
    /// Explicitly verifies a <see cref="CrystalDocument"/> locally against live host authority, executes all steps
    /// with two-phase uncertainty protection and expectation verification, and atomically promotes it via CAS
    /// (preserving <c>parentRevisionId</c>, superseding the prior active revision, and advancing <c>version</c> by +1).
    /// </summary>
    public async Task<CrystalRunResult> LearnAndVerifyAsync(
        string scopeId,
        CrystalDocument document,
        JsonObject? runtimeInputs,
        ICrystalHost host,
        CancellationToken ct = default,
        long? expectedVersion = null,
        Guid? parentRevisionId = null,
        bool confirmed = false,
        string? learnedTrigger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(host);
        ct.ThrowIfCancellationRequested();

        var validation = CrystalCodec.Validate(document);
        if (!validation.IsValid)
        {
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: validation.FirstFailureCode ?? "schema_invalid",
                FailureMessage: string.Join("; ", validation.Errors),
                CallerError: false,
                RevisionId: null,
                HistoryVersion: 0);
        }

        var key = KeyFor(scopeId, document.Slug);
        var history = await _store.GetAsync(key, ct).ConfigureAwait(false);
        var currentVersion = history?.Version ?? 0;

        if (expectedVersion is { } ev && currentVersion != ev)
        {
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: "version_conflict",
                FailureMessage: $"Expected history version {ev} but found {currentVersion}.",
                CallerError: false,
                RevisionId: history?.ActiveRevisionId,
                HistoryVersion: currentVersion);
        }

        // Fail fast before step 0 on unresolved uncertainty barrier
        if (TryGetUnresolvedBarrier(history, out var barrierCode))
        {
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: barrierCode,
                FailureMessage: $"Unresolved '{barrierCode}' barrier blocks learning until resolved via ResolveUncertaintyAsync.",
                CallerError: false,
                RevisionId: null,
                HistoryVersion: currentVersion,
                RepairPacket: BuildRepairPacket(document, null, barrierCode!, null, null, []));
        }

        // Pre-Flight checks 2..7 before step 0
        if (!TryComputeFingerprints(document, scopeId, host, out var bindingFp, out var toolFp, out var fpError))
        {
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: "tool_schema_changed",
                FailureMessage: fpError,
                CallerError: false,
                RevisionId: history?.ActiveRevisionId,
                HistoryVersion: currentVersion,
                RepairPacket: BuildRepairPacket(document, history?.ActiveRevisionId, "tool_schema_changed", null, null, []));
        }

        var preFlight = await RunPreFlightChecks3To7Async(document, runtimeInputs, host, confirmed, ct).ConfigureAwait(false);
        if (!preFlight.Passed)
        {
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: preFlight.FailureCode,
                FailureMessage: preFlight.FailureMessage,
                CallerError: preFlight.IsCallerError,
                RevisionId: history?.ActiveRevisionId,
                HistoryVersion: currentVersion,
                RepairPacket: preFlight.IsCallerError
                    ? null
                    : BuildRepairPacket(document, history?.ActiveRevisionId, preFlight.FailureCode!, preFlight.FailedStepIndex, preFlight.FailedStepId, []));
        }

        var startingActiveId = history?.ActiveRevisionId;
        var resolvedParentId = parentRevisionId
            ?? startingActiveId
            ?? history?.Revisions.LastOrDefault(r => r.Steps.Count > 0 && r.Verification is not null)?.Id;
        var execState = new ExecutionState(
            Key: key,
            IsReplay: false,
            Document: document,
            BindingFingerprint: bindingFp,
            ToolFingerprint: toolFp,
            ActiveRevisionId: startingActiveId,
            ParentRevisionId: resolvedParentId,
            History: history ?? new AgentProcedureHistory(key, 0, null, []),
            ResolvedInputs: preFlight.ResolvedInputs!,
            PreMaterializedArgs: preFlight.PreMaterializedArgs!,
            EffectiveAllowedSideEffects: preFlight.EffectiveAllowedSideEffects!,
            EvaluatedBaselines: preFlight.EvaluatedBaselines!) { LearnedTrigger = learnedTrigger };

        return await ExecuteStepsAndFinalizeAsync(execState, host, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Replays the currently active verified Crystal with 0 LLM tokens.
    /// Runs all 7 Pre-Flight checks before step 0; enforces per-step second-order <c>prior_result</c>
    /// validation, dynamic side-effect verification, and two-phase write-ahead uncertainty barriers.
    /// </summary>
    public async Task<CrystalRunResult> ReplayAsync(
        string scopeId,
        string slug,
        JsonObject? runtimeInputs,
        ICrystalHost host,
        CancellationToken ct = default,
        long? expectedVersion = null,
        bool confirmed = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        ArgumentNullException.ThrowIfNull(host);
        ct.ThrowIfCancellationRequested();

        var key = KeyFor(scopeId, slug);
        var history = await _store.GetAsync(key, ct).ConfigureAwait(false);
        var currentVersion = history?.Version ?? 0;

        if (expectedVersion is { } ev && currentVersion != ev)
        {
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: "version_conflict",
                FailureMessage: $"Expected history version {ev} but found {currentVersion}.",
                CallerError: false,
                RevisionId: history?.ActiveRevisionId,
                HistoryVersion: currentVersion);
        }

        // Pre-Flight Check 1: unresolved barrier & active revision presence
        if (TryGetUnresolvedBarrier(history, out var barrierCode))
        {
            var (prevDoc, prevRevId) = TryLoadLatestVerifiedDocument(history);
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: barrierCode,
                FailureMessage: $"Unresolved '{barrierCode}' barrier blocks replay until resolved via ResolveUncertaintyAsync.",
                CallerError: false,
                RevisionId: null,
                HistoryVersion: currentVersion,
                RepairPacket: prevDoc is not null ? BuildRepairPacket(prevDoc, prevRevId, barrierCode!, null, null, []) : null);
        }

        if (history is null)
        {
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: "not_found",
                FailureMessage: $"No Crystal found for slug '{slug}'.",
                CallerError: false,
                RevisionId: null,
                HistoryVersion: 0);
        }

        if (history.ActiveRevisionId is null)
        {
            var hasVerifiedLineage = history.Revisions.Any(r => r.Verification is not null && r.Steps.Count > 0);
            var hasUnverifiedCandidate = history.Revisions.Any(r => r.State == AgentProcedureRevisionState.Candidate && r.Verification is null);
            var code = !hasVerifiedLineage && hasUnverifiedCandidate ? "unverified" : "no_active_revision";
            var msg = code == "unverified"
                ? $"Crystal '{slug}' is an unverified import and cannot execute until explicitly approved and verified."
                : $"Crystal '{slug}' has no active verified revision.";
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: code,
                FailureMessage: msg,
                CallerError: false,
                RevisionId: null,
                HistoryVersion: currentVersion);
        }

        var active = history.Revisions.SingleOrDefault(r => r.Id == history.ActiveRevisionId);
        if (active is not { State: AgentProcedureRevisionState.Active, Verification: not null, CrystalDefinitionJson: not null })
        {
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: "unverified",
                FailureMessage: $"Active revision for '{slug}' is missing host verification or portable definition.",
                CallerError: false,
                RevisionId: history.ActiveRevisionId,
                HistoryVersion: currentVersion);
        }

        if (!CrystalCodec.TryParse(active.CrystalDefinitionJson, out var document, out var parseValidation))
        {
            var (committed, rejected) = await RejectActiveRevisionAsync(history, active.Id, parseValidation.FirstFailureCode ?? "schema_invalid", ct).ConfigureAwait(false);
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: committed ? (parseValidation.FirstFailureCode ?? "schema_invalid") : "cas_conflict",
                FailureMessage: committed ? string.Join("; ", parseValidation.Errors) : "Concurrent modification prevented rejecting invalid active revision.",
                CallerError: false,
                RevisionId: active.Id,
                HistoryVersion: rejected.Version);
        }

        // Pre-Flight Check 2: bindingFingerprint & toolFingerprint verification (§3.1)
        var currentBindingFp = CrystalJcsCanonicalizer.ComputeBindingFingerprint(host.VerifierId, scopeId, document!.Slug, document.Mode);
        if (!string.Equals(active.BindingFingerprint, currentBindingFp, StringComparison.Ordinal))
        {
            var (committed, updated) = await RejectActiveRevisionAsync(history, active.Id, "binding_changed", ct).ConfigureAwait(false);
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: committed ? "binding_changed" : "cas_conflict",
                FailureMessage: committed
                    ? "Crystal bindingFingerprint no longer matches the current host scope/verifier/mode."
                    : "Concurrent modification prevented rejecting drifted active revision.",
                CallerError: false,
                RevisionId: active.Id,
                HistoryVersion: updated.Version,
                RepairPacket: committed ? BuildRepairPacket(document, active.Id, "binding_changed", null, null, []) : null);
        }

        if (!TryComputeFingerprints(document, scopeId, host, out _, out var currentToolFp, out var toolErr)
            || !string.Equals(active.ToolFingerprint, currentToolFp, StringComparison.Ordinal))
        {
            var (committed, updated) = await RejectActiveRevisionAsync(history, active.Id, "tool_schema_changed", ct).ConfigureAwait(false);
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: committed ? "tool_schema_changed" : "cas_conflict",
                FailureMessage: committed
                    ? (toolErr ?? "Crystal toolFingerprint no longer matches the host's referenced tools.")
                    : "Concurrent modification prevented rejecting drifted active revision.",
                CallerError: false,
                RevisionId: active.Id,
                HistoryVersion: updated.Version,
                RepairPacket: committed ? BuildRepairPacket(document, active.Id, "tool_schema_changed", null, null, []) : null);
        }

        // Pre-Flight Checks 3..7
        var preFlight = await RunPreFlightChecks3To7Async(document, runtimeInputs, host, confirmed, ct).ConfigureAwait(false);
        if (!preFlight.Passed)
        {
            if (preFlight.IsCallerError)
            {
                // Pre-Flight Atomicity: caller input/permission errors MUST NOT invalidate a healthy active revision.
                return new CrystalRunResult(
                    Succeeded: false,
                    FailureCode: preFlight.FailureCode,
                    FailureMessage: preFlight.FailureMessage,
                    CallerError: true,
                    RevisionId: active.Id,
                    HistoryVersion: history.Version);
            }

            var (committed, updated) = await RejectActiveRevisionAsync(history, active.Id, preFlight.FailureCode!, ct).ConfigureAwait(false);
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: committed ? preFlight.FailureCode : "cas_conflict",
                FailureMessage: committed ? preFlight.FailureMessage : "Concurrent modification prevented rejecting drifted active revision.",
                CallerError: false,
                RevisionId: active.Id,
                HistoryVersion: updated.Version,
                RepairPacket: committed ? BuildRepairPacket(document, active.Id, preFlight.FailureCode!, preFlight.FailedStepIndex, preFlight.FailedStepId, []) : null);
        }

        var execState = new ExecutionState(
            Key: key,
            IsReplay: true,
            Document: document,
            BindingFingerprint: currentBindingFp,
            ToolFingerprint: currentToolFp,
            ActiveRevisionId: active.Id,
            ParentRevisionId: active.Id,
            History: history,
            ResolvedInputs: preFlight.ResolvedInputs!,
            PreMaterializedArgs: preFlight.PreMaterializedArgs!,
            EffectiveAllowedSideEffects: preFlight.EffectiveAllowedSideEffects!,
            EvaluatedBaselines: preFlight.EvaluatedBaselines!);

        return await ExecuteStepsAndFinalizeAsync(execState, host, ct).ConfigureAwait(false);
    }

    /// <summary>Delegates to <see cref="AgentProcedureRuntime.ResolveUncertaintyAsync"/> via atomic CAS.</summary>
    public Task<bool> ResolveUncertaintyAsync(
        string scopeId,
        string slug,
        long expectedVersion,
        AgentProcedureVerification inspection,
        CancellationToken ct = default)
        => AgentProcedureRuntime.ResolveUncertaintyAsync(_store, KeyFor(scopeId, slug), expectedVersion, inspection, ct);

    /// <summary>
    /// Rolls back to a previously verified revision via single-step CAS after verifying current §3.1
    /// <c>bindingFingerprint</c> and <c>toolFingerprint</c>. Blocked while any unresolved uncertainty barrier exists.
    /// </summary>
    public async Task<bool> RollbackAsync(
        string scopeId,
        string slug,
        long expectedVersion,
        Guid targetRevisionId,
        ICrystalHost host,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        ArgumentNullException.ThrowIfNull(host);
        ct.ThrowIfCancellationRequested();

        var key = KeyFor(scopeId, slug);
        var history = await _store.GetAsync(key, ct).ConfigureAwait(false);
        if (history is null || history.Version != expectedVersion) return false;

        var target = history.Revisions.SingleOrDefault(r => r.Id == targetRevisionId);
        if (target?.CrystalDefinitionJson is null) return false;
        if (!CrystalCodec.TryParse(target.CrystalDefinitionJson, out var doc, out _)) return false;

        if (!TryComputeFingerprints(doc!, scopeId, host, out var bindingFp, out var toolFp, out _))
            return false;

        return await AgentProcedureRuntime.RollbackAsync(
            _store, key, expectedVersion, targetRevisionId, bindingFp, toolFp, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the full Pre-Flight checks (validation, input validation, safety-tier intersection, input-only binding
    /// materialization, command safety, effective side-effect &amp; host authorization, and declarative preconditions
    /// including <c>sha256</c>) without mutating store state or dispatching any tools.
    /// </summary>
    public static async Task<CrystalRunResult> DryRunPreFlightAsync(
        CrystalDocument document,
        JsonObject? runtimeInputs,
        ICrystalHost host,
        CancellationToken ct = default,
        bool confirmed = true)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(host);
        ct.ThrowIfCancellationRequested();

        var validation = CrystalCodec.Validate(document);
        if (!validation.IsValid)
        {
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: validation.FirstFailureCode ?? "schema_invalid",
                FailureMessage: string.Join("; ", validation.Errors),
                CallerError: false,
                RevisionId: null,
                HistoryVersion: 0);
        }

        var preFlight = await RunPreFlightChecks3To7Async(document, runtimeInputs, host, confirmed, ct).ConfigureAwait(false);
        if (!preFlight.Passed)
        {
            return new CrystalRunResult(
                Succeeded: false,
                FailureCode: preFlight.FailureCode,
                FailureMessage: preFlight.FailureMessage,
                CallerError: preFlight.IsCallerError,
                RevisionId: null,
                HistoryVersion: 0,
                RepairPacket: preFlight.IsCallerError
                    ? null
                    : BuildRepairPacket(document, null, preFlight.FailureCode!, preFlight.FailedStepIndex, preFlight.FailedStepId, []));
        }

        return new CrystalRunResult(
            Succeeded: true,
            FailureCode: null,
            FailureMessage: null,
            CallerError: false,
            RevisionId: null,
            HistoryVersion: 0,
            Completion: new CrystalCompletionEnvelope(
                document.Slug,
                CrystalWireNames.ToWire(document.Mode),
                Passed: true,
                Summary: $"Dry run Pre-Flight passed for {document.Name} ({document.Steps.Count} step(s), 0 dispatches).",
                StepCount: document.Steps.Count,
                LlmTokens: 0));
    }

    // ── Pre-Flight Checks 3..7 ───────────────────────────────────────────────────

    private sealed record PreFlightResult(
        bool Passed,
        string? FailureCode = null,
        string? FailureMessage = null,
        bool IsCallerError = false,
        int? FailedStepIndex = null,
        string? FailedStepId = null,
        JsonObject? ResolvedInputs = null,
        Dictionary<int, (JsonObject Args, CrystalSideEffect EffectiveSideEffect)>? PreMaterializedArgs = null,
        IReadOnlyList<CrystalSideEffect>? EffectiveAllowedSideEffects = null,
        List<JsonObject>? EvaluatedBaselines = null);

    private static async Task<PreFlightResult> RunPreFlightChecks3To7Async(
        CrystalDocument document,
        JsonObject? runtimeInputs,
        ICrystalHost host,
        bool confirmed,
        CancellationToken ct)
    {
        // Check 3: Runtime parameters + Zero-Secret scan
        if (!CrystalCodec.TryValidateRuntimeInputs(
            document, runtimeInputs, host.WorkspaceRoot, host.ResolveWorkspacePath,
            out var resolvedInputs, out var inputCode, out var inputErr))
        {
            return new PreFlightResult(false, inputCode ?? "invalid_input", inputErr, IsCallerError: true);
        }

        // Check 4: Mode/safety invariants & input-only pre-materialization
        // Always intersect crystal safety.allowedSideEffects with host.SessionAllowedSideEffects
        // so a Crystal can only narrow (never widen) host-permitted side-effect tiers.
        var hostAllowedSet = host.SessionAllowedSideEffects.ToHashSet();
        IReadOnlyList<CrystalSideEffect> effectiveAllowed = document.Safety?.AllowedSideEffects is { } declaredAllowed
            ? declaredAllowed.Where(hostAllowedSet.Contains).Distinct().ToArray()
            : host.SessionAllowedSideEffects;
        var allowedSet = effectiveAllowed.ToHashSet();

        if (document.Output is not null)
        {
            if (!CrystalTemplateEngine.TryExtractPlaceholders(document.Output.SummaryTemplate, out var outPlaceholders, out var outErr))
                return new PreFlightResult(false, "binding_unavailable", outErr, IsCallerError: false);
            foreach (var p in outPlaceholders)
            {
                if (document.Parameters is null || !document.Parameters.ContainsKey(p))
                    return new PreFlightResult(false, "binding_unavailable", $"output.summaryTemplate references unknown parameter '{p}'.", IsCallerError: false);
                if (!resolvedInputs.ContainsKey(p))
                    return new PreFlightResult(false, "invalid_input", $"output.summaryTemplate parameter '{p}' was not provided and has no default.", IsCallerError: true);
            }
        }

        var preMaterialized = new Dictionary<int, (JsonObject Args, CrystalSideEffect EffectiveSideEffect)>();

        for (var i = 0; i < document.Steps.Count; i++)
        {
            var step = document.Steps[i];
            if (document.Mode == CrystalMode.EvidencePreparation && step.SideEffect != CrystalSideEffect.ReadOnly)
            {
                return new PreFlightResult(false, "authority_changed",
                    $"Step '{step.Id}' declares '{CrystalWireNames.ToWire(step.SideEffect)}' in evidence_preparation mode.",
                    IsCallerError: false, FailedStepIndex: i, FailedStepId: step.Id);
            }

            if (!allowedSet.Contains(step.SideEffect))
            {
                return new PreFlightResult(false, "authority_changed",
                    $"Step '{step.Id}' sideEffect '{CrystalWireNames.ToWire(step.SideEffect)}' is not permitted by safety policy.",
                    IsCallerError: false, FailedStepIndex: i, FailedStepId: step.Id);
            }

            var toolDesc = host.GetTool(step.ToolId);
            if (toolDesc is null)
            {
                return new PreFlightResult(false, "tool_schema_changed",
                    $"Step '{step.Id}' tool '{step.ToolId}' is not registered in the host catalog.",
                    IsCallerError: false, FailedStepIndex: i, FailedStepId: step.Id);
            }

            var hasPriorResultBinding = StepHasPriorResultBinding(step);
            if (hasPriorResultBinding)
            {
                if (!host.HasDynamicSideEffect(step.ToolId) && toolDesc.SideEffect != step.SideEffect)
                {
                    return new PreFlightResult(false, "authority_changed",
                        $"Step '{step.Id}' declared sideEffect '{CrystalWireNames.ToWire(step.SideEffect)}' but host catalog classifies '{step.ToolId}' as '{CrystalWireNames.ToWire(toolDesc.SideEffect)}'.",
                        IsCallerError: false, FailedStepIndex: i, FailedStepId: step.Id);
                }

                // Validate all prior_result indices AND pre-validate all input bindings & input-sourced template slots before step 0!
                if (!TryPreValidatePriorResultStepInputs(document, step, i, resolvedInputs, host,
                    out var preCode, out var preErr, out var preCallerErr))
                {
                    return new PreFlightResult(false, preCode, preErr, IsCallerError: preCallerErr, FailedStepIndex: i, FailedStepId: step.Id);
                }
                continue;
            }

            // Input-only step: materialize now (Check 4)
            if (!TryMaterializeStep(document, step, resolvedInputs, priorResults: [], host,
                out var matArgs, out var matCode, out var matErr, out var isCallerErr))
            {
                return new PreFlightResult(false, matCode, matErr, IsCallerError: isCallerErr, FailedStepIndex: i, FailedStepId: step.Id);
            }

            // Check 5: Post-materialization command safety hook for exec tools
            if (step.SideEffect == CrystalSideEffect.Exec)
            {
                var cmdErr = await host.ValidateCommandSafetyAsync(step, matArgs!, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(cmdErr))
                {
                    return new PreFlightResult(false, "authority_changed",
                        $"Command safety check blocked step '{step.Id}': {CrystalResultNormalizer.ScrubMessage(cmdErr)}",
                        IsCallerError: false, FailedStepIndex: i, FailedStepId: step.Id);
                }
            }

            // Check 6: Host EffectiveSideEffect == step.sideEffect & host authorization
            var effective = host.ResolveEffectiveSideEffect(step.ToolId, matArgs!);
            if (effective != step.SideEffect)
            {
                return new PreFlightResult(false, "authority_changed",
                    $"Step '{step.Id}' declared sideEffect '{CrystalWireNames.ToWire(step.SideEffect)}' but host resolved '{CrystalWireNames.ToWire(effective)}'.",
                    IsCallerError: false, FailedStepIndex: i, FailedStepId: step.Id);
            }

            if (document.Mode == CrystalMode.EvidencePreparation && effective != CrystalSideEffect.ReadOnly)
            {
                return new PreFlightResult(false, "authority_changed",
                    $"Step '{step.Id}' resolved to non-read_only sideEffect in evidence_preparation mode.",
                    IsCallerError: false, FailedStepIndex: i, FailedStepId: step.Id);
            }

            if (!allowedSet.Contains(effective))
            {
                return new PreFlightResult(false, "authority_changed",
                    $"Step '{step.Id}' effective sideEffect '{CrystalWireNames.ToWire(effective)}' is not in allowedSideEffects.",
                    IsCallerError: false, FailedStepIndex: i, FailedStepId: step.Id);
            }

            var auth = await host.AuthorizeStepAsync(step, matArgs!, effective, ct).ConfigureAwait(false);
            if (!auth.Allowed)
            {
                return new PreFlightResult(false, "authority_changed",
                    CrystalResultNormalizer.ScrubMessage(auth.Reason) ?? $"Host authorization denied step '{step.Id}'.",
                    IsCallerError: auth.IsCallerPermissionError, FailedStepIndex: i, FailedStepId: step.Id);
            }

            preMaterialized[i] = (matArgs!, effective);
        }

        // Check 7: Evaluate ALL declarative preconditions
        var baselines = new List<JsonObject>();
        if (document.Preconditions is { Count: > 0 })
        {
            foreach (var pre in document.Preconditions)
            {
                var (ok, baseline, failReason) = await EvaluatePreconditionAsync(pre, host, ct).ConfigureAwait(false);
                if (!ok)
                {
                    return new PreFlightResult(false, "precondition_failed", failReason, IsCallerError: false);
                }
                baselines.Add(baseline!);
            }
        }

        // Per-invocation confirmation gate (after Pre-Flight checks 1..7, before step 0).
        // Caller-error semantics preserve the healthy active revision while failing closed with 0 dispatches.
        if (document.Safety?.RequireConfirmation == true && !confirmed)
        {
            return new PreFlightResult(
                Passed: false,
                FailureCode: "confirmation_required",
                FailureMessage: $"Crystal '{document.Name}' requires explicit confirmation before running.",
                IsCallerError: true);
        }

        return new PreFlightResult(
            Passed: true,
            ResolvedInputs: resolvedInputs,
            PreMaterializedArgs: preMaterialized,
            EffectiveAllowedSideEffects: effectiveAllowed,
            EvaluatedBaselines: baselines);
    }

    // ── Per-Step Execution, Two-Phase Write-Ahead Barrier & Finalization ────────

    private sealed class ExecutionState(
        AgentProcedureKey Key,
        bool IsReplay,
        CrystalDocument Document,
        string BindingFingerprint,
        string ToolFingerprint,
        Guid? ActiveRevisionId,
        Guid? ParentRevisionId,
        AgentProcedureHistory History,
        JsonObject ResolvedInputs,
        Dictionary<int, (JsonObject Args, CrystalSideEffect EffectiveSideEffect)> PreMaterializedArgs,
        IReadOnlyList<CrystalSideEffect> EffectiveAllowedSideEffects,
        List<JsonObject> EvaluatedBaselines)
    {
        public AgentProcedureKey Key { get; } = Key;
        public bool IsReplay { get; } = IsReplay;
        public CrystalDocument Document { get; } = Document;
        public string? LearnedTrigger { get; init; }
        public string BindingFingerprint { get; } = BindingFingerprint;
        public string ToolFingerprint { get; } = ToolFingerprint;
        public Guid? StartingActiveRevisionId { get; } = ActiveRevisionId;
        public Guid? ParentRevisionId { get; } = ParentRevisionId;
        public AgentProcedureHistory History { get; set; } = History;
        public JsonObject ResolvedInputs { get; } = ResolvedInputs;
        public Dictionary<int, (JsonObject Args, CrystalSideEffect EffectiveSideEffect)> PreMaterializedArgs { get; } = PreMaterializedArgs;
        public IReadOnlyList<CrystalSideEffect> EffectiveAllowedSideEffects { get; } = EffectiveAllowedSideEffects;
        public List<JsonObject> EvaluatedBaselines { get; } = EvaluatedBaselines;

        public Guid? IntentCheckpointId { get; set; }
        public bool HasCommittedMutation { get; set; }
    }

    private async Task<CrystalRunResult> ExecuteStepsAndFinalizeAsync(ExecutionState state, ICrystalHost host, CancellationToken ct)
    {
        var doc = state.Document;
        var allowedSet = state.EffectiveAllowedSideEffects.ToHashSet();
        var outcomes = new List<CrystalStepOutcome>(doc.Steps.Count);
        var normalizedResults = new List<JsonNode?>(doc.Steps.Count);

        for (var i = 0; i < doc.Steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var step = doc.Steps[i];

            JsonObject materializedArgs;
            CrystalSideEffect effectiveSideEffect;

            if (state.PreMaterializedArgs.TryGetValue(i, out var pre))
            {
                materializedArgs = pre.Args;
                effectiveSideEffect = pre.EffectiveSideEffect;
            }
            else
            {
                // Per-Step Second-Order Validation for prior_result-dependent step BEFORE dispatch (§5.3 step 1)
                if (!TryMaterializeStep(doc, step, state.ResolvedInputs, normalizedResults, host,
                    out var matArgs, out var matCode, out var matErr, out _))
                {
                    outcomes.Add(new CrystalStepOutcome(step.Id, null, false, false, null, false, false, matErr, null));
                    return await HandleStepFailureAsync(state, i, step.Id, matCode!, matErr!, outcomes, ct).ConfigureAwait(false);
                }

                if (step.SideEffect == CrystalSideEffect.Exec)
                {
                    var cmdErr = await host.ValidateCommandSafetyAsync(step, matArgs!, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(cmdErr))
                    {
                        var msg = $"Post-materialization command safety check blocked step '{step.Id}': {CrystalResultNormalizer.ScrubMessage(cmdErr)}";
                        outcomes.Add(new CrystalStepOutcome(step.Id, null, false, false, null, false, false, msg, null));
                        return await HandleStepFailureAsync(state, i, step.Id, "authority_changed", msg, outcomes, ct).ConfigureAwait(false);
                    }
                }

                effectiveSideEffect = host.ResolveEffectiveSideEffect(step.ToolId, matArgs!);
                if (effectiveSideEffect != step.SideEffect)
                {
                    var msg = $"Step '{step.Id}' escalated sideEffect from '{CrystalWireNames.ToWire(step.SideEffect)}' to '{CrystalWireNames.ToWire(effectiveSideEffect)}' after prior_result materialization.";
                    outcomes.Add(new CrystalStepOutcome(step.Id, null, false, false, null, false, false, msg, null));
                    return await HandleStepFailureAsync(state, i, step.Id, "authority_changed", msg, outcomes, ct).ConfigureAwait(false);
                }

                if ((doc.Mode == CrystalMode.EvidencePreparation && effectiveSideEffect != CrystalSideEffect.ReadOnly)
                    || !allowedSet.Contains(effectiveSideEffect))
                {
                    var msg = $"Step '{step.Id}' effective sideEffect '{CrystalWireNames.ToWire(effectiveSideEffect)}' violates safety/mode policy.";
                    outcomes.Add(new CrystalStepOutcome(step.Id, null, false, false, null, false, false, msg, null));
                    return await HandleStepFailureAsync(state, i, step.Id, "authority_changed", msg, outcomes, ct).ConfigureAwait(false);
                }

                var auth = await host.AuthorizeStepAsync(step, matArgs!, effectiveSideEffect, ct).ConfigureAwait(false);
                if (!auth.Allowed)
                {
                    var msg = CrystalResultNormalizer.ScrubMessage(auth.Reason) ?? $"Host authorization denied step '{step.Id}' after prior_result materialization.";
                    outcomes.Add(new CrystalStepOutcome(step.Id, null, false, false, null, false, false, msg, null));
                    return await HandleStepFailureAsync(state, i, step.Id, "authority_changed", msg, outcomes, ct).ConfigureAwait(false);
                }

                materializedArgs = matArgs!;
            }

            var isMutating = effectiveSideEffect != CrystalSideEffect.ReadOnly;
            var invocationId = Guid.NewGuid().ToString("N");

            // Phase 1 (BeforeDispatch): durable outcome_uncertain checkpoint via CAS BEFORE invoking any non-read_only tool
            if (isMutating)
            {
                if (!await WriteIntentCheckpointAsync(state, "outcome_uncertain", invocationId, ct).ConfigureAwait(false))
                {
                    return new CrystalRunResult(
                        Succeeded: false,
                        FailureCode: "cas_conflict",
                        FailureMessage: "Failed to commit write-ahead intent checkpoint before dispatch.",
                        CallerError: false,
                        RevisionId: state.StartingActiveRevisionId,
                        HistoryVersion: state.History.Version,
                        Outcomes: outcomes);
                }

                // Hook invoked after durable BeforeDispatch CAS commits and before DispatchToolAsync.
                // A simulated crash (exception) here leaves the durable outcome_uncertain barrier intact.
                await host.OnAfterIntentCheckpointAsync(step.Id, invocationId, ct).ConfigureAwait(false);
            }

            CrystalToolExecutionResult result;
            var request = new CrystalToolInvocationRequest(
                StepId: step.Id,
                ToolId: step.ToolId,
                InvocationId: invocationId,
                Arguments: materializedArgs.DeepClone().AsObject(),
                DeclaredSideEffect: step.SideEffect,
                EffectiveSideEffect: effectiveSideEffect,
                TimeoutSeconds: step.TimeoutSeconds);

            using var timeoutCts = host.UsesStepTimeout(step.ToolId)
                ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                : null;
            timeoutCts?.CancelAfter(TimeSpan.FromSeconds(step.TimeoutSeconds));
            try
            {
                result = await host.DispatchToolAsync(request, timeoutCts?.Token ?? ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts?.IsCancellationRequested == true)
            {
                result = new CrystalToolExecutionResult(
                    IsError: true,
                    WasDispatched: true,
                    HostCompletionVerified: false,
                    OutcomeUncertain: true,
                    TimedOut: true,
                    FailureMessage: $"Step '{step.Id}' timed out after {step.TimeoutSeconds}s.");
            }

            var normalized = CrystalResultNormalizer.Normalize(
                result.StructuredContent, result.McpContent, result.RawText, result.ExitCode);
            var rawOutputForTail = ExtractOutputTextForTail(result, normalized);
            var scrubbedTail = CrystalResultNormalizer.ScrubOutputTail(rawOutputForTail);
            var snippet = CrystalResultNormalizer.ScrubTailSnippet(rawOutputForTail);

            // Phase 2 (AfterDispatch): reconcile uncertainty, errors, and expectations
            var uncertain = isMutating && result.WasDispatched
                && (result.TimedOut || result.OutcomeUncertain == true
                    || (result.IsError && result.OutcomeUncertain != false)
                    || (!result.IsError && !result.HostCompletionVerified));

            if (uncertain)
            {
                // Leave durable outcome_uncertain barrier in place!
                var msg = CrystalResultNormalizer.ScrubMessage(result.FailureMessage) ?? $"Step '{step.Id}' ended with uncertain physical outcome.";
                outcomes.Add(new CrystalStepOutcome(
                    step.Id, invocationId, result.WasDispatched, true, result.ExitCode, result.TimedOut, false, msg, snippet));
                return new CrystalRunResult(
                    Succeeded: false,
                    FailureCode: "outcome_uncertain",
                    FailureMessage: msg,
                    CallerError: false,
                    RevisionId: null,
                    HistoryVersion: state.History.Version,
                    RepairPacket: BuildRepairPacket(doc, state.StartingActiveRevisionId, "outcome_uncertain", i, step.Id, outcomes),
                    Outcomes: outcomes);
            }

            if (!result.WasDispatched || result.IsError || result.TimedOut)
            {
                var msg = CrystalResultNormalizer.ScrubMessage(result.FailureMessage) ?? $"Step '{step.Id}' failed.";
                outcomes.Add(new CrystalStepOutcome(
                    step.Id, invocationId, result.WasDispatched, false, result.ExitCode, result.TimedOut, false, msg, snippet));
                return await HandleStepFailureAsync(state, i, step.Id, "step_failed", msg, outcomes, ct).ConfigureAwait(false);
            }

            // Confirmed non-error execution of a mutating step
            if (isMutating && result.WasDispatched)
            {
                state.HasCommittedMutation = true;
                if (i < doc.Steps.Count - 1)
                {
                    if (!await WriteIntentCheckpointAsync(state, "effect_checkpoint_required", invocationId, ct, result.EffectInspection).ConfigureAwait(false))
                    {
                        return new CrystalRunResult(
                            Succeeded: false,
                            FailureCode: "cas_conflict",
                            FailureMessage: "Concurrent CAS conflict while recording committed effect checkpoint.",
                            CallerError: false,
                            RevisionId: state.StartingActiveRevisionId,
                            HistoryVersion: state.History.Version,
                            Outcomes: outcomes);
                    }
                }
            }

            // Evaluate deterministic post-step expectations
            if (!EvaluateExpectations(step, result, normalized, scrubbedTail, out var expError))
            {
                outcomes.Add(new CrystalStepOutcome(
                    step.Id, invocationId, result.WasDispatched, false, result.ExitCode, false, false, expError, snippet));
                return await HandleStepFailureAsync(state, i, step.Id, "verification_failed", expError!, outcomes, ct).ConfigureAwait(false);
            }

            outcomes.Add(new CrystalStepOutcome(
                step.Id, invocationId, result.WasDispatched, false, result.ExitCode, false, true, null, snippet));
            normalizedResults.Add(normalized);
        }

        // All steps succeeded! Compute verification receipt and perform final CAS.
        var verification = BuildVerificationReceipt(state, outcomes, host);

        Guid finalRevisionId;
        if (state.IsReplay)
        {
            finalRevisionId = state.StartingActiveRevisionId!.Value;
            if (state.IntentCheckpointId is { } cpId)
            {
                var reconciled = state.History with
                {
                    Version = state.History.Version + 1,
                    ActiveRevisionId = finalRevisionId,
                    Revisions = state.History.Revisions.Select(r =>
                        r.Id == cpId
                            ? r with { FailureCode = "outcome_inspected", Verification = verification }
                            : r.Id == finalRevisionId
                                ? r with { State = AgentProcedureRevisionState.Active, FailureCode = null }
                                : r).ToArray(),
                };
                if (!await _store.CompareExchangeAsync(state.Key, state.History.Version, reconciled, ct).ConfigureAwait(false))
                {
                    return new CrystalRunResult(
                        Succeeded: false,
                        FailureCode: "cas_conflict",
                        FailureMessage: "Failed to reconcile replay intent checkpoint via CAS.",
                        CallerError: false,
                        RevisionId: finalRevisionId,
                        HistoryVersion: state.History.Version,
                        Outcomes: outcomes);
                }
                state.History = reconciled;
            }
        }
        else
        {
            // LearnAndVerify: atomic single-CAS promotion preserving parentRevisionId & marking prior active superseded
            var portableJson = CrystalCodec.Serialize(doc);
            var promoted = new AgentProcedureRevision(
                Id: Guid.NewGuid(),
                ParentRevisionId: state.ParentRevisionId,
                BindingFingerprint: state.BindingFingerprint,
                ToolFingerprint: state.ToolFingerprint,
                Steps: ProjectSteps(doc),
                CreatedAt: DateTimeOffset.UtcNow,
                State: AgentProcedureRevisionState.Active,
                Verification: verification,
                FailureCode: null)
            {
                CrystalDefinitionJson = portableJson,
                LearnedTrigger = state.LearnedTrigger,
                VerifiedFileHashes = state.LearnedTrigger is null ? null : state.EvaluatedBaselines
                    .Where(b => (string?)b["kind"] == "file_exists").GroupBy(b => (string)b["path"]!)
                    .ToDictionary(g => g.Key, g => (string)g.First()["sha256"]!),
            };

            var updatedRevisions = state.History.Revisions.Select(r =>
            {
                if (state.IntentCheckpointId is { } cpId && r.Id == cpId)
                    return r with { FailureCode = "outcome_inspected", Verification = verification };
                if (r.State == AgentProcedureRevisionState.Active
                    || (state.StartingActiveRevisionId is { } prevId && r.Id == prevId))
                    return r with { State = AgentProcedureRevisionState.Superseded, FailureCode = null };
                return r;
            }).Append(promoted).ToArray();

            var replacement = state.History with
            {
                Version = state.History.Version + 1,
                ActiveRevisionId = promoted.Id,
                Revisions = updatedRevisions,
            };

            if (!await _store.CompareExchangeAsync(state.Key, state.History.Version, replacement, ct).ConfigureAwait(false))
            {
                return new CrystalRunResult(
                    Succeeded: false,
                    FailureCode: "cas_conflict",
                    FailureMessage: "Concurrent CAS conflict prevented promoting the newly verified Crystal revision.",
                    CallerError: false,
                    RevisionId: state.StartingActiveRevisionId,
                    HistoryVersion: state.History.Version,
                    Outcomes: outcomes);
            }

            state.History = replacement;
            finalRevisionId = promoted.Id;
        }

        // Build deterministic output envelope (§4.6)
        if (doc.Mode == CrystalMode.EvidencePreparation)
        {
            var evidenceItems = new List<CrystalEvidenceItem>(doc.Steps.Count);
            for (var i = 0; i < doc.Steps.Count; i++)
            {
                evidenceItems.Add(new CrystalEvidenceItem(
                    doc.Steps[i].Id,
                    doc.Steps[i].ToolId,
                    CrystalResultNormalizer.ScrubJsonNode(normalizedResults[i])));
            }
            return new CrystalRunResult(
                Succeeded: true,
                FailureCode: null,
                FailureMessage: null,
                CallerError: false,
                RevisionId: finalRevisionId,
                HistoryVersion: state.History.Version,
                Evidence: new CrystalEvidenceEnvelope(doc.Slug, CrystalWireNames.ToWire(CrystalMode.EvidencePreparation), evidenceItems),
                Outcomes: outcomes);
        }
        else
        {
            var summary = RenderSummary(doc, state.ResolvedInputs);
            return new CrystalRunResult(
                Succeeded: true,
                FailureCode: null,
                FailureMessage: null,
                CallerError: false,
                RevisionId: finalRevisionId,
                HistoryVersion: state.History.Version,
                Completion: new CrystalCompletionEnvelope(
                    Crystal: doc.Slug,
                    Mode: CrystalWireNames.ToWire(CrystalMode.VerifiedCompletion),
                    Passed: true,
                    Summary: summary,
                    StepCount: doc.Steps.Count,
                    LlmTokens: 0),
                Outcomes: outcomes);
        }
    }

    private async Task<CrystalRunResult> HandleStepFailureAsync(
        ExecutionState state,
        int stepIndex,
        string stepId,
        string failureCode,
        string failureMessage,
        IReadOnlyList<CrystalStepOutcome> outcomes,
        CancellationToken ct)
    {
        var effectiveCode = failureCode;
        var scrubbedMessage = CrystalResultNormalizer.ScrubMessage(failureMessage) ?? failureMessage;
        if (state.HasCommittedMutation)
        {
            // Earlier mutating step already committed -> mark effect_checkpoint_required so repair doesn't repeat committed mutations
            effectiveCode = "effect_checkpoint_required";
            if (!await WriteIntentCheckpointAsync(state, "effect_checkpoint_required", null, ct).ConfigureAwait(false))
            {
                return new CrystalRunResult(
                    Succeeded: false,
                    FailureCode: "cas_conflict",
                    FailureMessage: "Concurrent CAS conflict prevented recording effect_checkpoint_required barrier.",
                    CallerError: false,
                    RevisionId: state.StartingActiveRevisionId,
                    HistoryVersion: state.History.Version,
                    Outcomes: outcomes);
            }
        }
        else if (state.IntentCheckpointId is { } cpId)
        {
            // Clean failure with NO earlier committed mutation -> transition pending outcome_uncertain checkpoint cleanly.
            // During LearnAndVerify (!state.IsReplay), if a prior healthy active revision existed, restore it
            // instead of invalidating a working active revision when an unverified candidate fails before mutating.
            var transitionCode = failureCode;
            var restorePriorActive = !state.IsReplay && state.StartingActiveRevisionId is { } prevId ? prevId : (Guid?)null;
            var replacement = state.History with
            {
                Version = state.History.Version + 1,
                ActiveRevisionId = restorePriorActive,
                Revisions = state.History.Revisions.Select(r =>
                    r.Id == cpId
                        ? r with { FailureCode = transitionCode }
                        : restorePriorActive is { } priorId && r.Id == priorId
                            ? r with { State = AgentProcedureRevisionState.Active, FailureCode = null }
                            : state.StartingActiveRevisionId is { } startId && r.Id == startId && r.FailureCode == "outcome_uncertain"
                                ? r with { State = AgentProcedureRevisionState.Rejected, FailureCode = transitionCode }
                                : r).ToArray(),
            };
            if (!await _store.CompareExchangeAsync(state.Key, state.History.Version, replacement, ct).ConfigureAwait(false))
            {
                return new CrystalRunResult(
                    Succeeded: false,
                    FailureCode: "cas_conflict",
                    FailureMessage: "Concurrent CAS conflict prevented transitioning pending intent checkpoint.",
                    CallerError: false,
                    RevisionId: state.StartingActiveRevisionId,
                    HistoryVersion: state.History.Version,
                    Outcomes: outcomes);
            }
            state.History = replacement;
            state.IntentCheckpointId = null;
        }
        else if (state.IsReplay && state.StartingActiveRevisionId is { } activeId)
        {
            var (committed, updated) = await RejectActiveRevisionAsync(state.History, activeId, failureCode, ct).ConfigureAwait(false);
            state.History = updated;
            if (!committed)
            {
                return new CrystalRunResult(
                    Succeeded: false,
                    FailureCode: "cas_conflict",
                    FailureMessage: "Concurrent CAS conflict prevented rejecting failed active revision.",
                    CallerError: false,
                    RevisionId: state.StartingActiveRevisionId,
                    HistoryVersion: state.History.Version,
                    Outcomes: outcomes);
            }
        }

        return new CrystalRunResult(
            Succeeded: false,
            FailureCode: effectiveCode,
            FailureMessage: scrubbedMessage,
            CallerError: false,
            RevisionId: state.StartingActiveRevisionId,
            HistoryVersion: state.History.Version,
            RepairPacket: BuildRepairPacket(state.Document, state.StartingActiveRevisionId, effectiveCode, stepIndex, stepId, outcomes),
            Outcomes: outcomes);
    }

    private async Task<bool> WriteIntentCheckpointAsync(
        ExecutionState state,
        string code,
        string? invocationId,
        CancellationToken ct,
        AgentProcedureVerification? effectInspection = null)
    {
        var history = state.History;
        var existing = state.IntentCheckpointId is { } existingId
            ? history.Revisions.SingleOrDefault(r => r.Id == existingId)
            : null;

        if (existing is not null && existing.FailureCode == code && (effectInspection is null || existing.EffectInspection == effectInspection))
            return true;

        var id = existing?.Id ?? Guid.NewGuid();
        var revisions = existing is null
            ? history.Revisions.Select(r =>
                r.Id == history.ActiveRevisionId
                    ? r with { State = AgentProcedureRevisionState.Rejected, FailureCode = code }
                    : r)
                .Append(new AgentProcedureRevision(
                    Id: id,
                    ParentRevisionId: history.ActiveRevisionId,
                    BindingFingerprint: state.BindingFingerprint,
                    ToolFingerprint: state.ToolFingerprint,
                    Steps: [],
                    CreatedAt: DateTimeOffset.UtcNow,
                    State: AgentProcedureRevisionState.Rejected,
                    Verification: null,
                    FailureCode: code)
                {
                    InspectionLabel = invocationId,
                    EffectInspection = effectInspection,
                }).ToArray()
            : history.Revisions.Select(r =>
                r.Id == id
                    ? r with
                    {
                        FailureCode = code,
                        InspectionLabel = invocationId ?? r.InspectionLabel,
                        EffectInspection = effectInspection ?? r.EffectInspection,
                    }
                    : state.StartingActiveRevisionId is { } startId && r.Id == startId && r.FailureCode == "outcome_uncertain"
                        ? r with { FailureCode = code }
                        : r).ToArray();

        var replacement = history with
        {
            Version = history.Version + 1,
            ActiveRevisionId = null,
            Revisions = revisions,
        };

        if (!await _store.CompareExchangeAsync(state.Key, history.Version, replacement, ct).ConfigureAwait(false))
            return false;

        state.History = replacement;
        state.IntentCheckpointId = id;
        return true;
    }

    private async Task<(bool Committed, AgentProcedureHistory History)> RejectActiveRevisionAsync(
        AgentProcedureHistory history,
        Guid activeId,
        string failureCode,
        CancellationToken ct)
    {
        var replacement = history with
        {
            Version = history.Version + 1,
            ActiveRevisionId = null,
            Revisions = history.Revisions.Select(r =>
                r.Id == activeId
                    ? r with { State = AgentProcedureRevisionState.Rejected, FailureCode = failureCode }
                    : r).ToArray(),
        };
        if (await _store.CompareExchangeAsync(history.Key, history.Version, replacement, ct).ConfigureAwait(false))
            return (true, replacement);
        return (false, history);
    }

    // ── Materialization, Expectations & Helpers ──────────────────────────────────

    /// <summary>
    /// Pre-validates a step that depends on <c>prior_result</c>: checks all <c>prior_result</c> indices,
    /// validates every <c>input</c>-sourced direct binding and template slot against <paramref name="resolvedInputs"/>,
    /// and enforces post-materialization Zero-Secret checks on input-only template bindings before step 0 runs.
    /// </summary>
    private static bool TryPreValidatePriorResultStepInputs(
        CrystalDocument document,
        CrystalStep step,
        int stepIndex,
        JsonObject resolvedInputs,
        ICrystalHost host,
        out string? failureCode,
        out string? error,
        out bool isCallerError)
    {
        failureCode = null;
        error = null;
        isCallerError = false;

        if (step.Bindings is null) return true;

        foreach (var binding in step.Bindings)
        {
            if (binding.Kind == CrystalBindingKind.Direct)
            {
                if (binding.Source == CrystalValueSource.PriorResult)
                {
                    if (binding.StepIndex is null || binding.StepIndex < 0 || binding.StepIndex >= stepIndex)
                    {
                        failureCode = "binding_unavailable";
                        error = $"Step '{step.Id}' references invalid prior_result stepIndex.";
                        return false;
                    }
                }
                else if (binding.Source == CrystalValueSource.Input)
                {
                    if (!CrystalJsonPointer.TryGet(resolvedInputs, binding.SourcePointer!, out var resolvedValue))
                    {
                        failureCode = "binding_unavailable";
                        error = $"Step '{step.Id}' binding sourcePointer '{binding.SourcePointer}' did not resolve.";
                        return false;
                    }
                    if (CrystalCodec.HasForbiddenControlCharsInNode(resolvedValue))
                    {
                        failureCode = "authority_changed";
                        error = $"Step '{step.Id}' input binding contains forbidden control characters.";
                        return false;
                    }
                }
            }
            else if (binding.Kind == CrystalBindingKind.Template && binding.Slots is not null)
            {
                var inputOnlyTemplate = true;
                var slotValues = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var kv in binding.Slots)
                {
                    var slotName = kv.Key;
                    var vref = kv.Value;
                    if (vref.Source == CrystalValueSource.PriorResult)
                    {
                        inputOnlyTemplate = false;
                        if (vref.StepIndex is null || vref.StepIndex < 0 || vref.StepIndex >= stepIndex)
                        {
                            failureCode = "binding_unavailable";
                            error = $"Step '{step.Id}' template slot '{slotName}' references invalid prior_result stepIndex.";
                            return false;
                        }
                    }
                    else if (vref.Source == CrystalValueSource.Input)
                    {
                        if (!TryResolveInputTemplateSlot(document, step, slotName, vref, resolvedInputs, host,
                            out var formatted, out failureCode, out error, out isCallerError))
                        {
                            return false;
                        }
                        slotValues[slotName] = formatted;
                    }
                }

                if (inputOnlyTemplate)
                {
                    if (!CrystalTemplateEngine.TryExpandSinglePass(binding.Template!, slotValues, out var rendered, out var expandErr))
                    {
                        failureCode = "binding_unavailable";
                        error = $"Step '{step.Id}' template expansion failed: {expandErr}";
                        return false;
                    }
                    if (CrystalCodec.ContainsSecret(rendered))
                    {
                        failureCode = "secret_detected";
                        error = $"Step '{step.Id}' materialized template string contains a detected secret.";
                        isCallerError = true;
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private static bool TryResolveInputTemplateSlot(
        CrystalDocument document,
        CrystalStep step,
        string slotName,
        CrystalValueRef vref,
        JsonObject resolvedInputs,
        ICrystalHost host,
        out string formatted,
        out string? failureCode,
        out string? error,
        out bool isCallerError)
    {
        formatted = string.Empty;
        failureCode = null;
        error = null;
        isCallerError = false;

        if (!CrystalJsonPointer.TryGet(resolvedInputs, vref.SourcePointer, out var rawVal))
        {
            failureCode = "binding_unavailable";
            error = $"Step '{step.Id}' template slot '{slotName}' input pointer '{vref.SourcePointer}' did not resolve.";
            return false;
        }

        var topParam = CrystalJsonPointer.ParseSegments(vref.SourcePointer)[0];
        if (document.Parameters is not null && document.Parameters.TryGetValue(topParam, out var pSpec))
        {
            if (pSpec.Type == CrystalParamType.String && pSpec.EffectiveStringSafetyClass == CrystalStringSafetyClass.PlainText)
            {
                failureCode = "authority_changed";
                error = $"Step '{step.Id}' template slot '{slotName}' cannot bind plain_text parameter '{topParam}'.";
                return false;
            }

            if (pSpec.Type == CrystalParamType.Enum)
            {
                if (!CrystalCodec.TryGetString(rawVal, out var enumStr)
                    || pSpec.EnumValues is null
                    || !pSpec.EnumValues.Contains(enumStr, StringComparer.Ordinal))
                {
                    failureCode = "invalid_input";
                    error = $"Step '{step.Id}' template slot '{slotName}' value is not in enum allowlist.";
                    isCallerError = true;
                    return false;
                }
                formatted = enumStr;
                return true;
            }

            var slotClass = vref.SafetyClass ?? ParamTypeToSlotClass(pSpec.Type);
            if (!CrystalTemplateEngine.TryFormatValidatedSlotValue(
                rawVal, slotClass, pSpec.EffectiveMaxLength, host.WorkspaceRoot, host.ResolveWorkspacePath,
                out formatted, out var slotErr))
            {
                failureCode = "invalid_input";
                error = $"Step '{step.Id}' template slot '{slotName}': {slotErr}";
                isCallerError = true;
                return false;
            }
            return true;
        }

        failureCode = "binding_unavailable";
        error = $"Step '{step.Id}' template slot '{slotName}' references undeclared parameter '{topParam}'.";
        return false;
    }

    private static bool TryMaterializeStep(
        CrystalDocument document,
        CrystalStep step,
        JsonObject resolvedInputs,
        IReadOnlyList<JsonNode?> priorResults,
        ICrystalHost host,
        out JsonObject? materializedArgs,
        out string? failureCode,
        out string? error,
        out bool isCallerError)
    {
        materializedArgs = null;
        failureCode = null;
        error = null;
        isCallerError = false;

        JsonNode? working = step.Arguments.DeepClone();
        if (step.Bindings is { Count: > 0 })
        {
            foreach (var binding in step.Bindings)
            {
                if (binding.Kind == CrystalBindingKind.Direct)
                {
                    JsonNode? sourceRoot;
                    if (binding.Source == CrystalValueSource.Input)
                    {
                        sourceRoot = resolvedInputs;
                    }
                    else if (binding.Source == CrystalValueSource.PriorResult
                        && binding.StepIndex is { } idx && idx >= 0 && idx < priorResults.Count)
                    {
                        sourceRoot = priorResults[idx];
                    }
                    else
                    {
                        failureCode = "binding_unavailable";
                        error = $"Step '{step.Id}' direct binding source is unavailable.";
                        return false;
                    }

                    if (!CrystalJsonPointer.TryGet(sourceRoot, binding.SourcePointer!, out var resolvedValue))
                    {
                        failureCode = "binding_unavailable";
                        error = $"Step '{step.Id}' binding sourcePointer '{binding.SourcePointer}' did not resolve.";
                        return false;
                    }

                    if (binding.Source == CrystalValueSource.PriorResult)
                    {
                        if (CrystalCodec.ContainsSecretInJsonNode(resolvedValue, binding.SourcePointer!, out _))
                        {
                            failureCode = "authority_changed";
                            error = $"Step '{step.Id}' prior_result value contains a detected secret.";
                            return false;
                        }
                        if (CrystalCodec.HasForbiddenControlCharsInNode(resolvedValue))
                        {
                            failureCode = "authority_changed";
                            error = $"Step '{step.Id}' prior_result value contains forbidden control characters.";
                            return false;
                        }
                    }

                    if (!CrystalJsonPointer.TrySet(ref working, binding.TargetPointer, resolvedValue?.DeepClone()))
                    {
                        failureCode = "binding_unavailable";
                        error = $"Step '{step.Id}' targetPointer '{binding.TargetPointer}' could not be applied.";
                        return false;
                    }
                }
                else if (binding.Kind == CrystalBindingKind.Template)
                {
                    var slotValues = new Dictionary<string, string>(StringComparer.Ordinal);
                    var allSlotsFromInput = true;
                    foreach (var kv in binding.Slots!)
                    {
                        var slotName = kv.Key;
                        var vref = kv.Value;

                        if (vref.Source == CrystalValueSource.Input)
                        {
                            if (!TryResolveInputTemplateSlot(document, step, slotName, vref, resolvedInputs, host,
                                out var formatted, out failureCode, out error, out isCallerError))
                            {
                                return false;
                            }
                            slotValues[slotName] = formatted;
                        }
                        else if (vref.Source == CrystalValueSource.PriorResult
                            && vref.StepIndex is { } idx && idx >= 0 && idx < priorResults.Count)
                        {
                            allSlotsFromInput = false;
                            if (!CrystalJsonPointer.TryGet(priorResults[idx], vref.SourcePointer, out var rawVal))
                            {
                                failureCode = "binding_unavailable";
                                error = $"Step '{step.Id}' template slot '{slotName}' prior_result pointer '{vref.SourcePointer}' did not resolve.";
                                return false;
                            }

                            var slotClass = vref.SafetyClass ?? CrystalSlotSafetyClass.StrictToken;
                            if (!CrystalTemplateEngine.TryFormatValidatedSlotValue(
                                rawVal, slotClass, slotClass == CrystalSlotSafetyClass.Path ? 260 : 200,
                                host.WorkspaceRoot, host.ResolveWorkspacePath, out var formatted, out var slotErr))
                            {
                                failureCode = "authority_changed";
                                error = $"Step '{step.Id}' prior_result slot '{slotName}' failed safety validation: {slotErr}";
                                return false;
                            }
                            slotValues[slotName] = formatted;
                        }
                        else
                        {
                            failureCode = "binding_unavailable";
                            error = $"Step '{step.Id}' template slot '{slotName}' references unavailable prior_result.";
                            return false;
                        }
                    }

                    if (!CrystalTemplateEngine.TryExpandSinglePass(binding.Template!, slotValues, out var rendered, out var expandErr))
                    {
                        failureCode = "binding_unavailable";
                        error = $"Step '{step.Id}' template expansion failed: {expandErr}";
                        return false;
                    }

                    // Post-materialization Zero-Secret check (catches split-secret {{a}}{{b}} attacks!)
                    if (CrystalCodec.ContainsSecret(rendered))
                    {
                        failureCode = "secret_detected";
                        error = $"Step '{step.Id}' materialized template string contains a detected secret.";
                        isCallerError = allSlotsFromInput;
                        return false;
                    }

                    if (!CrystalJsonPointer.TrySet(ref working, binding.TargetPointer, JsonValue.Create(rendered)))
                    {
                        failureCode = "binding_unavailable";
                        error = $"Step '{step.Id}' targetPointer '{binding.TargetPointer}' could not be applied.";
                        return false;
                    }
                }
            }
        }

        if (working is not JsonObject resultObj)
        {
            failureCode = "binding_unavailable";
            error = $"Step '{step.Id}' materialized arguments must be a JSON object.";
            return false;
        }

        // Full post-materialization control-character and Zero-Secret scan over the materialized arguments object
        if (CrystalCodec.HasForbiddenControlCharsInNode(resultObj))
        {
            failureCode = "authority_changed";
            error = $"Step '{step.Id}' materialized arguments contain forbidden control characters.";
            return false;
        }

        if (CrystalCodec.ContainsSecretInJsonNode(resultObj, "arguments", out var secPath))
        {
            failureCode = "secret_detected";
            error = $"Step '{step.Id}' materialized arguments contain a detected secret at '{secPath}'.";
            isCallerError = !StepHasPriorResultBinding(step);
            return false;
        }

        materializedArgs = resultObj;
        return true;
    }

    private static bool EvaluateExpectations(
        CrystalStep step,
        CrystalToolExecutionResult result,
        JsonNode normalized,
        string scrubbedTail,
        out string? error)
    {
        error = null;
        var exp = step.Expectations;

        // Default exitCode == 0 for exec tools when expectations or exitCode is omitted (§4.4); fail closed on null exitCode.
        var expectedExitCode = exp?.ExitCode ?? (step.SideEffect == CrystalSideEffect.Exec ? 0 : (int?)null);
        if (expectedExitCode is { } expectedCode)
        {
            if (result.ExitCode != expectedCode)
            {
                error = $"Step '{step.Id}' expected exitCode {expectedCode} but got {(result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "null")}.";
                return false;
            }
        }

        if (exp is null) return true;

        if (exp.OutputContains is not null
            && !scrubbedTail.Contains(exp.OutputContains, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Step '{step.Id}' output tail did not contain required substring '{exp.OutputContains}'.";
            return false;
        }

        if (exp.OutputNotContains is not null
            && scrubbedTail.Contains(exp.OutputNotContains, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Step '{step.Id}' output tail contained forbidden substring '{exp.OutputNotContains}'.";
            return false;
        }

        if (exp.JsonPointerEquals is not null)
        {
            foreach (var kv in exp.JsonPointerEquals)
            {
                if (!CrystalJsonPointer.TryGet(normalized, kv.Key, out var actual))
                {
                    error = $"Step '{step.Id}' expected jsonPointer '{kv.Key}' to exist in normalized result.";
                    return false;
                }
                try
                {
                    if (!CrystalJcsCanonicalizer.CanonicalEquals(actual, kv.Value))
                    {
                        error = $"Step '{step.Id}' jsonPointer '{kv.Key}' did not equal expected value.";
                        return false;
                    }
                }
                catch (ArgumentException ex)
                {
                    error = $"Step '{step.Id}' jsonPointer '{kv.Key}' failed canonical comparison: {ex.Message}";
                    return false;
                }
            }
        }

        if (exp.JsonPointerExists is not null)
        {
            foreach (var ptr in exp.JsonPointerExists)
            {
                if (!CrystalJsonPointer.TryGet(normalized, ptr, out var actual) || actual is null)
                {
                    error = $"Step '{step.Id}' expected non-null value at jsonPointer '{ptr}'.";
                    return false;
                }
            }
        }

        return true;
    }

    private static async Task<(bool Passed, JsonObject? Baseline, string? FailureReason)> EvaluatePreconditionAsync(
        CrystalPrecondition pre,
        ICrystalHost host,
        CancellationToken ct)
    {
        switch (pre.Kind)
        {
            case CrystalPreconditionKind.FileExists:
                if (!CrystalCodec.TryValidateWorkspacePath(pre.Path!, 260, host.WorkspaceRoot, host.ResolveWorkspacePath, out var filePath, out var fErr)
                    || filePath is null || !File.Exists(filePath))
                {
                    return (false, null, fErr ?? $"Required file '{pre.Path}' does not exist inside workspace.");
                }
                var info = new FileInfo(filePath);
                if (pre.MinBytes is { } minBytes && info.Length < minBytes)
                {
                    return (false, null, $"File '{pre.Path}' has {info.Length} bytes, below required minBytes {minBytes}.");
                }
                string sha;
                await using (var fs = File.OpenRead(filePath))
                {
                    var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
                    sha = Convert.ToHexStringLower(hash);
                }
                if (pre.Sha256 is not null && !string.Equals(sha, pre.Sha256, StringComparison.Ordinal))
                {
                    return (false, null, $"File '{pre.Path}' sha256 '{sha}' does not match expected '{pre.Sha256}'.");
                }
                return (true, new JsonObject
                {
                    ["kind"] = "file_exists",
                    ["path"] = pre.Path,
                    ["sha256"] = sha,
                    ["bytes"] = info.Length,
                }, null);

            case CrystalPreconditionKind.DirExists:
                if (!CrystalCodec.TryValidateWorkspacePath(pre.Path!, 260, host.WorkspaceRoot, host.ResolveWorkspacePath, out var dirPath, out var dErr)
                    || dirPath is null || !Directory.Exists(dirPath))
                {
                    return (false, null, dErr ?? $"Required directory '{pre.Path}' does not exist inside workspace.");
                }
                return (true, new JsonObject
                {
                    ["kind"] = "dir_exists",
                    ["path"] = pre.Path,
                }, null);

            case CrystalPreconditionKind.EnvPresent:
                if (!host.IsEnvironmentVariablePresent(pre.Name!))
                    return (false, null, $"Required environment variable '{pre.Name}' is not present or empty.");
                return (true, new JsonObject
                {
                    ["kind"] = "env_present",
                    ["name"] = pre.Name,
                    ["present"] = true,
                }, null);

            case CrystalPreconditionKind.ToolAvailable:
                if (host.GetTool(pre.ToolId!) is null)
                    return (false, null, $"Required tool '{pre.ToolId}' is not available in host catalog.");
                return (true, new JsonObject
                {
                    ["kind"] = "tool_available",
                    ["toolId"] = pre.ToolId,
                }, null);

            case CrystalPreconditionKind.GitBranch:
                var branch = await host.GetGitBranchAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(branch) || !MatchesSimpleGlob(pre.Pattern!, branch))
                    return (false, null, $"Current git branch '{branch ?? "(none)"}' does not match pattern '{pre.Pattern}'.");
                return (true, new JsonObject
                {
                    ["kind"] = "git_branch",
                    ["branch"] = branch,
                }, null);

            default:
                return (false, null, $"Unsupported precondition kind '{pre.Kind}'.");
        }
    }

    private static bool TryComputeFingerprints(
        CrystalDocument document,
        string scopeId,
        ICrystalHost host,
        out string bindingFingerprint,
        out string toolFingerprint,
        out string? error)
    {
        bindingFingerprint = CrystalJcsCanonicalizer.ComputeBindingFingerprint(host.VerifierId, scopeId, document.Slug, document.Mode);
        toolFingerprint = string.Empty;
        error = null;

        var referencedTools = new List<CrystalToolDescriptor>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in document.Steps)
        {
            if (!seenIds.Add(step.ToolId)) continue;
            var desc = host.GetTool(step.ToolId);
            if (desc is null)
            {
                error = $"Referenced tool '{step.ToolId}' is not registered in the host catalog.";
                return false;
            }
            referencedTools.Add(desc);
        }

        toolFingerprint = CrystalJcsCanonicalizer.ComputeToolFingerprint(referencedTools);
        return true;
    }

    private static AgentProcedureVerification BuildVerificationReceipt(
        ExecutionState state,
        IReadOnlyList<CrystalStepOutcome> outcomes,
        ICrystalHost host)
    {
        var evidenceSummary = new JsonArray();
        foreach (var o in outcomes)
        {
            evidenceSummary.Add(new JsonObject
            {
                ["stepId"] = o.StepId,
                ["wasDispatched"] = o.WasDispatched,
                ["passed"] = o.Passed,
                ["exitCode"] = o.ExitCode,
            });
        }

        return new AgentProcedureVerification(
            VerifierId: host.VerifierId,
            EvidenceHash: CrystalJcsCanonicalizer.Sha256HexLower(evidenceSummary),
            VerifiedAt: DateTimeOffset.UtcNow)
        {
            PreconditionsFingerprint = CrystalJcsCanonicalizer.ComputePreconditionsFingerprint(state.EvaluatedBaselines),
            SafetyFingerprint = CrystalJcsCanonicalizer.ComputeSafetyFingerprint(
                state.EffectiveAllowedSideEffects,
                state.Document.Safety?.RequireConfirmation ?? false,
                host.PolicyVersion),
        };
    }

    private static string RenderSummary(CrystalDocument document, JsonObject resolvedInputs)
    {
        if (document.Output is null)
            return $"Completed {document.Slug} ({document.Steps.Count} step(s)).";

        var slotValues = new Dictionary<string, string>(StringComparer.Ordinal);
        if (document.Parameters is not null)
        {
            foreach (var kv in document.Parameters)
            {
                if (!resolvedInputs.TryGetPropertyValue(kv.Key, out var node) || node is null) continue;
                if (CrystalCodec.TryGetString(node, out var s)) slotValues[kv.Key] = s;
                else if (CrystalCodec.TryGetInt64(node, out var l)) slotValues[kv.Key] = l.ToString(CultureInfo.InvariantCulture);
                else if (CrystalCodec.TryGetBoolean(node, out var b)) slotValues[kv.Key] = b ? "true" : "false";
                else slotValues[kv.Key] = CrystalJcsCanonicalizer.Serialize(node);
            }
        }

        if (!CrystalTemplateEngine.TryExpandSinglePass(document.Output.SummaryTemplate, slotValues, out var rendered, out _))
            return $"Completed {document.Slug} ({document.Steps.Count} step(s)).";

        return CrystalResultNormalizer.ScrubOutputTail(rendered);
    }

    private static CrystalRepairPacket BuildRepairPacket(
        CrystalDocument document,
        Guid? failedRevisionId,
        string failureCode,
        int? failedStepIndex,
        string? failedStepId,
        IReadOnlyList<CrystalStepOutcome> outcomes)
        => new(
            Slug: document.Slug,
            Name: document.Name,
            Description: document.Description,
            FailedRevisionId: failedRevisionId,
            FailureCode: failureCode,
            FailedStepIndex: failedStepIndex,
            FailedStepId: failedStepId,
            ObservedOutcomes: outcomes,
            PreviousDefinition: document);

    private static bool TryGetUnresolvedBarrier(AgentProcedureHistory? history, out string? barrierCode)
    {
        barrierCode = null;
        if (history is { ActiveRevisionId: null }
            && history.Revisions.LastOrDefault() is { State: AgentProcedureRevisionState.Rejected, FailureCode: "outcome_uncertain" or "effect_checkpoint_required" } blocked)
        {
            barrierCode = blocked.FailureCode;
            return true;
        }
        return false;
    }

    private static (CrystalDocument? Document, Guid? RevisionId) TryLoadLatestVerifiedDocument(AgentProcedureHistory? history)
    {
        if (history is null) return (null, null);

        // Follow the barrier/checkpoint's ParentRevisionId first so an unverified Candidate import never masks the real failing revision.
        var tail = history.Revisions.LastOrDefault();
        if (tail?.ParentRevisionId is { } parentId)
        {
            var parent = history.Revisions.SingleOrDefault(r => r.Id == parentId);
            if (parent is { State: not AgentProcedureRevisionState.Candidate, Verification: not null, CrystalDefinitionJson: not null }
                && !string.Equals(parent.FailureCode, "unverified", StringComparison.Ordinal)
                && CrystalCodec.TryParse(parent.CrystalDefinitionJson, out var parentDoc, out _))
            {
                return (parentDoc, parent.Id);
            }
        }

        for (var i = history.Revisions.Count - 1; i >= 0; i--)
        {
            var rev = history.Revisions[i];
            if (rev.State == AgentProcedureRevisionState.Candidate
                || rev.Verification is null
                || string.Equals(rev.FailureCode, "unverified", StringComparison.Ordinal)
                || rev.CrystalDefinitionJson is null)
            {
                continue;
            }
            if (CrystalCodec.TryParse(rev.CrystalDefinitionJson, out var doc, out _))
                return (doc, rev.Id);
        }
        return (null, null);
    }

    private static bool StepHasPriorResultBinding(CrystalStep step)
    {
        if (step.Bindings is null) return false;
        foreach (var b in step.Bindings)
        {
            if (b.Kind == CrystalBindingKind.Direct && b.Source == CrystalValueSource.PriorResult)
                return true;
            if (b.Kind == CrystalBindingKind.Template && b.Slots is not null
                && b.Slots.Values.Any(s => s.Source == CrystalValueSource.PriorResult))
                return true;
        }
        return false;
    }

    private static CrystalSlotSafetyClass ParamTypeToSlotClass(CrystalParamType type) => type switch
    {
        CrystalParamType.Path => CrystalSlotSafetyClass.Path,
        CrystalParamType.Integer => CrystalSlotSafetyClass.Integer,
        CrystalParamType.Boolean => CrystalSlotSafetyClass.Boolean,
        _ => CrystalSlotSafetyClass.StrictToken,
    };

    private static string ExtractOutputTextForTail(CrystalToolExecutionResult result, JsonNode normalized)
    {
        if (!string.IsNullOrEmpty(result.RawText))
            return result.RawText;
        if (normalized is JsonObject obj && obj.TryGetPropertyValue("text", out var textNode)
            && CrystalCodec.TryGetString(textNode, out var text))
            return text;
        return normalized.ToJsonString();
    }

    private static IReadOnlyList<AgentProcedureStep> ProjectSteps(CrystalDocument doc)
    {
        var list = new List<AgentProcedureStep>(doc.Steps.Count);
        foreach (var step in doc.Steps)
        {
            var bindings = new List<AgentProcedureBinding>();
            if (step.Bindings is not null)
            {
                foreach (var b in step.Bindings)
                {
                    if (b.Kind == CrystalBindingKind.Direct)
                    {
                        bindings.Add(new AgentProcedureBinding(
                            b.TargetPointer,
                            b.Source == CrystalValueSource.PriorResult
                                ? AgentProcedureValueSource.PriorResult
                                : AgentProcedureValueSource.Input,
                            b.SourcePointer!,
                            b.StepIndex));
                    }
                }
            }
            list.Add(new AgentProcedureStep(step.ToolId, step.Arguments.DeepClone().AsObject(), bindings));
        }
        return list;
    }

    /// <summary>Linear-time wildcard glob matcher (<c>*</c> = 0+ chars, <c>?</c> = 1 char).</summary>
    internal static bool MatchesSimpleGlob(string pattern, string text)
    {
        int p = 0, t = 0, starIdx = -1, matchIdx = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[t]))
            {
                p++;
                t++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                starIdx = p;
                matchIdx = t;
                p++;
            }
            else if (starIdx != -1)
            {
                p = starIdx + 1;
                matchIdx++;
                t = matchIdx;
            }
            else
            {
                return false;
            }
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}
