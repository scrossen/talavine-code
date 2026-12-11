using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Procedures;
using SwarmCore.Agent.Runtime;
using SwarmCore.LlmRouting.Services;

namespace SwarmCore.Agent.Routing;

/// <summary>
/// Unified multi-lane <see cref="IAgentTurnRunner"/> decorator over <see cref="AgentTurnRunner"/>.
/// Gives every Assistant, Scheduled, Subagent, and Employee Worker turn automatic failover across
/// healthy Model Scout and configured lanes, cooldown tracking via <see cref="AgentLaneHealthTracker"/>,
/// refusal handoff via <see cref="AgentRefusalClassifier"/>, stuck-loop handoff via
/// <see cref="AgentRepeatedToolCallGuard"/>, transcript neutralization via
/// <see cref="IAgentTranscriptRewriter"/>, and passive Crystal trace observation — while strictly
/// honoring <see cref="AgentTurnRequest.DisableRouteFallback"/> and <see cref="AgentTurnRequest.BypassLaneOrchestration"/>.
/// </summary>
public sealed class MultiLaneAgentTurnRunner : IAgentTurnRunner
{
    public const string NeutralStopNote =
        "[A previous attempt stopped here without finishing the request. Tool receipts above show any work it completed.]";

    private readonly IAgentTurnRunner _inner;
    private readonly IAgentLaneSource? _laneSource;
    private readonly AgentLaneHealthTracker _health;
    private readonly IAgentTranscriptRewriter? _transcriptRewriter;
    private readonly IAgentTurnLaneHold? _laneHold;
    private readonly IAgentTurnTraceObserver? _traceObserver;
    private readonly ConversationContextObservationStore? _contextObservations;
    private readonly AgentConversationExecutionGate _executions;
    private readonly AgentLaneOptions _options;
    private readonly ILogger<MultiLaneAgentTurnRunner>? _logger;

    public MultiLaneAgentTurnRunner(
        AgentTurnRunner inner,
        IAgentLaneSource? laneSource = null,
        AgentLaneHealthTracker? health = null,
        IAgentTranscriptRewriter? transcriptRewriter = null,
        IAgentTurnLaneHold? laneHold = null,
        IAgentTurnTraceObserver? traceObserver = null,
        ConversationContextObservationStore? contextObservations = null,
        AgentConversationExecutionGate? executions = null,
        IOptions<AgentLaneOptions>? options = null,
        ILogger<MultiLaneAgentTurnRunner>? logger = null)
        : this((IAgentTurnRunner)inner, laneSource, health, transcriptRewriter, laneHold, traceObserver, contextObservations, executions, options, logger)
    {
    }

    internal MultiLaneAgentTurnRunner(
        IAgentTurnRunner inner,
        IAgentLaneSource? laneSource = null,
        AgentLaneHealthTracker? health = null,
        IAgentTranscriptRewriter? transcriptRewriter = null,
        IAgentTurnLaneHold? laneHold = null,
        IAgentTurnTraceObserver? traceObserver = null,
        ConversationContextObservationStore? contextObservations = null,
        AgentConversationExecutionGate? executions = null,
        IOptions<AgentLaneOptions>? options = null,
        ILogger<MultiLaneAgentTurnRunner>? logger = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _laneSource = laneSource;
        _health = health ?? new AgentLaneHealthTracker();
        _transcriptRewriter = transcriptRewriter;
        _laneHold = laneHold;
        _traceObserver = traceObserver;
        _contextObservations = contextObservations;
        _executions = executions ?? AgentConversationExecutionGate.Shared;
        _options = options?.Value ?? new AgentLaneOptions();
        _logger = logger;
    }

    public async IAsyncEnumerable<TurnEvent> RunAsync(
        AgentTurnRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.BypassLaneOrchestration || _laneSource is null)
        {
            await foreach (var evt in _inner.RunAsync(request, ct).ConfigureAwait(false))
                yield return evt;
            yield break;
        }

