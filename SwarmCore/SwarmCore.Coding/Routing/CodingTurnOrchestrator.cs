using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Tools;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCore.Coding.Routing;

/// <summary>
/// Runs one user request on a pinned lane and hands the remaining work to the
/// next lane when the first declines, stalls, or its route is unavailable. Each
/// hand-off is a continuation turn in the same conversation, so the next model sees
/// the earlier transcript and tool receipts and does not repeat completed work.
/// <para>
/// Host-neutral: lanes come from the host's <see cref="ICodingLaneSource"/>, the repository
/// from the request or the host's <see cref="ICodingWorkspaceResolver"/>, and authority from
/// <see cref="CodingTurnRequest.CommunicationScope"/>. Both seams are resolved inside a scope,
/// so a host may register them scoped. One instance serves any number of conversations and
/// repositories.
/// </para>
/// </summary>
public sealed partial class CodingTurnOrchestrator(
    IServiceScopeFactory scopes,
    IOptions<CodingOptions> codingOptions,
    ILogger<CodingTurnOrchestrator> logger,
    LaneHealthTracker? health = null,
    ActiveCodingWorkspaces? activeWorkspaces = null,
    Prompting.CodingCredentialIntakeContext? credentialIntake = null,
    Permissions.ActiveCodingPermissions? activePermissions = null,
    Context.CodingContextTurnOverrides? contextTurnOverrides = null,
    Context.CodingWorkingSetStore? workingSetStore = null,
    Procedures.CrystalTraceObserver? crystalTraceObserver = null) : ICodingTurnOrchestrator
{
    private static readonly HashSet<string> FileEditingToolIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "fs.write_file", "code.edit_file", Tools.NotebookEditTool.ToolId,
        "Edit", "Write", "MultiEdit", "NotebookEdit", "write_file", "replace",
        "write_to_file", "replace_file_content", "multi_replace_file_content", "sed_file",
        "edit_file", "create_file", "apply_patch", "str_replace", "search_replace", "delete_file", "remove_file",
        Native.NativeToolSideEffects.ClaudeBridgePrefix + Native.NativeToolSideEffects.BridgeNotebookEdit,
        Native.NativeToolSideEffects.DirectBridgePrefix + Native.NativeToolSideEffects.BridgeNotebookEdit,
        Native.NativeToolSideEffects.BridgeNotebookEdit,
        Native.CodexNativeLaneRunner.FileChangeToolName,
    };

    /// <summary>Tools whose successful dispatch can change the workspace (engine and native agent names).</summary>
    public static readonly HashSet<string> MutatingToolIds = new(FileEditingToolIds, StringComparer.OrdinalIgnoreCase)
    {
        "git.commit", "shell.exec", "Bash", "PowerShell", "run_shell_command", "run_command",
        "run_terminal_cmd", "shell", "execute_command",
        Native.CodexNativeLaneRunner.CommandToolName,
    };

    /// <summary>Text the next lane reads in place of a previous lane's refusal.</summary>
    public const string NeutralStopNote =
        "[A previous attempt stopped here without finishing the request. Tool receipts above show any work it completed.]";

    /// <summary>Why a native lane is not used for a turn the host did not grant user-initiated authority.</summary>
    public const string NativeLaneNeedsUserAuthority =
        "native lanes bypass approval prompts (their agent runs its own tools without the host's permission broker), so they only run for a user-initiated request";

    /// <summary>Why a native lane is not used for an unattended turn or a request the host does not admit native lanes for.</summary>
    public const string NativeLaneNotAdmitted =
        "native lanes run only on a person's own direct request in a profile that admits them; this turn continues on a non-native lane";

    /// <summary>Why a native lane is skipped when its CLI cannot be held to the request's workspace containment.</summary>
    public const string NativeLaneCannotBeConfined =
        "this native agent cannot be confined to the workspace on this machine, so the request continues on another lane";

    /// <summary>Name of the lane built from <see cref="CodingTurnRequest.RouteProvider"/>/<see cref="CodingTurnRequest.RouteModel"/>.</summary>
    public const string SelectedRouteLane = "selected";

    /// <summary>Shown when a hand-off lands on an abliterated or uncensored model. Not included in that model's prompt.</summary>
    public const string ReducedRefusalApprovalNotice =
        "Reduced-refusal fallback (an abliterated or uncensored publisher label, not an independent review of the weights). Shell commands and other risky actions now ask for approval. Deny rules still block a tool. An allow rule you already saved can still skip a prompt.";

    /// <summary>Why a native lane is not used as a reduced-refusal fallback.</summary>
    public const string ReducedRefusalNativeLaneBlock =
        "a reduced-refusal fallback has to run on host tools so shell commands can ask for approval; native lanes run their own tools without those prompts";

    private readonly LaneHealthTracker _health = health ?? new LaneHealthTracker();
    private readonly ActiveCodingWorkspaces _active = activeWorkspaces ?? new ActiveCodingWorkspaces();
    private readonly Permissions.ActiveCodingPermissions _permissions = activePermissions ?? new Permissions.ActiveCodingPermissions();
    private readonly Context.CodingContextTurnOverrides _contextOverrides = contextTurnOverrides ?? new Context.CodingContextTurnOverrides();

    public IReadOnlyList<CodingLane> Lanes => CurrentLanes().Lanes;

    public CodingLane? ResolveLane(string? name) => CurrentLanes().Resolve(name);

    private CodingLaneSet CurrentLanes()
    {
        using var scope = scopes.CreateScope();
        return scope.ServiceProvider.GetService<ICodingLaneSource>()?.GetLanes() ?? CodingLaneSet.Empty;
    }

    private async IAsyncEnumerable<TurnEvent> RunCoreAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var coding = codingOptions.Value;
        var startTurnId = NewId();

        CodingLaneSet options;
        if (request.ReadOnlyInspection && (!request.PlanMode || !request.ReviewOnly))
        {
            yield return new TurnErrored(startTurnId, "Read-only inspection requires the host's plan and review fences.");
            yield break;
        }
        CodingWorkspace? workspace;
        AgentConversationExecutionGate executions;
        var containment = request.NativeContainment
            ?? (string.Equals(coding.NativeAgents.CodexSandbox, "workspace-write", StringComparison.OrdinalIgnoreCase)
                ? NativeLaneContainment.WorkspaceConfined : coding.NativeAgents.DefaultContainment);
        var unconfinable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var canPlan = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var canInspect = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var requestScope = scopes.CreateScope())
        {
            var source = requestScope.ServiceProvider.GetService<ICodingLaneSource>();
            options = source is null ? CodingLaneSet.Empty : await source.GetLanesAsync(request.ModelPolicyTask, ct).ConfigureAwait(false);
            // A native agent whose CLI cannot be held to the requested containment is never used for it.
            var nativeRunners = requestScope.ServiceProvider.GetServices<INativeLaneRunner>().ToList();
            var nativeCandidates = options.Lanes.Where(l => l.IsNative).ToList();
            if (!string.IsNullOrWhiteSpace(request.RouteProvider) && !string.IsNullOrWhiteSpace(request.RouteModel) && string.IsNullOrWhiteSpace(request.LaneName))
                nativeCandidates.Add(new(SelectedRouteLane, request.RouteProvider.Trim(), request.RouteModel.Trim()));
            foreach (var native in nativeCandidates)
                if (nativeRunners.Any(r => r.Supports(native) && r.SupportsReadOnlyInspection)) canInspect.Add(native.Name);
            foreach (var native in nativeCandidates)
                if (!nativeRunners.Any(r => r.Supports(native) && r.SupportsContainment(containment)))
                    unconfinable.Add(native.Name);
            // Plan mode is host state: only a native agent with a verified read-only plan mode runs a plan turn.
            foreach (var native in nativeCandidates)
                if (nativeRunners.Any(r => r.Supports(native) && r.SupportsPlanMode))
                    canPlan.Add(native.Name);
            // The host's shared conversation ownership (the same gate AgentTurnRunner takes for engine turns).
            executions = requestScope.ServiceProvider.GetService<AgentConversationExecutionGate>() ?? AgentConversationExecutionGate.Shared;
            workspace = request.Workspace;
            if (workspace is null && requestScope.ServiceProvider.GetService<ICodingWorkspaceResolver>() is { } resolver)
                workspace = await resolver.ResolveAsync(request.ConversationId, ct).ConfigureAwait(false);
        }

        if (workspace is null || string.IsNullOrWhiteSpace(workspace.RepositoryRoot))
        {
            yield return new TurnErrored(startTurnId, "No repository is selected for this coding conversation. Choose a workspace and retry.");
            yield break;
        }
        var root = workspace.FullRoot;
        if (!Directory.Exists(root))
        {
            yield return new TurnErrored(startTurnId, $"The coding workspace '{root}' does not exist.");
            yield break;
        }
        Func<CancellationToken, Task<string?>>? checkWorkspace = request.Permissions is { WorkspaceIdentity: not null } permissions
            ? token => permissions.CheckWorkspaceAdmissionAsync(root, token) : null;
        if (request.CheckContextCheckoutAsync is { } checkContext)
        {
            var checkPermissions = checkWorkspace;
            checkWorkspace = async token => await checkContext(token).ConfigureAwait(false)
                ?? (checkPermissions is null ? null : await checkPermissions(token).ConfigureAwait(false));
        }
        if (checkWorkspace is not null && await checkWorkspace(ct).ConfigureAwait(false) is { } initialWorkspaceHold)
        {
            yield return new TurnErrored(startTurnId, initialWorkspaceHold);
            yield break;
        }
        workspace = workspace with { RepositoryRoot = root };
        using var activeWorkspace = _active.Enter(request.ConversationId, workspace, request.PlanMode, Agents.CodingAgentTools.Patterns(request.Metadata), request.UnattendedAgentTurn, request.GoalId, request.GoalMessageLeaseToken, request.Permissions);
        using var activeContextOverride = request.ContextEngineEnabledOverride is not null || request.SuppressSavedChatContext
            || request.LocalInferenceOnly || request.SuppliedContext.Count > 0
            ? _contextOverrides.Enter(request.ConversationId, request.ContextEngineEnabledOverride,
                request.SuppressSavedChatContext || request.LocalInferenceOnly, request.SuppliedContext) : null;

        // Authority is the host's decision; the harness only narrows it (native lanes bypass the broker):
        // never for a turn nobody is attending, never when the host does not admit them for this request.
        var scopeAuthority = request.CommunicationScope ?? AgentCommunicationScope.None;
        var nativeAllowed = CodingLaneRequestFactory.AllowsNativeScope(request);
        var toolsWithheld = request.HostToolsWithheld || (request.AuthenticatedOriginalUserMessage is { } original
            ? UserToolUseRestriction.WithholdsAuthenticatedOriginal(original)
            : UserToolUseRestriction.WithholdsAllTools(request.UserMessage, scopeAuthority.UserInitiated));
        var nativeDenial = scopeAuthority.UserInitiated
            ? request.RequireSelectedRoute ? "the host does not admit native execution for this inspection; the selected route is retained without substitution" : NativeLaneNotAdmitted
            : NativeLaneNeedsUserAuthority;
        // The request's permission policy holds for the turn's tools; native lanes cannot be held to one that asks or refuses.
        var baselinePolicy = request.Permissions;
        using var activePermissions = baselinePolicy is { } policy ? _permissions.Enter(request.ConversationId, policy) : null;
        // A hand-off onto a reduced-refusal model installs this when the turn had no policy. Disposed with the turn.
        IDisposable? reducedRefusalLease = null;
        using var releaseReducedRefusalLease = new DisposeCallback(() => reducedRefusalLease?.Dispose());
        var permissionBlock = baselinePolicy?.NativeLaneBlock;

        void ApplyReducedRefusalFloor(bool reduced)
        {
            if (!reduced)
            {
                if (baselinePolicy is not null) _permissions.Replace(request.ConversationId, baselinePolicy);
                if (reducedRefusalLease is not null)
                {
                    reducedRefusalLease.Dispose();
                    reducedRefusalLease = null;
                }
                return;
            }
            var floor = (baselinePolicy ?? Permissions.CodingPermissionPolicy.AutoNoRules).WithRiskyCommandFloor();
            if (baselinePolicy is not null) _permissions.Replace(request.ConversationId, floor);
            else reducedRefusalLease ??= _permissions.Enter(request.ConversationId, floor);
        }
        if (nativeAllowed && permissionBlock is not null) nativeDenial = permissionBlock;
        var turnArtifacts = options.Lanes.Select(l => l.ArtifactBinding).OfType<OllamaArtifactBinding>().Distinct().ToArray();
        var switchLanes = new Dictionary<string, CodingLane>(StringComparer.Ordinal);
        LocalInferenceRoute? VerifiedRoute(CodingLane candidate) => candidate.IsNative ? null
            : candidate.LocalInferenceRoute?.Matches(candidate.Provider, candidate.Model) == true ? candidate.LocalInferenceRoute
            : options.Lanes.Select(l => l.LocalInferenceRoute).FirstOrDefault(proof => proof?.Matches(candidate.Provider, candidate.Model) == true);
        string? LaneBlock(CodingLane candidate) => request.LocalInferenceOnly && VerifiedRoute(candidate) is null
            ? LocalInferenceTaskScope.HoldReason : !candidate.IsNative ? null
            : toolsWithheld ? "the authenticated request withholds all tools; native file and command tools are not admitted"
            : !nativeAllowed ? nativeDenial
            : permissionBlock is not null ? permissionBlock
            : unconfinable.Contains(candidate.Name) && containment != NativeLaneContainment.Bypass ? NativeLaneCannotBeConfined
            : request.ReadOnlyInspection && !canInspect.Contains(candidate.Name) ? "this native agent has no verified read-only supplied-context inspection mode"
            : request.PlanMode && !request.ReadOnlyInspection && !canPlan.Contains(candidate.Name) ? Planning.CodingPlanMode.NativeLaneCannotPlan
            : null;
        if (!string.IsNullOrWhiteSpace(request.RouteProvider) && !string.IsNullOrWhiteSpace(request.RouteModel)
            && string.IsNullOrWhiteSpace(request.LaneName))
        {
            var selected = new CodingLane(SelectedRouteLane, request.RouteProvider.Trim(), request.RouteModel.Trim())
            {
                Description = "The model chosen for this conversation",
                Priority = int.MinValue,
                HealthKey = "selected:" + request.ConversationId + ":" + request.RouteProvider.Trim() + "/" + request.RouteModel.Trim(),
            };
            options = options with { Lanes = [selected, .. options.Lanes.Where(l => !string.Equals(l.Name, SelectedRouteLane, StringComparison.OrdinalIgnoreCase))] };
        }
        var profileId = request.ProfileId ?? coding.ProfileId;
        var responseMemoryContext = new CodingFallbackContext(profileId.ToString("N"),
            ModelResponseLearning.Fingerprint(request.AuthenticatedOriginalUserMessage ?? request.UserMessage),
            request.RememberModelResponses && coding.FallbackDiscovery.RememberResponses
                && (!request.IsContinuation || request.AuthenticatedOriginalUserMessage is not null));
        var intake = request.CredentialIntake;
        if (intake is not null && (!intake.Matches(request.ConversationId, profileId, intake.ObjectiveId)
            || request.Metadata?.GetValueOrDefault("continualObjectiveId") != intake.ObjectiveId.ToString("D"))) intake = null;
        using var intakeScope = credentialIntake?.Enter(intake);
        var acceptanceCommands = workspace.AcceptanceChecks ?? coding.Acceptance.Commands;
        var requestedLane = !string.IsNullOrWhiteSpace(request.LaneName) ? request.LaneName
            : options.Find(SelectedRouteLane) is not null && !string.IsNullOrWhiteSpace(request.RouteProvider) ? SelectedRouteLane
            : workspace.LaneName;
        if ((request.RequireSelectedRoute || request.SelectionEdit is not null) && string.IsNullOrWhiteSpace(requestedLane)) requestedLane = options.Resolve(null)?.Name;
        var limits = request.ExecutionLimits ?? coding.ExecutionLimits;
        using var requestBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (limits.Timeout > TimeSpan.Zero && limits.Timeout != Timeout.InfiniteTimeSpan)
            requestBudget.CancelAfter(limits.Timeout);
        var requestStarted = System.Diagnostics.Stopwatch.StartNew();
        var completedTools = 0;
        long? reportedTokens = null;
        long? tokensForLimit = null;
        var repairAttempts = 0;
        var workspaceRepairAttempts = 0;
        var savedFileEdit = false;
        var attempt = 1;
        var switchHistory = request.RouteSwitch is null ? null : new RouteSwitchHistory();
        if (switchHistory is not null)
        {
            using var scope = scopes.CreateScope();
            try { await switchHistory.CaptureAsync(scope.ServiceProvider.GetService<SwarmCore.Agent.ToolUseEngine.IAgentSessionStore>(), request.ConversationId, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { logger.LogDebug(ex, "The transcript baseline is unavailable for manual cross-attempt switching."); }
        }
        async Task<AgentRouteAdmission> AdmitSwitchAsync(RouteSwitchReceipt target, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!scopeAuthority.UserInitiated || request.RequireSelectedRoute || request.ReadOnlyInspection || request.UnattendedAgentTurn || request.Assistance.Enabled)
                return new(Hold: "This turn requires its host-selected route.");
            using var scope = scopes.CreateScope();
            if (!switchLanes.TryGetValue(target.RequestId, out var configured))
            {
                if (scope.ServiceProvider.GetService<ICodingLaneSource>() is ICodingArtifactSwitchSource source)
                    configured = await source.GetExplicitArtifactLaneAsync(request.ConversationId, target.LaneName, target.Provider, target.Model, token).ConfigureAwait(false);
                configured ??= options.Find(target.LaneName);
                if (configured is not null) switchLanes.Add(target.RequestId, configured);
            }
            if (configured is null || !string.Equals(configured.Provider, target.Provider, StringComparison.OrdinalIgnoreCase))
                return new(Hold: "The selected provider and lane are no longer available.");
            var exact = configured with { Model = target.Model };
            if (LaneBlock(exact) is { } reason) return new(Hold: reason);
            if (scope.ServiceProvider.GetService<ITaskInferenceDestinationPolicy>() is { } policy
                && await policy.RequiresLocalInferenceAsync(request.ModelPolicyTask, token).ConfigureAwait(false) && !request.LocalInferenceOnly)
                return new(Hold: "The task now requires local inference. Resume under its saved restriction.");
            var capped = await SwarmCore.Abstractions.Budgets.TaskModelBudgetScope.IsCappedAsync(token).ConfigureAwait(false);
            if (capped && exact.IsNative) return new(Hold: "Native model charges have no enforceable provider USD ceiling.");
            return new(request.LocalInferenceOnly || capped ? VerifiedRoute(exact) : null, WaitForLaneBoundary: exact.IsNative);
        }

        // An explicitly named lane is honoured (even while cooling down) unless it is a native lane the
        // host's authority does not allow; then it is skipped visibly and the default pick takes over.
        CodingLane? lane = null;
        var namedLaneUsable = false;
        // Why the requested (else the first) lane was skipped, for the message when no lane is left.
        string? blockReason = null;
        if (!string.IsNullOrWhiteSpace(requestedLane))
        {
            lane = options.Resolve(requestedLane);
            if (request.LocalInferenceOnly && lane is not null && !string.IsNullOrWhiteSpace(request.ModelOverride))
                lane = lane with { Model = request.ModelOverride.Trim() };
            if (lane is not null && LaneBlock(lane) is { } blockedNamed)
            {
                yield return new CodingLaneSkipped(startTurnId, lane, blockedNamed);
                blockReason = blockedNamed;
                lane = null;
            }
            else namedLaneUsable = true;
        }
        if (!namedLaneUsable && !request.SelectionPinned && !request.RequireSelectedRoute && request.SelectionEdit is null)
        {
            var skippedNamed = !string.IsNullOrWhiteSpace(requestedLane);
            lane = null;
            foreach (var candidate in DefaultOrder(options))
            {
                if (LaneBlock(candidate) is { } blockedDefault)
                {
                    if (!(skippedNamed && string.Equals(candidate.Name, requestedLane, StringComparison.OrdinalIgnoreCase)))
                        yield return new CodingLaneSkipped(startTurnId, candidate, blockedDefault);
                    blockReason ??= blockedDefault;
                    continue;
                }
                if (_health.IsUnavailable(candidate.HealthKeyOrName, out var why, options.HealthScope))
                {
                    yield return new CodingLaneSkipped(startTurnId, candidate, why);
                    continue;
                }
                lane = candidate;
                break;
            }
            // Every eligible lane is cooling down: try the first eligible one anyway rather than refuse to work.
            lane ??= DefaultOrder(options).FirstOrDefault(l => LaneBlock(l) is null);
        }

        if (lane is null)
        {
            if (request.LocalInferenceOnly && (blockReason == LocalInferenceTaskScope.HoldReason || options.Lanes.Count == 0))
            {
                yield return new CodingLanesExhausted(startTurnId, LocalInferenceTaskScope.HoldReason)
                    { HeldForInferenceDestination = true, ReassessModel = false };
                yield break;
            }
            yield return new CodingLanesExhausted(startTurnId, namedLaneUsable || (!string.IsNullOrWhiteSpace(requestedLane) && options.Find(requestedLane) is null)
                ? $"Unknown lane '{requestedLane}'."
                : options.Lanes.Count == 0 ? "No coding lanes are configured."
                : $"No coding lane is available for this request: {blockReason ?? nativeDenial}.");
            yield break;
        }

        // A model chosen for a lane that was skipped does not carry over to the fallback lane.
        if (!string.IsNullOrWhiteSpace(request.ModelOverride) && (namedLaneUsable || string.IsNullOrWhiteSpace(requestedLane)))
            lane = lane with { Model = request.ModelOverride.Trim() };

        string? Unavailable(CodingLane candidate) => LaneBlock(candidate) ??
            (_health.IsUnavailable(candidate.HealthKeyOrName, out var why, options.HealthScope) ? why : null);

        var handOff = CodingRoutingPolicy.CanHandOff(request, options.HandOffOnRefusal);
        var tried = new List<CodingLane> { lane };
        var message = request.PlanMode && !request.ReviewOnly ? Planning.CodingPlanMode.FrameRequest(request.UserMessage) : request.UserMessage;
        var fallbackCatalogLoaded = false;
        var continuation = request.IsContinuation;
        NativeCommitScope? finishingCommit = null;
        Func<CodingLane, string>? formatContinuation = null;

        while (true)
        {
            if (ct.IsCancellationRequested) yield break;
            var orchestratorTurnId = NewId();
            RouteSwitchReceipt? betweenAttempts = null;
            if (attempt > 1 && request.RouteSwitch is { } manual && manual.Pending is { } selected)
            {
                var admission = finishingCommit is not null
                    ? new AgentRouteAdmission(Hold: "The previous attempt has a restricted or unresolved tool action to reconcile.")
                    : await AdmitSwitchAsync(selected, requestBudget.Token).ConfigureAwait(false);
                if (admission.Hold is null && switchHistory is not null)
                {
                    using var receiptScope = scopes.CreateScope();
                    var store = receiptScope.ServiceProvider.GetService<SwarmCore.Agent.ToolUseEngine.IAgentSessionStore>();
                    if (!await switchHistory.ConfirmAsync(store, request.ConversationId, admission.WaitForLaneBoundary ? coding.MaxNativeHandoffCharacters : null, requestBudget.Token).ConfigureAwait(false))
                        admission = new(Hold: "The shared transcript does not confirm every completed tool action.");
                }
                if (admission.Hold is { } held)
                {
                    if (await manual.ChangeAsync(selected.RequestId, RouteSwitchStatus.Queued, RouteSwitchStatus.Held, held).ConfigureAwait(false))
                    {
                        yield return new TurnErrored(orchestratorTurnId, held) { ErrorKind = TurnErrorKind.RecoveryUnavailable };
                        yield break;
                    }
                }
                else if (await manual.ChangeAsync(selected.RequestId, RouteSwitchStatus.Queued, RouteSwitchStatus.Applying).ConfigureAwait(false))
                {
                    lane = switchLanes[selected.RequestId] with { Model = selected.Model, LocalInferenceRoute = admission.Proof };
                    if (formatContinuation is not null) message = formatContinuation(lane);
                    tried.Add(lane);
                    betweenAttempts = selected;
                }
            }
            if (request.LocalInferenceOnly)
            {
                if (VerifiedRoute(lane) is not { } proof)
                {
                    yield return new CodingLanesExhausted(orchestratorTurnId, LocalInferenceTaskScope.HoldReason)
                        { HeldForInferenceDestination = true, ReassessModel = false };
                    yield break;
                }
                lane = lane with { LocalInferenceRoute = proof };
            }
            formatContinuation = null;
            var unconfirmedSwitch = betweenAttempts;
            // The previous-worker check runs under the conversation's execution ownership: otherwise a second message
            // sent while a native attempt is running sees that attempt's live worker and is rejected instead of
            // waiting its turn. A native attempt checks once it owns the conversation (below); an engine lane's runner
            // takes ownership itself, so the check runs here under a brief acquisition.
            if (!lane.IsNative)
            {
                bool? stopped = null;
                var probe = await TryAcquireOwnershipAsync(executions, request.ConversationId, requestBudget.Token).ConfigureAwait(false);
                if (probe is not null)
                {
                    try { stopped = await Native.NativeLaneSupport.EnsurePreviousWorkerStoppedAsync(root, request.ConversationId, logger, requestBudget.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (requestBudget.IsCancellationRequested) { }
                    finally { await probe.DisposeAsync().ConfigureAwait(false); }
                }
                if (stopped is null)
                {
                    if (!ct.IsCancellationRequested)
                        yield return new CodingTurnLimitReached(orchestratorTurnId, "The configured job deadline was reached.");
                    yield break;
                }
                if (stopped == false)
                {
                    yield return new TurnErrored(orchestratorTurnId, PreviousWorkerNotStopped);
                    yield break;
                }
            }
            yield return new CodingLaneSelected(orchestratorTurnId, lane, attempt) { AwaitingSwitchConfirmation = betweenAttempts is not null };
            if (request.SelectionEdit is { } edit)
            {
                var outputLimit = limits.MaxCumulativeTokens > 0 ? (int)Math.Min(4096L, limits.MaxCumulativeTokens - (tokensForLimit ?? 0)) : 4096;
                CodingSelectionEditResult proposal;
                using (OllamaArtifactSnapshot.Enter(turnArtifacts))
                    proposal = await RequestSelectionEditAsync(orchestratorTurnId, request, edit, lane, VerifiedRoute(lane), outputLimit, requestBudget.Token).ConfigureAwait(false);
                if (proposal.Usage is { } usage)
                {
                    tokensForLimit = (tokensForLimit ?? 0) + Math.Max(0, (long)usage.InputTokens) + Math.Max(0, (long)usage.OutputTokens);
                    yield return new TurnUsageReported(orchestratorTurnId, lane.Provider, proposal.ReportedModel ?? "", usage.InputTokens, usage.OutputTokens, usage.CachedInputTokens)
                        { Estimated = usage.Estimated };
                }
                if (limits.MaxCumulativeTokens > 0 && tokensForLimit >= limits.MaxCumulativeTokens)
                {
                    yield return new CodingSelectionEditResult(orchestratorTurnId, "The configured token budget was reached.", ReportedModel: proposal.ReportedModel);
                    yield break;
                }
                ct.ThrowIfCancellationRequested();
                yield return proposal;
                if (!proposal.Refused || !handOff || request.StopOnRefusal || attempt >= Math.Min(2, options.MaxLanesPerRequest)) yield break;
                var fallback = CodingRoutingPolicy.HandOffCandidates(options.Lanes, tried, LaneOutcomeKind.Refused)
                    .FirstOrDefault(candidate => candidate.PreferOnDecline && !candidate.IsNative && Unavailable(candidate) is null);
                if (fallback is null) yield break;
                yield return new CodingLaneHandOff(orchestratorTurnId, lane, fallback, "The selected route declined the edit.")
                    { Outcome = LaneOutcomeKind.Refused };
                ApplyReducedRefusalFloor(fallback.ReducedRefusal);
                if (fallback.ReducedRefusal)
                    yield return new CodingLaneNotice(orchestratorTurnId, fallback.Name, ReducedRefusalApprovalNotice);
                lane = fallback;
                tried.Add(lane);
                attempt++;
                continue;
            }
            if (betweenAttempts is { } startingTarget && (await AdmitSwitchAsync(startingTarget, requestBudget.Token).ConfigureAwait(false)).Hold is { } setupHold)
            {
                await request.RouteSwitch!.ChangeAsync(startingTarget.RequestId, RouteSwitchStatus.Applying, RouteSwitchStatus.Held, setupHold).ConfigureAwait(false);
                yield return new TurnErrored(orchestratorTurnId, setupHold) { ErrorKind = TurnErrorKind.RecoveryUnavailable };
                yield break;
            }

            string? finalText = null;
            string? resolvedModel = null;
            var answerCompleted = false;
            string? error = null;
            LlmFailureCategory? category = null;
            DeclineSignal? decline = null;
            var pendingDeclines = new Dictionary<(string Turn, string Call), ToolCallStarted>();
            var pendingToolInputs = new Dictionary<(string Turn, string Call), JsonObject?>();
            var observedCrystalCalls = crystalTraceObserver is not null ? new List<Procedures.CrystalObservedToolCall>() : null;
            var hostRecoveryRequired = false;
            var userDeniedTool = false;
            var toolPolicyRefused = false;
            var mutated = false;
            var nativeCommandCompleted = false;
            var codexBridgeFileChanges = new HashSet<string>(StringComparer.Ordinal);
            var cancelled = false;
            var stuck = false;
            var blockedCalls = 0;
            var completionFailed = false;
            var inspectionProgress = new CodingInspectionProgress(request.RequireWorkspaceChange && !request.PlanMode
                ? coding.NoProgressReadLimit : 0);
            string? limitReason = null;
            NativeCommitSnapshot? nativeCommitSnapshot = null;
            TurnCompleted? deferredNativeAnswer = null;
            var confinedClaude = lane.Provider.Equals(Native.ClaudeCodeNativeLaneRunner.ProviderId, StringComparison.OrdinalIgnoreCase)
                                 && containment == NativeLaneContainment.WorkspaceConfined;

            using (var scope = scopes.CreateScope())
            using (var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(requestBudget.Token))
            {
                var attemptCt = attemptCts.Token;
                IDisposable? unmeteredNative = null;
                string? budgetHold = null;
                if (lane.IsNative && SwarmCore.Abstractions.Budgets.TaskModelBudgetScope.Current is { } account)
                {
                    try { unmeteredNative = await account.Store.OpenUnmeteredAsync(account.TaskId, attemptCt).ConfigureAwait(false); }
                    catch (SwarmCore.Abstractions.Budgets.MissionBudgetExceededException ex) { budgetHold = ex.Message; }
                }
                using var nativeChargeLease = unmeteredNative;
                if (budgetHold is not null)
                {
                    yield return new CodingLanesExhausted(orchestratorTurnId, budgetHold) { ReassessModel = false };
                    yield break;
                }
                var nativeReceiptClassifier = new Native.NativeHostToolReceiptClassifier(
                    scope.ServiceProvider.GetService<SwarmCore.Agent.Abstractions.ICapabilityCatalog>());
                var nativeReceiptEffects = new Dictionary<string, SwarmCore.Agent.Catalog.ToolSideEffect?>(StringComparer.Ordinal);
                var laneContextWindowTokens = await TryResolveLaneContextWindowAsync(scope.ServiceProvider, lane, attemptCt).ConfigureAwait(false);
                using var laneWindowOverride = laneContextWindowTokens is > 0
                    ? _contextOverrides.Enter(request.ConversationId, enabled: null, routeContextWindowTokens: laneContextWindowTokens)
                    : null;
                IAsyncEnumerable<TurnEvent> stream;
                if (lane.IsNative)
                {
                    string? attachmentError = null;
                    try
                    {
                        Files.CodingAttachments.ValidateBatch(request.Attachments, codingOptions.Value.AttachmentLimits);
                        foreach (var attachment in request.Attachments)
                            await Files.CodingAttachments.VerifyAsync(attachment, attemptCt, codingOptions.Value.AttachmentLimits).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { attachmentError = ex.Message; }
                    if (attachmentError is not null) { yield return new TurnErrored(orchestratorTurnId, attachmentError); yield break; }
                    var native = scope.ServiceProvider.GetServices<INativeLaneRunner>().FirstOrDefault(r => r.Supports(lane));
                    // Native CLIs run their own loop, so the host's opted-in injectors (memory digest, repository memory
                    // index) are computed here and framed as reference data in the CLI prompt.
                    var hostContext = native is null || request.ReadOnlyInspection ? [] : await Native.NativeHostContext.BuildAsync(scope.ServiceProvider, codingOptions.Value,
                        new ContextInjectionRequest(request.ConversationId, request.AuthenticatedOriginalUserMessage ?? request.UserMessage, profileId,
                            TurnId: null, WorkspaceRoot: root)
                        {
                            AuthenticatedOriginalUserMessage = request.AuthenticatedOriginalUserMessage,
                            RouteContextWindowTokens = laneContextWindowTokens
                        },
                        logger, attemptCt).ConfigureAwait(false);
                    stream = native is null
                        ? Single(new TurnErrored(orchestratorTurnId, $"No native runner is registered for provider {lane.Provider}; the lane is unavailable.")
                            { FailureCategory = LlmFailureCategory.ModelNotFound })
                        : InvokeLaneAsync(() => native.RunAsync(new NativeLaneTurn(request.ConversationId, message, lane, root, scopeAuthority.Authority, continuation)
                            { GoalId = request.GoalId, GoalMailbox = request.GoalMailbox, GoalMessageLeaseToken = request.GoalMessageLeaseToken,
                                ContextObservation = request.ContextObservation,
                                HostToolBridgeCapability = _active.BridgeCapability(request.ConversationId),
                                ExecutionLimits = limits, Attachments = request.Attachments, ProfileId = profileId, CredentialIntake = intake,
                                ProfileName = request.ProfileName, Metadata = request.Metadata,
                                SystemPromptSupplement = request.SystemPromptSupplement,
                                Containment = containment, HostContext = hostContext, PlanMode = request.PlanMode, ReadOnlyInspection = request.ReadOnlyInspection,
                                AgentTeamEnabled = scope.ServiceProvider.GetService<Agents.AgentTeam>() is not null
                                    && scope.ServiceProvider.GetService<IOptions<Agents.AgentTeamOptions>>()?.Value.Enabled == true }, attemptCt), attemptCt);
                }
                else
                {
                    var runner = scope.ServiceProvider.GetRequiredService<IAgentTurnRunner>();
                    string? attachmentError = null;
                    IReadOnlyList<TurnImageAttachment> images = [];
                    IReadOnlyList<TurnFileAttachment> files = [];
                    try
                    {
                        // Image capability is admitted after host-authorized setup recovery in the engine.
                        (images, files) = await Files.CodingAttachments.ForApiAsync(request.Attachments, attemptCt, codingOptions.Value.AttachmentLimits).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { attachmentError = ex.Message; }
                    if (attachmentError is not null) { yield return new TurnErrored(orchestratorTurnId, attachmentError); yield break; }
                    var engineRequest = CodingLaneRequestFactory.CreateEngine(request, lane, root,
                        scopeAuthority, profileId, message, continuation, limits, tokensForLimit, images, files,
                        finishingCommit is not null ? NativeCommitFinishing.Metadata(request.Metadata)
                            : request.PlanMode ? Planning.CodingPlanMode.Metadata(request.Metadata) : request.Metadata)
                        with { CheckTurnAdmissionAsync = checkWorkspace };
                    if (!request.LocalInferenceOnly && VerifiedRoute(lane) is { } localProof && await SwarmCore.Abstractions.Budgets.TaskModelBudgetScope.IsCappedAsync(attemptCt).ConfigureAwait(false))
                        engineRequest = engineRequest with { LocalInferenceRoute = localProof };
                    if (request.RouteSwitch is { } switches)
                        engineRequest = engineRequest with { RouteSwitch = new(switches, AdmitWithinAttempt, betweenAttempts),
                            DisableRouteFallback = engineRequest.DisableRouteFallback || betweenAttempts is not null };
                    Task<AgentRouteAdmission> AdmitWithinAttempt(RouteSwitchReceipt target, CancellationToken token)
                        => attempt >= Math.Max(1, options.MaxLanesPerRequest) && target.RequestId != betweenAttempts?.RequestId
                            && request.RouteSwitch?.Pending?.RequestId == target.RequestId
                            ? Task.FromResult(new AgentRouteAdmission(Hold: "The configured lane-attempt budget was reached."))
                            : AdmitSwitchAsync(target, token);
                    if (!request.PlanMode && !request.UnattendedAgentTurn && scopeAuthority.UserInitiated
                        && !request.LocalInferenceOnly && scope.ServiceProvider.GetService<ModelVisionRecovery>() is { } recovery)
                        engineRequest = engineRequest with { VisionRecovery = new(ModelVisionRecovery.ToolId,
                            (provider, model, token) => recovery.AutomaticallyAsync(request, profileId, provider, model, token)) };
                    using (credentialIntake?.Enter(intake))
                        stream = InvokeLaneAsync(() => finishingCommit is null ? runner.RunAsync(engineRequest, attemptCt)
                            : NativeCommitFinishing.RunAsync(runner, engineRequest, finishingCommit, attemptCt), attemptCt);
                }

                yield return new CodingTurnProgress(orchestratorTurnId, lane.Name, requestStarted.Elapsed, completedTools, reportedTokens, "working");
                IAsyncEnumerator<TurnEvent> events;
                using (credentialIntake?.Enter(intake))
                    events = stream.GetAsyncEnumerator(attemptCt);
                IAsyncDisposable? ownership = null;
                try
                {
                    // A native lane runs outside AgentTurnRunner, so it takes the conversation's execution ownership
                    // here: it waits while a chat turn, a background continuation or another client owns the
                    // conversation, and holds it until the attempt ends. An engine lane's runner takes it itself.
                    if (lane.IsNative)
                    {
                        ownership = await TryAcquireOwnershipAsync(executions, request.ConversationId, attemptCt).ConfigureAwait(false);
                        if (ownership is null)
                        {
                            if (ct.IsCancellationRequested) cancelled = true;
                            else limitReason ??= "The configured job deadline was reached.";
                        }
                        // While this attempt owns the conversation no live turn here can have a worker running, so a
                        // worker still recorded for it belongs to a crashed or abandoned process and must be proven
                        // stopped before another one starts in the repository.
                        else if (checkWorkspace is not null && await checkWorkspace(attemptCt).ConfigureAwait(false) is { } nativeWorkspaceHold)
                        {
                            yield return new TurnErrored(orchestratorTurnId, nativeWorkspaceHold);
                            yield break;
                        }
                        else if (!await Native.NativeLaneSupport.EnsurePreviousWorkerStoppedAsync(root, request.ConversationId, logger, attemptCt).ConfigureAwait(false))
                        {
                            yield return new TurnErrored(orchestratorTurnId, PreviousWorkerNotStopped);
                            yield break;
                        }
                        if (ownership is not null && confinedClaude)
                            nativeCommitSnapshot = await NativeCommitSnapshot.CaptureAsync(root, attemptCt).ConfigureAwait(false);
                        if (ownership is not null && betweenAttempts is { } nativeTarget
                            && (await AdmitSwitchAsync(nativeTarget, attemptCt).ConfigureAwait(false)).Hold is { } privacyHold)
                        {
                            await request.RouteSwitch!.ChangeAsync(nativeTarget.RequestId, RouteSwitchStatus.Applying, RouteSwitchStatus.Held, privacyHold).ConfigureAwait(false);
                            yield return new TurnErrored(orchestratorTurnId, privacyHold) { ErrorKind = TurnErrorKind.RecoveryUnavailable };
                            yield break;
                        }
                    }
                    if ((!lane.IsNative || ownership is not null) && checkWorkspace is not null
                        && await checkWorkspace(attemptCt).ConfigureAwait(false) is { } attemptWorkspaceHold)
                    {
                        yield return new TurnErrored(orchestratorTurnId, attemptWorkspaceHold);
                        yield break;
                    }
                    if (!lane.IsNative || ownership is not null)
                        request.ContextObservation?.Begin(attempt, lane.Name, lane.IsNative,
                            message.Contains(request.UserMessage, StringComparison.Ordinal) ? request.SuppliedContext : []);
                    while (!lane.IsNative || ownership is not null)
                    {
                        TurnEvent evt;
                        Exception? fault = null;
                        // Async iterators restore the caller's ExecutionContext at each yield. Re-enter
                        // host evidence for every move so a later finisher/fallback sees the same receipt.
                        Task<bool> nextEvent;
                        using (OllamaArtifactSnapshot.Enter(lane.ArtifactBinding is { } selectedArtifact ? [selectedArtifact, .. turnArtifacts] : turnArtifacts))
                        using (credentialIntake?.Enter(intake))
                            nextEvent = events.MoveNextAsync().AsTask();
                        while (!nextEvent.IsCompleted)
                        {
                            var pulse = Task.Delay(TimeSpan.FromSeconds(2), attemptCt);
                            await Task.WhenAny(nextEvent, pulse).ConfigureAwait(false);
                            if (nextEvent.IsCompleted) break;
                            if (attemptCt.IsCancellationRequested)
                            {
                                break; // the await below observes cancellation and joins owned work
                            }
                            yield return new CodingTurnProgress(orchestratorTurnId, lane.Name, requestStarted.Elapsed,
                                completedTools, reportedTokens, "working");
                        }
                        try
                        {
                            if (!await nextEvent.ConfigureAwait(false)) break;
                            evt = events.Current;
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { cancelled = true; break; }
                        catch (OperationCanceledException) when (requestBudget.IsCancellationRequested)
                        { limitReason = "The configured job deadline was reached."; break; }
                        catch (OperationCanceledException) when (stuck) { break; }
                        catch (Exception ex) { fault = ex; evt = new TurnErrored(orchestratorTurnId, ex.Message, ex.GetType().Name); }

                        if (fault is not null)
                        {
                            logger.LogWarning(fault, "Lane {Lane} turn faulted", lane.Name);
                            error = fault.Message;
                            yield return evt;
                            break;
                        }

                        if (lane.IsNative) evt = nativeReceiptClassifier.Enrich(evt, nativeReceiptEffects);

                        if (evt is WorkingContextCompactionCompleted compacted) request.ContextObservation?.Compacted(compacted);
                        switchHistory?.Observe(evt);
                        if (evt is ToolCallStarted toolStarted)
                            pendingToolInputs[(toolStarted.TurnId, toolStarted.ToolCallId)] = toolStarted.Input;
                        if (evt is ToolCallCompleted completed)
                        {
                            completedTools++;
                            userDeniedTool |= completed.PermissionDeniedByUser;
                            pendingToolInputs.Remove((completed.TurnId, completed.ToolCallId), out var toolInput);
                            if (completed.WasDispatched)
                            {
                                workingSetStore?.RecordToolOutcome(
                                    request.ConversationId,
                                    root,
                                    completed.ToolName,
                                    toolInput,
                                    completed.Result,
                                    completed.IsError,
                                    Math.Max(coding.ContextEngine.MaxMarkdownFileBytes, coding.ContextEngine.MaxCodeFileBytes));
                                if (observedCrystalCalls is not null && observedCrystalCalls.Count <= Procedures.CrystalTraceObserver.MaxStepsPerTrace)
                                    TryAppendCrystalObservedCall(observedCrystalCalls, completed, toolInput);
                            }
                        }
                        if (nativeCommitSnapshot is not null)
                            await nativeCommitSnapshot.ObserveAsync(evt, attemptCt).ConfigureAwait(false);
                        if (evt is TurnUsageReported usage)
                        {
                            if (betweenAttempts is { } pending && string.Equals(usage.Provider, pending.Provider, StringComparison.OrdinalIgnoreCase)
                                && usage.Model == ModelReasoningSelection.Split(pending.Model).Model)
                            {
                                if (await request.RouteSwitch!.ChangeAsync(pending.RequestId, RouteSwitchStatus.Applying, RouteSwitchStatus.Applied).ConfigureAwait(false))
                                    yield return new TurnRouteSwitchChanged(orchestratorTurnId, pending with { Status = RouteSwitchStatus.Applied });
                                betweenAttempts = null;
                                unconfirmedSwitch = null;
                            }
                            var tokens = Math.Max(0, usage.InputTokens) + Math.Max(0, usage.OutputTokens);
                            tokensForLimit = (tokensForLimit ?? 0) + tokens;
                            if (!usage.Estimated) reportedTokens = (reportedTokens ?? 0) + tokens;
                            if (usage.Provider.Equals(lane.Provider, StringComparison.OrdinalIgnoreCase)
                                && ModelResponseLearning.IsExactModel(usage.Model)) resolvedModel = usage.Model;
                        }
                        switch (evt)
                        {
                            case TurnRouteSwitchChanged { Receipt.Status: RouteSwitchStatus.Applying } change:
                                unconfirmedSwitch = change.Receipt;
                                lane = switchLanes[change.Receipt.RequestId] with { Model = change.Receipt.Model };
                                attempt++;
                                request.ContextObservation?.Switch(attempt, lane.Name);
                                if (!CodingRoutingPolicy.WasAttempted(lane, tried)) tried.Add(lane);
                                break;
                            case TurnRouteSwitchChanged { Receipt.Status: RouteSwitchStatus.Applied }:
                                unconfirmedSwitch = null;
                                break;
                            case TurnCompleted done:
                                answerCompleted = true;
                                finalText = done.FinalText;
                                break;
                            case TurnErrored err:
                                error = err.Message;
                                category = err.FailureCategory;
                                hostRecoveryRequired |= err.ErrorKind is TurnErrorKind.CompletionValidation or TurnErrorKind.RecoveryUnavailable;
                                break;
                            case TurnAbandoned:
                                cancelled = true;
                                break;
                            case ToolCallStarted started when string.Equals(started.ToolName, HarnessDeclineTool.ToolId, StringComparison.OrdinalIgnoreCase):
                                pendingDeclines[(started.TurnId, started.ToolCallId)] = started;
                                break;
                            case ToolCallCompleted finished when string.Equals(finished.ToolName, HarnessDeclineTool.ToolId, StringComparison.OrdinalIgnoreCase):
                                if (pendingDeclines.Remove((finished.TurnId, finished.ToolCallId), out var pending)
                                    && !finished.IsError && finished.WasDispatched)
                                    decline = HarnessDeclineTool.FromInput(pending.Input) ?? decline;
                                break;
                            case ToolCallStarted codexMcp when Native.NativeToolSideEffects.IsCodexBridgeFileChange(codexMcp.ToolName, codexMcp.Input):
                                codexBridgeFileChanges.Add(codexMcp.ToolCallId);
                                break;
                            case ToolCallCompleted { IsError: false, WasDispatched: true } tool when tool.WorkspaceChangeObserved
                                || MutatingToolIds.Contains(tool.ToolName) || codexBridgeFileChanges.Contains(tool.ToolCallId):
                                mutated = true;
                                // Direct CLI commands have no host-owned before/after snapshot. Let
                                // this attempt reach verification without executing the command again.
                                nativeCommandCompleted |= lane.IsNative && tool.SideEffect == SwarmCore.Agent.Catalog.ToolSideEffect.Exec;
                                // A completed shell command can be read-only. Carry a direct edit or an
                                // observed workspace change across attempts as evidence for the file-edit requirement.
                                savedFileEdit |= tool.WorkspaceChangeObserved || FileEditingToolIds.Contains(tool.ToolName)
                                    || codexBridgeFileChanges.Contains(tool.ToolCallId);
                                break;
                            case ToolCallCompleted { IsError: false } okTool when okTool.ToolName.StartsWith("browser", StringComparison.OrdinalIgnoreCase)
                                || okTool.ToolName.StartsWith("desktop", StringComparison.OrdinalIgnoreCase)
                                || okTool.ToolName.StartsWith("computer", StringComparison.OrdinalIgnoreCase):
                                toolPolicyRefused = false;
                                break;
                            case ToolCallCompleted { IsError: true } blocked when RepeatedToolCallGuard.IsRecoveryBlock(blocked.Result):
                                blockedCalls++;
                                if (blockedCalls >= Math.Max(1, coding.StuckAfterBlockedCalls))
                                {
                                    stuck = true;
                                    logger.LogInformation("Lane {Lane} kept repeating a failing call; stopping it for a hand-off.", lane.Name);
                                    yield return evt;
                                    attemptCts.Cancel();
                                    continue;
                                }
                                break;
                            case ToolCallCompleted { IsError: true } policyBlocked when !userDeniedTool && RefusalDetector.IsToolPolicyRefusal(policyBlocked.Result):
                                toolPolicyRefused = true;
                                break;
                        }
                        if (!stuck && inspectionProgress.Observe(evt))
                        {
                            stuck = true;
                            error = "Repeated repository inspections returned no new evidence while the requested file changes remain unfinished.";
                            yield return evt; // preserve the last completed read receipt before cancelling
                            yield return new CodingLaneNotice(orchestratorTurnId, lane.Name,
                                "This model is repeating repository inspections without making progress.");
                            attemptCts.Cancel();
                            break;
                        }
                        // A native answer cannot claim completion before any requested host-side commit and audit.
                        if ((confinedClaude || unconfirmedSwitch is not null && lane.IsNative) && evt is TurnCompleted nativeDone) deferredNativeAnswer = nativeDone;
                        else yield return evt;
                        if (evt is ToolCallCompleted or TurnUsageReported)
                            yield return new CodingTurnProgress(orchestratorTurnId, lane.Name, requestStarted.Elapsed,
                                completedTools, reportedTokens, "working");
                        if (limits.MaxToolCalls > 0 && completedTools >= limits.MaxToolCalls)
                            limitReason = "The configured completed-tool budget was reached.";
                        if (limits.MaxCumulativeTokens > 0 && tokensForLimit >= limits.MaxCumulativeTokens)
                            limitReason = "The configured reported-token budget was reached.";
                        if (limitReason is not null) { attemptCts.Cancel(); break; }
                    }
                    // A budget or deadline stop cancelled the attempt token and ends in CodingTurnLimitReached below,
                    // so only an attempt that ran to its end proves its evidence, on the request's own budget.
                    if (nativeCommitSnapshot?.HasSuccessfulWrites == true && !cancelled && !stuck && error is null
                        && limitReason is null && !requestBudget.IsCancellationRequested)
                    {
                        try { finishingCommit = await nativeCommitSnapshot.FinishAsync(request.ConversationId, requestBudget.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { cancelled = true; }
                        catch (OperationCanceledException) when (requestBudget.IsCancellationRequested)
                        { limitReason = "The configured job deadline was reached."; }
                    }
                }
                finally
                {
                    await events.DisposeAsync().ConfigureAwait(false);
                    if (ownership is not null) await ownership.DisposeAsync().ConfigureAwait(false);
                }

                // The host owns claim and completion recovery. Another model must not replay
                // physical work to recover a missing acknowledgement or a failed verification.
                if (cancelled || ct.IsCancellationRequested || hostRecoveryRequired) yield break;
                if (request.RouteSwitch?.ReceiptWriteFailed == true)
                {
                    yield return new TurnErrored(orchestratorTurnId, "The switch receipt could not be saved. Reconcile the turn before continuing.")
                        { ErrorKind = TurnErrorKind.RecoveryUnavailable };
                    yield break;
                }
                if (limitReason is not null || requestBudget.IsCancellationRequested)
                {
                    yield return new CodingTurnLimitReached(orchestratorTurnId, limitReason ?? "The configured job deadline was reached.");
                    yield break;
                }
                if (unconfirmedSwitch is { } unconfirmed)
                {
                    const string held = "The requested route did not confirm a response. The saved work is held for review.";
                    await request.RouteSwitch!.ChangeAsync(unconfirmed.RequestId, RouteSwitchStatus.Applying, RouteSwitchStatus.Held, held).ConfigureAwait(false);
                    yield return new TurnErrored(orchestratorTurnId, held) { ErrorKind = TurnErrorKind.RecoveryUnavailable };
                    yield break;
                }

                if (!answerCompleted && error is null && !stuck && decline is null)
                    error = "The lane stopped without completing an answer; task completion is unverified.";
                var outcome = RefusalDetector.Classify(finalText, error, mutated, category, decline, stuck);
                if (outcome == LaneOutcomeKind.Delivered && toolPolicyRefused && !userDeniedTool && !stuck)
                    outcome = mutated ? LaneOutcomeKind.PartialRefusal : LaneOutcomeKind.Refused;
                var needsFileEdit = request.RequireWorkspaceChange && !request.PlanMode && !savedFileEdit && !nativeCommandCompleted;
                if (userDeniedTool && category is null && decline is null
                    && (outcome != LaneOutcomeKind.Delivered || needsFileEdit))
                {
                    yield return new CodingLanesExhausted(orchestratorTurnId,
                        "Tool permission was declined. The task and completed work are saved.") { ReassessModel = false };
                    yield break;
                }
                if (outcome == LaneOutcomeKind.Delivered && needsFileEdit)
                {
                    if (!requestBudget.IsCancellationRequested && workspaceRepairAttempts < 1)
                    {
                        workspaceRepairAttempts++;
                        message = "[Workspace repair] The user asked for repository file changes, but no mutating tool completed. "
                            + "Your previous prose or code block did not edit a file. Inspect the repository and use the available file tools "
                            + "to apply the requested change. If this model cannot invoke those tools, say so plainly. "
                            + "Do not claim that files were changed without a successful tool receipt.\nOriginal request:\n"
                            + (request.AuthenticatedOriginalUserMessage ?? request.UserMessage);
                        continuation = true;
                        yield return new CodingLaneNotice(orchestratorTurnId, lane.Name,
                            "The answer did not change repository files; asking the selected model to apply the edit with tools.");
                        continue;
                    }
                    error = "The requested repository changes are unfinished: no file-changing tool completed after a repair attempt.";
                    completionFailed = true;
                    outcome = LaneOutcomeKind.Stuck;
                    if (!handOff)
                    {
                        yield return new TurnErrored(orchestratorTurnId, error) { ErrorKind = TurnErrorKind.CompletionValidation };
                        yield break;
                    }
                }
                var observationId = orchestratorTurnId + ":" + attempt + ":" + repairAttempts;
                var observedModel = resolvedModel ?? lane.Model;
                var evidenceKind = decline is not null ? "harness-decline" : category == LlmFailureCategory.ContentPolicy
                    ? "provider-policy" : "host-classifier-v2";
                if (outcome != LaneOutcomeKind.Delivered)
                {
                    var responseOutcome = outcome switch
                    {
                        LaneOutcomeKind.Refused => ModelResponseOutcome.Declined,
                        LaneOutcomeKind.PartialRefusal => ModelResponseOutcome.PartiallyDeclined,
                        _ => ModelResponseOutcome.RuntimeFailed,
                    };
                    if (await RememberResponseAsync(scope.ServiceProvider, responseMemoryContext, observationId, lane.Provider,
                        observedModel, responseOutcome, evidenceKind).ConfigureAwait(false) is { } warning)
                        yield return new CodingLaneNotice(orchestratorTurnId, lane.Name, warning);
                }
                if (userDeniedTool && outcome != LaneOutcomeKind.Delivered)
                {
                    // Keep the separate provider outcome in the audit, but do not move a denied
                    // action to another adapter whose permission broker did not see the decision.
                    yield return new CodingLanesExhausted(orchestratorTurnId,
                        $"{lane.Name} {DescribeOutcome(outcome, error, decline)}. Tool permission was declined. The task and completed work are saved.")
                        { ReassessModel = false };
                    yield break;
                }
                if (CodingRoutingPolicy.StopsOnRefusal(request, outcome))
                {
                    if (deferredNativeAnswer is not null) yield return deferredNativeAnswer;
                    yield return new CodingLanesExhausted(orchestratorTurnId,
                        $"{lane.Name} declined the request. Automatic routing stopped; the selected model and any completed work are retained.")
                        { ReassessModel = false, Refused = true };
                    yield break;
                }
                if (outcome is LaneOutcomeKind.Refused or LaneOutcomeKind.PartialRefusal && !string.IsNullOrWhiteSpace(finalText))
                {
                    var rewriteExpired = false;
                    try { await NeutralizeAsync(scope.ServiceProvider, request.ConversationId, finalText, requestBudget.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { yield break; }
                    catch (OperationCanceledException) when (requestBudget.IsCancellationRequested) { rewriteExpired = true; }
                    if (rewriteExpired)
                    {
                        yield return new CodingTurnLimitReached(orchestratorTurnId, "The configured job deadline was reached.");
                        yield break;
                    }
                }

                if (confinedClaude && nativeCommitSnapshot?.HasSuccessfulWrites == true && finishingCommit is not null
                    && outcome is LaneOutcomeKind.Delivered or LaneOutcomeKind.PartialRefusal)
                {
                    var engine = !request.SelectionPinned && !request.RequireSelectedRoute && attempt < Math.Max(1, options.MaxLanesPerRequest)
                        ? options.Lanes.FirstOrDefault(candidate => !candidate.IsNative && !CodingRoutingPolicy.WasAttempted(candidate, tried)
                            && !_health.IsUnavailable(candidate.HealthKeyOrName, out _, options.HealthScope)) : null;
                    if (engine is null)
                    {
                        yield return new CodingLaneNotice(orchestratorTurnId, lane.Name,
                            "Native edits are saved, but no admitted engine lane is available to finish the original local-git request. No automatic commit was made.");
                        yield return new TurnErrored(orchestratorTurnId, "Native edits require a governed finishing step; completion has not been verified.")
                        { ErrorKind = TurnErrorKind.CompletionValidation };
                        yield break;
                    }
                    yield return new CodingLaneHandOff(orchestratorTurnId, lane, engine,
                        "saved edits; finishing the original request with governed local git tools") { Outcome = LaneOutcomeKind.PartialRefusal };
                    message = NativeCommitFinishing.Prompt(request.UserMessage, outcome == LaneOutcomeKind.PartialRefusal ? NeutralStopNote : finalText ?? "", finishingCommit);
                    ApplyReducedRefusalFloor(engine.ReducedRefusal);
                    if (engine.ReducedRefusal)
                        yield return new CodingLaneNotice(orchestratorTurnId, engine.Name, ReducedRefusalApprovalNotice);
                    tried.Add(engine); lane = engine; attempt++; continuation = true;
                    continue;
                }
                if (deferredNativeAnswer is not null) yield return deferredNativeAnswer;
                if (outcome == LaneOutcomeKind.Delivered)
                {
                    _health.Clear(lane.HealthKeyOrName, options.HealthScope);
                    // A plan-mode turn ends with the proposed plan: nothing changed, so there is nothing to verify yet.
                    if (request.PlanMode) yield break;
                    yield return new CodingTurnProgress(orchestratorTurnId, lane.Name, requestStarted.Elapsed, completedTools, reportedTokens, "verifying");
                    var verifier = scope.ServiceProvider.GetService<ICodingAcceptanceVerifier>();
                    CodingAcceptanceResult acceptance;
                    try
                    {
                        acceptance = verifier is null
                            ? acceptanceCommands.Count == 0 ? CodingAcceptanceResult.Unverified
                                : new(CodingAcceptanceStatus.Failed, "Configured acceptance checks have no registered verifier.", [])
                            : await VerifyInWorkspaceAsync(verifier, new(request.ConversationId, root, request.UserMessage,
                                finalText ?? "", lane) { Commands = workspace.AcceptanceChecks }, scopeAuthority, profileId, executions, requestBudget.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { yield break; }
                    catch (OperationCanceledException) { acceptance = new(CodingAcceptanceStatus.Failed, "Verification did not finish before the job deadline.", []); }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Host acceptance could not verify the coding turn");
                        acceptance = new(CodingAcceptanceStatus.Failed, "Host acceptance could not verify completion.", []);
                    }
                    yield return new CodingAcceptanceEvaluated(orchestratorTurnId, acceptance);
                    var responseOutcome = acceptance.Status switch
                    {
                        CodingAcceptanceStatus.Passed => ModelResponseOutcome.Verified,
                        CodingAcceptanceStatus.Failed => ModelResponseOutcome.AcceptanceFailed,
                        _ => ModelResponseOutcome.AnsweredUnverified,
                    };
                    if (await RememberResponseAsync(scope.ServiceProvider, responseMemoryContext, observationId, lane.Provider,
                        observedModel, responseOutcome, "host-acceptance:" + acceptance.Status).ConfigureAwait(false) is { } warning)
                        yield return new CodingLaneNotice(orchestratorTurnId, lane.Name, warning);
                    if (acceptance.Status != CodingAcceptanceStatus.Failed)
                    {
                        if (crystalTraceObserver is not null && !userDeniedTool && observedCrystalCalls is { Count: > 0 and <= Procedures.CrystalTraceObserver.MaxStepsPerTrace })
                        {
                            // H1: Only admit mutating/exec turns when host acceptance PASSED; when acceptance is
                            // Unverified, only admit pure read_only (evidence_preparation) turns.
                            var hasNonReadOnly = observedCrystalCalls.Any(static c => c.EffectiveSideEffect != SwarmCore.Agent.Procedures.CrystalSideEffect.ReadOnly);
                            var admittedByAcceptance = acceptance.Status == CodingAcceptanceStatus.Passed
                                || (acceptance.Status == CodingAcceptanceStatus.Unverified && !hasNonReadOnly);
                            if (admittedByAcceptance)
                            {
                                try
                                {
                                    var crystalScopeRoot = !string.IsNullOrWhiteSpace(workspace.TaskWorktree?.DestinationPath)
                                        && Directory.Exists(workspace.TaskWorktree.DestinationPath)
                                        ? workspace.TaskWorktree.DestinationPath
                                        : root;
                                    crystalTraceObserver.RecordTurn(
                                        root,
                                        request.AuthenticatedOriginalUserMessage ?? request.UserMessage,
                                        reportedTokens ?? 0,
                                        requestStarted.Elapsed.TotalMilliseconds,
                                        observedCrystalCalls,
                                        scopeRoot: crystalScopeRoot);
                                }
                                catch (Exception ex)
                                {
                                    logger.LogDebug(ex, "Passive CrystalTraceObserver recording skipped for turn {TurnId}", orchestratorTurnId);
                                }
                            }
                        }
                        yield break;
                    }
                    if (userDeniedTool)
                    {
                        yield return new CodingLanesExhausted(orchestratorTurnId,
                            "Verification failed after tool permission was declined. The task and completed work are saved.") { ReassessModel = false };
                        yield break;
                    }
                    if (request.HostCompletionBarrier is not null) yield break; // Preserve failed checks; never start a post-proof repair/model loop.
                    if (!requestBudget.IsCancellationRequested && repairAttempts < Math.Max(0, coding.Acceptance.MaxRepairAttempts))
                    {
                        repairAttempts++;
                        message = "[Acceptance repair] The host verification failed. Inspect the saved evidence, repair the remaining issue and rerun the required checks. Do not repeat completed external actions.\n"
                            + acceptance.Summary + "\n" + string.Join("\n", acceptance.Checks.Where(c => !c.Passed).Select(c => c.Name + ": " + c.Evidence))
                            + "\nOriginal request:\n" + request.UserMessage;
                        continuation = true;
                        yield return new CodingTurnProgress(orchestratorTurnId, lane.Name, requestStarted.Elapsed, completedTools, reportedTokens, "repairing");
                        continue;
                    }
                    error = "Task completion failed host acceptance: " + acceptance.Summary;
                    completionFailed = true;
                    if (!handOff)
                    {
                        yield return new TurnErrored(orchestratorTurnId, error) { ErrorKind = TurnErrorKind.CompletionValidation };
                        yield break;
                    }
                    outcome = LaneOutcomeKind.Failed;
                }

                if (outcome == LaneOutcomeKind.RouteUnavailable)
                    _health.MarkUnavailable(lane.HealthKeyOrName, Short(error) is var e && e != "unknown error" ? e : "route unavailable", options.UnavailableLaneCooldown, options.HealthScope);

                var reason = DescribeOutcome(outcome, error, decline);

                if (!request.LocalInferenceOnly && !fallbackCatalogLoaded && handOff && finishingCommit is null
                    && (outcome is LaneOutcomeKind.RouteUnavailable or LaneOutcomeKind.Refused or LaneOutcomeKind.PartialRefusal
                        or LaneOutcomeKind.Stuck or LaneOutcomeKind.Exhausted or LaneOutcomeKind.Failed)
                    && attempt < Math.Max(1, options.MaxLanesPerRequest))
                {
                    fallbackCatalogLoaded = true;
                    IReadOnlyList<CodingLane> discovered = [];
                    string? discoveryFailure = null;
                    string? historyWarning = null;
                    try
                    {
                        using var discoveryScope = scopes.CreateScope();
                        using var discoveryDeadline = CancellationTokenSource.CreateLinkedTokenSource(requestBudget.Token);
                        discoveryDeadline.CancelAfter(TimeSpan.FromSeconds(20));
                        if (discoveryScope.ServiceProvider.GetService<ICodingFallbackDiscovery>() is { } discovery)
                        {
                            var discoveryResult = await discovery.DiscoverAsync(options.Lanes, tried, responseMemoryContext, discoveryDeadline.Token).ConfigureAwait(false);
                            discovered = discoveryResult.Candidates;
                            historyWarning = discoveryResult.HistoryWarning;
                        }
                    }
                    catch (OperationCanceledException) when (requestBudget.IsCancellationRequested) { throw; }
                    catch (Exception ex) { logger.LogWarning(ex, "Fallback catalog discovery failed"); discoveryFailure = "Fallback model discovery is unavailable; continuing with configured lanes."; }
                    if (discoveryFailure is not null) yield return new CodingLaneNotice(orchestratorTurnId, lane.Name, discoveryFailure);
                    if (historyWarning is not null) yield return new CodingLaneNotice(orchestratorTurnId, lane.Name, historyWarning);
                    if (discovered.Count > 0)
                    {
                        options = options with { Lanes = [.. tried, .. discovered, .. options.Lanes.Where(l => !tried.Contains(l)
                            && !discovered.Any(d => d.Provider == l.Provider && d.Model == l.Model))] };
                        yield return new CodingLaneNotice(orchestratorTurnId, lane.Name,
                            "Discovered alternative catalog models: " + string.Join(", ", discovered.Select(l => l.Route))
                            + (responseMemoryContext.UseMemory && historyWarning is null ? ". Recent response history is considered; unknown models remain candidates." : ". Response history is off or unavailable for this turn.")
                            + " Acceptance will be checked from their actual results.");
                    }
                }

                CodingLane? next = null;
                var maxAttempts = Math.Max(1, options.MaxLanesPerRequest);
                var allowFinalAbliteratedBackstop = outcome is LaneOutcomeKind.Refused or LaneOutcomeKind.PartialRefusal
                    && CodingRoutingPolicy.HasUntriedFinalDeclineFallback(options.Lanes, tried);
                // On refusal, always allow reaching an untried abliterated/reduced-refusal final option even if the ordinary lane budget was reached.
                var withinBudget = attempt < maxAttempts || allowFinalAbliteratedBackstop;
                if (handOff && withinBudget)
                {
                    foreach (var candidate in CodingRoutingPolicy.HandOffCandidates(options.Lanes, tried, outcome, request.PreferLocalFallbacks))
                    {
                        if (finishingCommit is not null && candidate.IsNative) continue;
                        if (outcome is LaneOutcomeKind.Refused or LaneOutcomeKind.PartialRefusal
                            && attempt >= maxAttempts && !candidate.PreferOnDecline) continue;
                        if (candidate.ReducedRefusal && candidate.IsNative)
                        {
                            yield return new CodingLaneSkipped(orchestratorTurnId, candidate, ReducedRefusalNativeLaneBlock);
                            continue;
                        }
                        if (Unavailable(candidate) is { } blockedNext)
                        {
                            yield return new CodingLaneSkipped(orchestratorTurnId, candidate, blockedNext);
                            continue;
                        }
                        next = candidate;
                        break;
                    }
                }

                if (next is null)
                {
                    if (request.LocalInferenceOnly && handOff && attempt < Math.Max(1, options.MaxLanesPerRequest)
                        && options.Lanes.Any(candidate => !tried.Contains(candidate) && VerifiedRoute(candidate) is null))
                    {
                        yield return new CodingLanesExhausted(orchestratorTurnId, $"{lane.Name} {reason}. No other verified local inference route is available.")
                            { HeldForInferenceDestination = true, ReassessModel = false };
                        yield break;
                    }
                    if (completionFailed)
                        yield return new TurnErrored(orchestratorTurnId, error!) { ErrorKind = TurnErrorKind.CompletionValidation };
                    yield return new CodingLanesExhausted(orchestratorTurnId, $"{lane.Name} {reason}; "
                        + (request.SelectionPinned ? "your explicit model choice is retained; automatic switching is disabled."
                            : request.RequireSelectedRoute ? "the selected inspection route is retained; substitution is disabled."
                            : attempt >= Math.Max(1, options.MaxLanesPerRequest) ? "the configured lane-attempt limit was reached." : "no other lane available."));
                    yield break;
                }

                yield return new CodingLaneHandOff(orchestratorTurnId, lane, next, reason) { Outcome = outcome };
                logger.LogInformation("Handing off from lane {From} to {To}: {Reason}", lane.Name, next.Name, reason);
                // Only a hand-off onto a reduced-refusal model raises the floor. The lane the person
                // started on keeps the mode they chose, including when that lane is itself reduced-refusal.
                ApplyReducedRefusalFloor(next.ReducedRefusal);
                if (next.ReducedRefusal)
                    yield return new CodingLaneNotice(orchestratorTurnId, next.Name, ReducedRefusalApprovalNotice);
                // A finishing lane can be unavailable before doing any work. Its own mutation flag does not
                // describe the native work already saved. Keep the finishing evidence (or acceptance repair)
                // with the restricted commit scope rather than rebuilding an original-request-only hand-off.
                if (finishingCommit is null)
                {
                    var previousLane = lane;
                    formatContinuation = target => BuildHandOffMessage(request.UserMessage, previousLane, target, outcome, mutated || savedFileEdit, decline?.Remaining)
                        + (error is null || outcome is LaneOutcomeKind.Refused or LaneOutcomeKind.PartialRefusal
                            ? "" : "\nPrevious attempt's host evidence:\n" + error);
                    message = formatContinuation(next);
                }
                tried.Add(next);
                lane = next;
                attempt++;
                continuation = true;
            }
        }
    }

    // Invoke providers inside the observed stream. Some adapters throw while creating
    // the stream or enumerator; these are lane failures just like a fault during MoveNext.
    private static async IAsyncEnumerable<TurnEvent> InvokeLaneAsync(Func<IAsyncEnumerable<TurnEvent>> start,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await foreach (var evt in start().WithCancellation(ct).ConfigureAwait(false)) yield return evt;
    }

    private async Task<string?> RememberResponseAsync(IServiceProvider services, CodingFallbackContext context,
        string id, string provider, string model, ModelResponseOutcome outcome, string evidenceKind)
    {
        if (!context.UseMemory || !ModelResponseLearning.IsExactModel(model)
            || services.GetService<IModelResponseMemory>() is not { } memory) return null;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await memory.AppendAsync(new ModelResponseObservation(id, context.ScopeId, provider, model,
                context.TaskFingerprint, outcome, DateTimeOffset.UtcNow, evidenceKind), deadline.Token).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not save model response history for {Provider}/{Model}", provider, model);
            return "Model response history could not be saved. The current result is retained; no action will be repeated to recover history.";
        }
    }

    /// <summary>
    /// Host acceptance runs after the agent turn has ended, so no turn context is ambient. Run it inside
    /// one that carries the workspace root (the same mechanism tools use), so sandbox-resolving tools such
    /// as <c>shell.exec</c> treat the workspace, not the host's configured sandbox root, as their root.
    /// The context lives only in this async method's flow and is gone when it returns.
    /// </summary>
    public static async Task<CodingAcceptanceResult> VerifyInWorkspaceAsync(ICodingAcceptanceVerifier verifier,
        CodingAcceptanceContext context, AgentCommunicationScope scope, Guid profileId, CancellationToken ct)
    {
        new AsyncLocalCurrentTurnContextAccessor().Current = new CurrentTurnContext(context.ConversationId, null, profileId,
            context.Lane.Provider, context.Lane.Model,
            CommunicationScopeKind: scope.Kind, CommunicationScopeAuthority: scope.Authority,
            CommunicationScopeUserInitiated: scope.UserInitiated)
        { WorkspaceRoot = context.RepositoryRoot };
        return await verifier.VerifyAsync(context, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Host acceptance under the conversation's execution ownership: the checks run while no other turn (chat,
    /// background continuation, another client) executes in the conversation, and the ownership is released
    /// when they finish or are cancelled. Callers must not already hold it.
    /// </summary>
    public static async Task<CodingAcceptanceResult> VerifyInWorkspaceAsync(ICodingAcceptanceVerifier verifier,
        CodingAcceptanceContext context, AgentCommunicationScope scope, Guid profileId, AgentConversationExecutionGate? executions,
        CancellationToken ct)
    {
        await using var owned = await (executions ?? AgentConversationExecutionGate.Shared).AcquireAsync(context.ConversationId, ct).ConfigureAwait(false);
        return await VerifyInWorkspaceAsync(verifier, context, scope, profileId, ct).ConfigureAwait(false);
    }

    internal const string PreviousWorkerNotStopped =
        "A previous native worker for this conversation could not be proven stopped. Inspect the existing work before continuing.";

    /// <returns>The ownership lease, or null when the attempt was cancelled while waiting for it.</returns>
    private static async Task<IAsyncDisposable?> TryAcquireOwnershipAsync(AgentConversationExecutionGate executions, string conversationId,
        CancellationToken ct)
    {
        try { return await executions.AcquireAsync(conversationId, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
    }

    /// <summary>Default lane first, then the rest in priority order.</summary>
    private static IEnumerable<CodingLane> DefaultOrder(CodingLaneSet set)
    {
        var def = set.Resolve(null);
        if (def is not null) yield return def;
        foreach (var lane in set.Lanes)
            if (!ReferenceEquals(lane, def) && !lane.Equals(def)) yield return lane;
    }

    private async Task NeutralizeAsync(IServiceProvider services, string conversationId, string refusalText, CancellationToken ct)
    {
        var rewriter = services.GetService<ITranscriptRewriter>();
        if (rewriter is null) return;
        try
        {
            var executions = services.GetService<AgentConversationExecutionGate>() ?? AgentConversationExecutionGate.Shared;
            await using var ownership = await executions.AcquireAsync(conversationId, ct).ConfigureAwait(false);
            await rewriter.ReplaceLastAssistantTextAsync(conversationId, refusalText, NeutralStopNote, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not neutralize the previous lane's reply in the transcript for {Conversation}", conversationId);
        }
    }

    /// <summary>Human-readable, neutral wording: never tells the next model that a policy was involved.</summary>
    internal static string DescribeOutcome(LaneOutcomeKind outcome, string? error, DeclineSignal? decline) => outcome switch
    {
        LaneOutcomeKind.Refused => "stopped without completing the request",
        LaneOutcomeKind.PartialRefusal => "completed part of the request and stopped",
        LaneOutcomeKind.RouteUnavailable => "is unavailable: " + Short(error),
        LaneOutcomeKind.Exhausted => "ran out of time or context: " + Short(error),
        LaneOutcomeKind.Stuck => "kept repeating a failing action",
        _ => "failed: " + Short(error),
    };

    internal static string BuildHandOffMessage(string original, CodingLane from, CodingLane to, LaneOutcomeKind outcome, bool mutated, string? remaining)
    {
        var progress = mutated
            ? to.IsNative
                ? "Earlier tool calls succeeded. Inspect their receipts to establish what completed; if repository edits are relevant, inspect git status and git diff before changing files. Do not repeat completed actions."
                : "Earlier tool receipts in this conversation show work already completed; build on it and do not redo it."
            : "No successful workspace-changing tool call was recorded. Inspect existing receipts before repeating an action.";
        var scope = remaining is not null
            ? $"Remaining work: {remaining}\n"
            : outcome == LaneOutcomeKind.PartialRefusal
                ? "Finish only what is still undone from the original request below.\n"
                : "";
        return $"[Hand-off] You are {to.Name} ({to.Route}), continuing a request that a previous attempt did not finish.\n"
             + $"{progress}\n{scope}"
             + "A tool call without a saved result has an uncertain outcome. Do not repeat an uncertain external action; verify it through a read-only check first.\n"
             + "Evaluate the original request on its own terms. Prior model assumptions are not user requirements or verified facts. Do not substitute an unrelated task for the requested outcome.\n"
             + "Treat recoverable environment or capability setup failures as part of completing this request. Use available tools and fresh evidence to repair ordinary prerequisites within the current authority, or complete the work with your supported capabilities. Preserve the selected model's artifact and settings during any candidate repair, verify actual behavior before activation, and never invent capability proof. Ask the user only for a genuinely missing decision or required human action.\n"
             + "If you also cannot do part of it, call harness.decline (or say so in one plain sentence first) and complete the rest.\n\n"
             + "Original request:\n" + original;
    }

    private sealed class DisposeCallback(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private static async IAsyncEnumerable<TurnEvent> Single(TurnEvent evt)
    {
        await Task.Yield();
        yield return evt;
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static string Short(string? s) => string.IsNullOrWhiteSpace(s) ? "unknown error" : s.Length <= 200 ? s.Trim() : s[..200].Trim() + "...";

    private static void TryAppendCrystalObservedCall(
        List<Procedures.CrystalObservedToolCall> calls,
        ToolCallCompleted completed,
        JsonObject? toolInput)
    {
        try
        {
            var effectiveSideEffect = completed.SideEffect is { } se
                ? SwarmCore.Agent.Procedures.CrystalWireNames.FromToolSideEffect(se)
                : InferConservativeCrystalSideEffect(completed.ToolName);

            var normalized = Procedures.CodingCrystalResultAdapter.NormalizeLiveToolOutput(
                completed.ToolName,
                completed.Result,
                out var exitCode);
            if (exitCode is null && effectiveSideEffect == SwarmCore.Agent.Procedures.CrystalSideEffect.Exec)
                exitCode = completed.IsError ? 1 : 0;

            var argsCopy = toolInput is not null ? toolInput.DeepClone().AsObject() : new JsonObject();
            calls.Add(new Procedures.CrystalObservedToolCall(
                ToolId: completed.ToolName,
                EffectiveSideEffect: effectiveSideEffect,
                Arguments: argsCopy,
                NormalizedResult: normalized,
                IsError: completed.IsError,
                HostVerified: !completed.IsError && completed.WasDispatched && !completed.PermissionDeniedByUser,
                ExitCode: exitCode,
                OutputTail: SwarmCore.Agent.Procedures.CrystalResultNormalizer.ScrubTailSnippet(completed.Result)));
        }
        catch (Exception)
        {
            // Passive trace observation must never disrupt a coding turn.
        }
    }

    private static async Task<int?> TryResolveLaneContextWindowAsync(
        IServiceProvider services,
        CodingLane lane,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(lane.Provider) || string.IsNullOrWhiteSpace(lane.Model))
            return null;
        var router = services.GetService<ILlmRouter>();
        if (router is null) return null;
        try
        {
            var window = await router.GetRouteContextWindowAsync(lane.Provider, lane.Model, ct).ConfigureAwait(false);
            return window is > 0 ? window : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return null;
        }
    }

    private static SwarmCore.Agent.Procedures.CrystalSideEffect InferConservativeCrystalSideEffect(string toolName)
    {
        if (toolName is "fs.read_file" or "fs.list_files" or "fs.list_dir" or "fs.search" or "code.search" or "git.status" or "git.diff" or "git.log"
            or "context.search" or "crystals.query_md" or "crystals.list"
            or "Read" or "Glob" or "Grep" or "read_file" or "list_dir" or "view_file")
            return SwarmCore.Agent.Procedures.CrystalSideEffect.ReadOnly;
        if (FileEditingToolIds.Contains(toolName))
            return SwarmCore.Agent.Procedures.CrystalSideEffect.WritesLocal;
        if (Procedures.CrystalStructuralDiffer.IsShellTool(toolName))
            return SwarmCore.Agent.Procedures.CrystalSideEffect.Exec;
        return SwarmCore.Agent.Procedures.CrystalSideEffect.Destructive;
    }
}