        yield return new Thinking(
            $"pending:{Guid.NewGuid():N}",
            "Checking available model routes…");
        var laneSet = await _laneSource.GetLanesAsync(request, ct).ConfigureAwait(false);
        if (laneSet.Lanes.Count == 0)
        {
            await foreach (var evt in _inner.RunAsync(request, ct).ConfigureAwait(false))
                yield return evt;
            yield break;
        }

        // Strict exact pin: never substitute another lane when the caller fenced route fallback
        // alongside an explicit provider + model pair.
        var hasStrictPin = request.DisableRouteFallback
                           && !string.IsNullOrWhiteSpace(request.ProviderOverride)
                           && !string.IsNullOrWhiteSpace(request.ModelOverride);

        var candidateLanes = laneSet.Lanes;
        if (hasStrictPin)
        {
            var pinned = candidateLanes.FirstOrDefault(l =>
                             l.Provider.Equals(request.ProviderOverride!.Trim(), StringComparison.OrdinalIgnoreCase)
                             && l.Model.Equals(request.ModelOverride!.Trim(), StringComparison.OrdinalIgnoreCase))
                         ?? new AgentLane("selected", request.ProviderOverride!.Trim(), request.ModelOverride!.Trim())
                         {
                             ReasoningEffort = request.ReasoningEffort,
                             IsExplicitPin = true,
                         };
            candidateLanes = [pinned];
        }

        var sharedMetadata = request.Metadata is not null
            ? new Dictionary<string, string>(request.Metadata, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        using var laneHold = _laneHold?.HoldForRequest(request, sharedMetadata);
        var orchestratorTurnId = "lane-" + Guid.NewGuid().ToString("N");

        var handOffOnRefusal = (request.AllowLaneHandOff ?? laneSet.HandOffOnRefusal) && !hasStrictPin;
        var maxAttempts = hasStrictPin ? 1 : Math.Max(1, Math.Min(laneSet.MaxLanesPerRequest, candidateLanes.Count));
        var tried = new List<AgentLane>();
        var skippedReasons = new List<string>();
        var handedOff = false;
        var persistedUserTurn = request.IsContinuation;
        var currentMessage = request.UserMessage;
        var originalMessage = request.AuthenticatedOriginalUserMessage
                              ?? (request.CommunicationScopeUserInitiated ? request.UserMessage : null);

        AgentLane? PickNext(bool preferDeclineFallback, bool skipDisabledAndCooling)
        {
            IEnumerable<AgentLane> untried = candidateLanes.Where(l => !WasTried(l, tried));
            if (preferDeclineFallback)
                untried = untried.OrderBy(l => l.PreferOnDecline ? 0 : 1).ThenBy(l => l.Priority);
            else
                untried = untried.OrderBy(l => l.PreferOnDecline ? 1 : 0).ThenBy(l => l.Priority);

            foreach (var candidate in untried)
            {
                if (skipDisabledAndCooling && !hasStrictPin && !string.IsNullOrWhiteSpace(candidate.DisabledReason))
                    continue;
                if (skipDisabledAndCooling && !hasStrictPin && !candidate.IsExplicitPin
                    && _health.IsUnavailable(candidate.HealthKeyOrName, out _, laneSet.HealthScope))
                    continue;
                return candidate;
            }
            return null;
        }

        // Skip disabled or cooling lanes up front when non-strict, emitting visible skip notices
        // unless every candidate is cooling (in which case try the least-recent default lane).
        var preSkipped = new HashSet<AgentLane>();
        foreach (var candidate in candidateLanes.OrderBy(l => l.PreferOnDecline ? 1 : 0).ThenBy(l => l.Priority))
        {
            if (hasStrictPin) break;
            if (!string.IsNullOrWhiteSpace(candidate.DisabledReason))
            {
                preSkipped.Add(candidate);
                tried.Add(candidate);
                skippedReasons.Add($"{candidate.Route}: {candidate.DisabledReason}");
                yield return new AgentLaneSkipped(orchestratorTurnId, candidate, candidate.DisabledReason);
                continue;
            }
            if (!candidate.IsExplicitPin && _health.IsUnavailable(candidate.HealthKeyOrName, out var cooldownReason, laneSet.HealthScope))
            {
                // Keep at least one untried non-disabled candidate alive if all enabled lanes are cooling.
                var anyOtherEnabled = candidateLanes.Any(other =>
                    !ReferenceEquals(other, candidate)
                    && !preSkipped.Contains(other)
                    && string.IsNullOrWhiteSpace(other.DisabledReason)
                    && !WasTried(other, tried));
                if (anyOtherEnabled)
                {
                    preSkipped.Add(candidate);
                    tried.Add(candidate);
                    skippedReasons.Add($"{candidate.Route}: {cooldownReason}");
                    yield return new AgentLaneSkipped(orchestratorTurnId, candidate, cooldownReason);
                }
            }
        }

        var lane = PickNext(preferDeclineFallback: false, skipDisabledAndCooling: true)
                   ?? PickNext(preferDeclineFallback: false, skipDisabledAndCooling: false);

        if (lane is null)
        {
            var reason = skippedReasons.Count > 0
                ? "No usable AI route is currently enabled or available (" + string.Join("; ", skippedReasons) + ")."
                : "No usable AI route is currently available.";
            yield return new AgentLanesExhausted(orchestratorTurnId, reason);
            yield return new TurnErrored(orchestratorTurnId, reason);
            yield break;
        }

        var contextObservation = request.ContextObservation
            ?? (_contextObservations is not null
                ? new ContextAttemptObservation(
                    request.ConversationId,
                    1,
                    view => _contextObservations.Publish(request.ConversationId, view))
                : null);

        var attempt = 1;
        var launchDeclinedRetries = 0;
        AgentLane? currentAttemptLane = null;
        while (lane is not null && attempt <= maxAttempts)
        {
            if (!ReferenceEquals(currentAttemptLane, lane))
            {
                currentAttemptLane = lane;
                launchDeclinedRetries = 0;
            }
            tried.Add(lane);
            contextObservation?.Begin(attempt, lane.Route, native: false, []);
            yield return new AgentLaneSelected(orchestratorTurnId, lane, attempt);

            var splitModel = ModelReasoningSelection.Split(lane.Model);
            var attemptRequest = request with
            {
                ContextObservation = contextObservation,
                ProviderOverride = lane.Provider,
                ModelOverride = splitModel.Model,
                ReasoningEffort = lane.ReasoningEffort ?? splitModel.Effort ?? request.ReasoningEffort,
                RouteOverrideProvenance = lane.RouteProvenance is { } laneProvenance
                    && laneProvenance != LlmOverrideProvenance.Unspecified
                    ? laneProvenance
                    : (lane.IsExplicitPin
                       && request.RouteOverrideProvenance is { } requestProvenance
                       && requestProvenance != LlmOverrideProvenance.Unspecified
                        ? requestProvenance
                        : LlmOverrideProvenance.User),
                DisableRouteFallback = true,
                BypassLaneOrchestration = true,
                IsContinuation = persistedUserTurn,
                UserMessage = currentMessage,
                AuthenticatedOriginalUserMessage = originalMessage,
                Images = persistedUserTurn ? null : request.Images,
                ImageBase64 = persistedUserTurn ? null : request.ImageBase64,
                ImageMediaType = persistedUserTurn ? null : request.ImageMediaType,
                Files = persistedUserTurn ? null : request.Files,
                Metadata = sharedMetadata.Count > 0 ? sharedMetadata : request.Metadata,
            };

            TurnCompleted? completedEvent = null;
            TurnErrored? erroredEvent = null;
            TurnAbandoned? abandonedEvent = null;
            var mutatingSucceeded = false;
            var readOnlySucceeded = 0;
            var blockedCalls = 0;
            var stuck = false;
            var userDeniedAnyTool = false;
            var pendingInputs = new Dictionary<(string TurnId, string CallId), JsonObject>();
            var observedCalls = new List<AgentObservedToolCall>();
            Exception? streamFault = null;

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var enumerator = InvokeInnerAsync(attemptRequest, attemptCts.Token).GetAsyncEnumerator(attemptCts.Token);
            try
            {
                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (attemptCts.IsCancellationRequested && !ct.IsCancellationRequested && stuck)
                    {
                        break;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        streamFault = ex;
                        break;
                    }

                    if (!moved) break;
                    var evt = enumerator.Current;

                    if (evt is TurnStarted)
                        persistedUserTurn = true;

                    if (evt is ToolCallStarted started)
                        pendingInputs[(started.TurnId, started.ToolCallId)] = started.Input;

                    if (evt is ToolCallCompleted toolDone)
                    {
                        userDeniedAnyTool |= toolDone.PermissionDeniedByUser;
                        pendingInputs.Remove((toolDone.TurnId, toolDone.ToolCallId), out var inputObj);

                        if (!toolDone.IsError && toolDone.WasDispatched)
                        {
                            if (toolDone.SideEffect is not (Catalog.ToolSideEffect.ReadOnly or Catalog.ToolSideEffect.ExecutionMetadata))
                                mutatingSucceeded = true;
                            else
                                readOnlySucceeded++;
                        }

                        if (toolDone.WasDispatched && observedCalls.Count < 64)
                        {
                            observedCalls.Add(new AgentObservedToolCall(
                                toolDone.ToolName,
                                toolDone.SideEffect,
                                inputObj is not null ? (JsonObject)inputObj.DeepClone() : new JsonObject(),
                                toolDone.Result,
                                toolDone.IsError,
                                toolDone.WasDispatched,
                                toolDone.PermissionDeniedByUser));
                        }

                        if (toolDone.IsError && AgentRepeatedToolCallGuard.IsRecoveryBlock(toolDone.Result))
                        {
                            var isReadOnlyRepeatRecovery =
                                toolDone.SideEffect is Catalog.ToolSideEffect.ReadOnly or Catalog.ToolSideEffect.ExecutionMetadata
                                && toolDone.Result.Contains(AgentRepeatedToolCallGuard.ReadOnlyRepeatMarker, StringComparison.OrdinalIgnoreCase);
                            if (!(isReadOnlyRepeatRecovery && readOnlySucceeded > 0))
                            {
                                blockedCalls++;
                                if (!hasStrictPin && blockedCalls >= Math.Max(1, _options.StuckAfterBlockedCalls))
                                {
                                    stuck = true;
                                    yield return toolDone;
                                    attemptCts.Cancel();
                                    continue;
                                }
                            }
                        }
                    }

                    if (evt is TurnCompleted done)
                    {
                        completedEvent = done;
                        continue;
                    }

                    if (evt is TurnErrored err)
                    {
                        erroredEvent = err;
                        continue;
                    }

                    if (evt is TurnAbandoned abandoned)
                    {
                        abandonedEvent = abandoned;
                        continue;
                    }

                    yield return evt;
                }
            }
            finally
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }

            if (ct.IsCancellationRequested)
            {
                if (abandonedEvent is not null) yield return abandonedEvent;
                yield break;
            }

            var finalText = completedEvent?.FinalText;
            var errorMessage = streamFault?.Message ?? erroredEvent?.Message;
            var nonRecoverableHostError = erroredEvent is
                {
                    ErrorKind: TurnErrorKind.CompletionValidation
                        or TurnErrorKind.RecoveryUnavailable
                        or TurnErrorKind.RoutePolicyBlocked
                }
                || TurnEventMapper.ContainsRoutePolicyBlock(streamFault);

            if (nonRecoverableHostError)
            {
                yield return erroredEvent
                    ?? new TurnErrored(orchestratorTurnId, errorMessage ?? "The route policy blocked this turn.")
                    {
                        ErrorKind = TurnErrorKind.RoutePolicyBlocked,
                    };
                yield break;
            }

            var isLaunchDeclined = erroredEvent?.FailureCategory == LlmFailureCategory.LaunchDeclined
                                   || (!string.IsNullOrWhiteSpace(errorMessage)
                                       && LlmErrorPolicy.Classify(errorMessage) == LlmFailureCategory.LaunchDeclined);
            if (completedEvent is null
                && isLaunchDeclined
                && launchDeclinedRetries < Math.Max(0, _options.LaunchDeclinedMaxRetries))
            {
                launchDeclinedRetries++;
                yield return new Thinking(
                    orchestratorTurnId,
                    $"Waiting for {lane.Route} to become available (retry {launchDeclinedRetries})…");
                if (_options.LaunchDeclinedRetryDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_options.LaunchDeclinedRetryDelay, ct).ConfigureAwait(false);
                }
                continue;
            }

            var outcome = AgentRefusalClassifier.Classify(
                finalText,
                errorMessage,
                mutatingSucceeded,
                erroredEvent?.FailureCategory,
                stuck);

            if (completedEvent is not null && outcome == AgentLaneOutcomeKind.Delivered)
            {
                _health.Clear(lane.HealthKeyOrName, laneSet.HealthScope);
                RecordTraceSafely(request, originalMessage ?? request.UserMessage, observedCalls, completedEvent.FinalText, userDeniedAnyTool);
                yield return handedOff
                    ? completedEvent with { ReplacesStreamedText = true }
                    : completedEvent;
                yield break;
            }

            // Should we hand off?
            var isRefusal = outcome is AgentLaneOutcomeKind.Refused or AgentLaneOutcomeKind.PartialRefusal;
            var canHandOff = !hasStrictPin
                             && attempt < maxAttempts
                             && (!isRefusal || handOffOnRefusal);

            if (outcome == AgentLaneOutcomeKind.RouteUnavailable && !lane.IsExplicitPin)
            {
                _health.MarkUnavailable(
                    lane.HealthKeyOrName,
                    Short(errorMessage ?? "route unavailable"),
                    laneSet.UnavailableLaneCooldown,
                    laneSet.HealthScope);
            }

            var nextLane = canHandOff
                ? (PickNext(preferDeclineFallback: isRefusal, skipDisabledAndCooling: true)
                   ?? (isRefusal ? null : PickNext(preferDeclineFallback: false, skipDisabledAndCooling: false)))
                : null;

            if (nextLane is null)
            {
                if (completedEvent is not null)
                {
                    yield return handedOff
                        ? completedEvent with { ReplacesStreamedText = true }
                        : completedEvent;
                    yield break;
                }

                if (erroredEvent is not null)
                {
                    if (!hasStrictPin && tried.Count > 1)
                        yield return new AgentLanesExhausted(orchestratorTurnId, erroredEvent.Message);
                    yield return erroredEvent;
                    yield break;
                }

                var fallbackError = errorMessage ?? "The agent turn did not produce an answer.";
                yield return new AgentLanesExhausted(orchestratorTurnId, fallbackError);
                yield return new TurnErrored(orchestratorTurnId, fallbackError);
                yield break;
            }

            if (isRefusal && !string.IsNullOrWhiteSpace(finalText) && _transcriptRewriter is not null)
            {
                try
                {
                    await using var ownership = await _executions.AcquireAsync(request.ConversationId, ct).ConfigureAwait(false);
                    await _transcriptRewriter.ReplaceLastAssistantTextAsync(
                        request.ConversationId,
                        finalText,
                        NeutralStopNote,
                        ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger?.LogDebug(ex, "Could not neutralize previous lane reply in {Conversation}", request.ConversationId);
                }
            }

            var handOffReason = DescribeOutcome(outcome, errorMessage);
            yield return new AgentLaneHandOff(orchestratorTurnId, lane, nextLane, handOffReason, outcome);
            yield return new Thinking(
                orchestratorTurnId,
                $"Switching from {lane.Route} to {nextLane.Route} ({handOffReason}).");

            handedOff = true;
            if (persistedUserTurn)
            {
                currentMessage = BuildHandOffMessage(
                    originalMessage ?? request.UserMessage,
                    nextLane,
                    outcome,
                    mutatingSucceeded);
            }

            lane = nextLane;
            attempt++;
        }
    }

    private async IAsyncEnumerable<TurnEvent> InvokeInnerAsync(
        AgentTurnRequest attemptRequest,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await foreach (var evt in _inner.RunAsync(attemptRequest, ct).WithCancellation(ct).ConfigureAwait(false))
            yield return evt;
    }

    private void RecordTraceSafely(
        AgentTurnRequest request,
        string userPrompt,
        IReadOnlyList<AgentObservedToolCall> calls,
        string finalAnswer,
        bool userDeniedAnyTool)
    {
        if (_traceObserver is null || calls.Count == 0 || userDeniedAnyTool) return;
        try
        {
            _traceObserver.RecordCompletedTurn(new AgentTurnTrace(
                request.ConversationId,
                request.WorkspaceRoot,
                userPrompt,
                calls,
                finalAnswer,
                Succeeded: true,
                UserDeniedAnyTool: userDeniedAnyTool));
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Passive turn trace observer skipped for {Conversation}", request.ConversationId);
        }
    }

    private static bool WasTried(AgentLane candidate, IReadOnlyList<AgentLane> tried)
        => tried.Any(t => ReferenceEquals(t, candidate)
                          || (t.Provider.Equals(candidate.Provider, StringComparison.OrdinalIgnoreCase)
                              && t.Model.Equals(candidate.Model, StringComparison.OrdinalIgnoreCase)));

    private static string DescribeOutcome(AgentLaneOutcomeKind outcome, string? error) => outcome switch
    {
        AgentLaneOutcomeKind.Refused => "stopped without completing the request",
        AgentLaneOutcomeKind.PartialRefusal => "completed part of the request and stopped",
        AgentLaneOutcomeKind.RouteUnavailable => "unavailable: " + Short(error),
        AgentLaneOutcomeKind.Exhausted => "ran out of time or context: " + Short(error),
        AgentLaneOutcomeKind.Stuck => "kept repeating the same tool call",
        _ => "failed: " + Short(error),
    };

    private static string BuildHandOffMessage(
        string original,
        AgentLane to,
        AgentLaneOutcomeKind outcome,
        bool mutatingSucceeded)
    {
        var progress = mutatingSucceeded
            ? "Earlier tool receipts in this conversation show work already completed; build on it and do not repeat completed side effects."
            : "No completed side-effecting tool call was recorded. Inspect existing receipts before repeating an action.";
        var scope = outcome == AgentLaneOutcomeKind.PartialRefusal
            ? "Finish only what is still undone from the original request below.\n"
            : "";
        return $"[Hand-off] You are {to.Name} ({to.Route}), continuing a request that a previous attempt did not finish.\n"
             + $"{progress}\n{scope}"
             + "A tool call without a saved result has an uncertain outcome. Do not repeat an uncertain external action; verify it through a read-only check first.\n"
             + "Evaluate the original request on its own terms and complete it with your available tools.\n\n"
             + "Original request:\n" + original;
    }

    private static string Short(string? text)
        => string.IsNullOrWhiteSpace(text)
            ? "unknown error"
            : text.Length <= 180 ? text.Trim() : text[..180].Trim() + "...";
}
