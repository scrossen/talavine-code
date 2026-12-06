using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Agent.Communication;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.Providers;
using SwarmCore.LlmRouting.Services;

namespace SwarmCore.Coding.Native;

/// <summary>
/// Runs the Gemini / Antigravity CLI (<c>agy</c> preferred, standalone <c>gemini</c> supported) as a
/// native coding agent in the repository, one CLI session per conversation resumed across turns.
/// Stream-json events become <see cref="TurnEvent"/>s and the turn is persisted in SwarmCore's
/// neutral transcript so another lane can continue from the receipts. For standalone <c>gemini</c>,
/// the MCP bridge is handed through a generated system-settings file. A session the CLI no longer
/// knows is forgotten and the turn retried once fresh; a cancelled turn keeps its receipts.
/// </summary>
public sealed class GeminiCliNativeLaneRunner(
    IConversationStore conversations,
    IAgentSessionStore sessions,
    IOptions<CodingOptions> coding,
    ILogger<GeminiCliNativeLaneRunner> logger, SwarmCore.Secrets.ISecretVault? vault = null,
    Planning.IConversationPlanStore? plans = null) : INativeLaneRunner
{
    public const string ProviderId = "GeminiCliNative";
    public const string SessionStateKey = "gemini.sessionId";

    /// <summary>Gemini and Antigravity CLI tool names that change the workspace; the orchestrator's mutation detection knows them.</summary>
    public static readonly string[] MutatingToolNames =
    [
        "write_file", "edit_file", "replace", "run_shell_command",
        "write_to_file", "replace_file_content", "multi_replace_file_content", "sed_file", "notebook_edit", "run_command"
    ];

    internal Func<string?> ExecutableResolver { get; init; } = ResolveExecutable;
    internal Func<ProcessStartInfo, IChildProcess> ProcessStarter { get; init; } = ChildProcessLauncher.Start;

    /// <summary>
    /// Gemini CLI offers sandbox and policy controls, but this host has no verified settings/tool envelope
    /// equivalent to its confined Claude and Codex lanes. Until that boundary is verified on both platforms,
    /// Gemini is offered only where native agents may run unconfined (SwarmCode).
    /// </summary>
    public bool SupportsContainment(NativeLaneContainment containment) => containment == NativeLaneContainment.Bypass;

    public bool Supports(CodingLane lane) => string.Equals(lane.Provider, ProviderId, StringComparison.OrdinalIgnoreCase);
    public string ModelCatalogProvider => SubscriptionCliCatalog.GeminiCliProvider;

    /// <summary>Gemini CLI <c>--approval-mode plan</c> and Antigravity CLI <c>--mode plan</c> restrict turns to read-only planning.</summary>
    public bool SupportsPlanMode => true;

    public async IAsyncEnumerable<TurnEvent> RunAsync(NativeLaneTurn turn, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var turnId = Guid.NewGuid().ToString("N");
        var started = DateTime.UtcNow;
        var options = coding.Value;
        if (turn.EffectiveContainment(options.NativeAgents) != NativeLaneContainment.Bypass)
        {
            yield return new TurnErrored(turnId, "Gemini CLI confinement has not been verified for this host, so it does not run for this request.")
            { FailureCategory = LlmFailureCategory.ModelNotFound };
            yield break;
        }

        var executable = ExecutableResolver();
        if (executable is null)
        {
            yield return new TurnErrored(turnId, "Gemini / Antigravity CLI executable was not found on this machine; install Antigravity CLI (`agy`) or Gemini CLI (`gemini`) and sign in to use the native lane.")
            { FailureCategory = LlmFailureCategory.ModelNotFound };
            yield break;
        }

        var isAgy = AntigravityCliProtocol.IsAntigravityExecutable(executable);
        var storedSession = await NativeLaneSupport.ReadStateAsync(conversations, logger, turn.ConversationId, SessionStateKey, ct).ConfigureAwait(false);
        var sharedHistory = await sessions.LoadAsync(turn.ConversationId, ct).ConfigureAwait(false);
        await sessions.AppendAsync(turn.ConversationId, ChatMessage.Text(ChatRole.User, turn.UserMessage), ct).ConfigureAwait(false);
        var mcp = options.NativeAgents.McpServer;
        var presentation = turn.IsContinuation
            ? await conversations.AppendContinuationTurnAsync(turn.ConversationId, turn.UserMessage, ct).ConfigureAwait(false)
            : await conversations.AppendUserTurnAsync(turn.ConversationId, turn.UserMessage, ct: ct).ConfigureAwait(false);
        // Same opening event as an engine turn: hosts join the persisted presentation row to their objective.
        yield return new TurnStarted(turnId, turn.ReportedProfile(options).Id, turn.ReportedProfile(options).Name) { ConversationTurnId = presentation.Id };
        var mountsHostMcp = !isAgy && !SystemSettingsPathInherited;
        var externalMcp = mountsHostMcp && !turn.PlanMode ? options.NativeAgents.ExternalMcpServers : null;
        if (mountsHostMcp && !turn.PlanMode
            && NativeLaneSupport.DescribeExternalServers(mcp, externalMcp, turn.RepositoryRoot) is { } mountedServers)
            yield return new CodingLaneNotice(turnId, turn.Lane.Name, mountedServers);
        if (NativeLaneSupport.BridgeUnavailableNotice(options.NativeAgents,
                turn.EffectiveContainment(options.NativeAgents) == NativeLaneContainment.WorkspaceConfined, turn.RepositoryRoot) is { } bridgeNotice)
            yield return new CodingLaneNotice(turnId, turn.Lane.Name, bridgeNotice);
        if (!isAgy
            && SystemSettingsPathInherited
            && NativeLaneSupport.MountedServers(mcp, turn.PlanMode ? null : options.NativeAgents.ExternalMcpServers, turn.RepositoryRoot, turn.ConversationId).Count > 0)
            yield return new CodingLaneNotice(turnId, turn.Lane.Name,
                $"{SystemSettingsVariable} is already set in this environment, so Gemini CLI uses those settings and the vault bridge and MCP servers are not mounted for it.");

        using var hostReceiptScope = NativeHostReceiptJournal.Begin(turn.ConversationId, turn.HostToolBridgeCapability);
        var resumeId = string.IsNullOrWhiteSpace(storedSession) ? null : storedSession;
        var retried = false;
        ParseState state;
        List<ChatMessage> transcript;
        StringBuilder stderr;
        var exitCode = -1;
        var persistedCount = 1;
        while (true)
        {
            state = new ParseState { Model = "configured:" + turn.Lane.Model };
            transcript = [ChatMessage.Text(ChatRole.User, turn.UserMessage)];
            stderr = new StringBuilder();
            exitCode = -1;
            persistedCount = 1;
            // Standalone gemini takes a pre-chosen --session-id; agy assigns its own conversation_id in init/result.
            // Do not persist newSessionId before the CLI confirms startup (init/progress) so failed launches never strand a dead id.
            var newSessionId = !isAgy && resumeId is null ? Guid.NewGuid().ToString() : null;
            var prompt = NativeLaneSupport.BuildPrompt(turn, isFirstTurn: resumeId is null,
                mountsHostMcp ? mcp : null, "GEMINI.md", sharedHistory, options.MaxNativeHandoffCharacters, externalMcp);
            var workerId = "gemini:" + turnId + ":" + (retried ? "retry" : "initial");
            if (turn.GoalMailbox is not null && turn.GoalId is not null)
                yield return new CodingLaneNotice(turnId, turn.Lane.Name,
                    "Live goal inbox checkpoints are unavailable for this launch. Saved messages will be checked at the next goal turn.");
            GoalDelivery? initialDelivery = null;
            var inboxUnavailable = false;
            try
            {
                initialDelivery = await GoalMailboxBoundary.BeginAsync(turn.GoalMailbox, turn.GoalId,
                    turn.ConversationId, workerId, ct: ct, expectedLeaseToken: turn.GoalMessageLeaseToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { inboxUnavailable = true; }
            if (inboxUnavailable)
                yield return new CodingLaneNotice(turnId, turn.Lane.Name, "The goal inbox could not be checked; existing work continues and messages remain in the inbox.");
            if (initialDelivery is { } initial) prompt += "\n\n" + initial.ContextText;
            var stdinPayload = isAgy ? AntigravityCliProtocol.BuildUserInputEnvelope(prompt) : prompt;
            var psi = BuildStartInfo(executable, turn, resumeId, newSessionId, options.NativeAgents);
            // The per-launch settings file can hold environment values: delete it when this attempt ends.
            using var settingsLease = new NativeLaneSupport.TempConfigLease(isAgy || SystemSettingsPathInherited ? null : psi.EnvironmentVariables[SystemSettingsVariable]);
            var channel = Channel.CreateUnbounded<TurnEvent>(new UnboundedChannelOptions { SingleReader = true });
            var capturedTranscript = transcript;
            var capturedState = state;
            var capturedStderr = stderr;
            var capturedInitialDelivery = initialDelivery;
            var sessionPersisted = false;
            using var attemptLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pumpCt = attemptLifetime.Token;
            var pump = Task.Run(async () =>
            {
                IChildProcess? process = null;
                Process? diagnosticsProcess = null;
                ChildProcessLifetimeContainment? containment = null;
                NativeProcessHeartbeatMonitor? heartbeat = null;
                var initialAdmitted = false;
                var promptWriteAttempted = false;
                try
                {
                    foreach (var notice in await NativeLaneSupport.PrepareHttpEnvironmentAsync(psi, options.NativeAgents,
                        confined: !(mountsHostMcp && !turn.PlanMode), vault, pumpCt).ConfigureAwait(false))
                        channel.Writer.TryWrite(new CodingLaneNotice(turnId, turn.Lane.Name, notice));
                    process = ProcessStarter(NativeLaneSupport.ForLaunch(psi)) ?? throw new InvalidOperationException("The Gemini process did not start.");
                    diagnosticsProcess = process.AttachDiagnosticsProcess();
                    containment = diagnosticsProcess is null ? null : ChildProcessLifetimeContainment.Attach(diagnosticsProcess,
                        NativeLaneSupport.WorkloadKey(turn.RepositoryRoot, turn.ConversationId), logger);
                    heartbeat = NativeProcessHeartbeatMonitor.Start(diagnosticsProcess, turnId, channel.Writer, pumpCt);
                    process.ErrorLineReceived += line =>
                    {
                        if (line is null) return;
                        if (capturedStderr.Length < 64 * 1024) capturedStderr.AppendLine(line);
                        if (NativeLaneSupport.IsMcpDiagnostic(line))
                            channel.Writer.TryWrite(new CodingLaneNotice(turnId, turn.Lane.Name, NativeLaneSupport.DiagnosticNotice("Gemini: ", line)));
                    };
                    process.BeginErrorReadLine();
                    try
                    {
                        promptWriteAttempted = true;
                        await process.StandardInput.WriteAsync(stdinPayload).ConfigureAwait(false);
                        process.StandardInput.Close();
                    }
                    catch (IOException ex) { logger.LogDebug(ex, "Gemini closed stdin early."); }

                    using var killOnCancel = pumpCt.Register(() => { try { process.Kill(entireProcessTree: true); } catch { /* best effort */ } });
                    while (await process.StandardOutput.ReadLineAsync(pumpCt).ConfigureAwait(false) is { } line)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        JsonObject? evt;
                        try { evt = JsonNode.Parse(line) as JsonObject; }
                        catch (JsonException) { evt = null; }
                        if (evt is null) { logger.LogDebug("Gemini emitted a non-JSON line: {Line}", NativeLaneSupport.Truncate(line, 200)); continue; }
                        heartbeat?.RecordActivity();

                        var agyEvent = isAgy || evt.ContainsKey("event");
                        if (!initialAdmitted && capturedInitialDelivery is not null
                            && IsPromptAdmission(evt, agyEvent))
                        {
                            initialAdmitted = true;
                            await GoalMailboxBoundary.TryRecordAsync(turn.GoalMailbox!, capturedInitialDelivery, GoalDeliveryState.Delivered,
                                "Gemini produced a worker response after the complete goal context was written.").ConfigureAwait(false);
                            capturedTranscript.Add(ChatMessage.Text(ChatRole.User, capturedInitialDelivery.ContextText));
                        }

                        var pendingEvents = Channel.CreateUnbounded<TurnEvent>();
                        if (agyEvent)
                            HandleAgyEvent(evt, turnId, pendingEvents.Writer, capturedTranscript, capturedState, turn.ConversationId, turn.HostToolBridgeCapability);
                        else
                            HandleEvent(evt, turnId, pendingEvents.Writer, capturedTranscript, capturedState, turn.ConversationId, turn.HostToolBridgeCapability);

                        var confirmedSession = !string.IsNullOrWhiteSpace(capturedState.ConversationId)
                            ? capturedState.ConversationId
                            : (capturedState.SawInit ? newSessionId : null);
                        if (!sessionPersisted && !string.IsNullOrWhiteSpace(confirmedSession)
                            && !string.Equals(confirmedSession, storedSession, StringComparison.Ordinal))
                        {
                            sessionPersisted = true;
                            storedSession = confirmedSession;
                            await NativeLaneSupport.WriteStateAsync(conversations, logger, turn.ConversationId, SessionStateKey, confirmedSession, CancellationToken.None).ConfigureAwait(false);
                        }

                        persistedCount = await NativeLaneSupport.FlushAsync(sessions, turn.ConversationId, capturedTranscript,
                            persistedCount, pumpCt).ConfigureAwait(false);
                        while (pendingEvents.Reader.TryRead(out var progress)) await channel.Writer.WriteAsync(progress, pumpCt).ConfigureAwait(false);
                    }
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                    return process.ExitCode;
                }
                catch (OperationCanceledException) when (pumpCt.IsCancellationRequested)
                {
                    try { process?.Kill(entireProcessTree: true); } catch { /* best effort */ }
                    throw;
                }
                finally
                {
                    try
                    {
                        if (!initialAdmitted && capturedInitialDelivery is not null)
                            await GoalMailboxBoundary.TryRecordAsync(turn.GoalMailbox!, capturedInitialDelivery,
                                promptWriteAttempted ? GoalDeliveryState.Uncertain : GoalDeliveryState.Received,
                                promptWriteAttempted ? "Gemini prompt admission was not confirmed; inspect before retrying." : "Gemini did not receive any prompt bytes.").ConfigureAwait(false);
                        persistedCount = await NativeLaneSupport.FlushAsync(sessions, turn.ConversationId, capturedTranscript,
                            persistedCount, CancellationToken.None).ConfigureAwait(false);
                    }
                    finally
                    {
                        heartbeat?.Dispose();
                        containment?.Dispose();
                        diagnosticsProcess?.Dispose();
                        process?.Dispose();
                        channel.Writer.TryComplete();
                    }
                }
            }, CancellationToken.None);

            var readerCompleted = false;
            try
            {
                while (true)
                {
                    TurnEvent? evt = null;
                    try
                    {
                        if (!await channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false)) break;
                        if (!channel.Reader.TryRead(out evt)) continue;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    if (plans is not null && evt is ToolCallStarted toolStarted
                        && Planning.PlanTools.FromNativeTodoCall(toolStarted.ToolName, toolStarted.Input) is { } todo)
                    {
                        try { await plans.SetAsync(turn.ConversationId, todo, ct).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
                        {
                            logger.LogWarning("Could not mirror the Gemini CLI task list for {Conversation} ({Error}).", turn.ConversationId, ex.GetType().Name);
                        }
                    }
                    yield return evt!;
                }
                readerCompleted = true;
            }
            finally
            {
                if (!readerCompleted)
                {
                    // Detaching the consumer also stops and joins the owned CLI before repairing the durable receipts.
                    attemptLifetime.Cancel();
                    try { await pump.ConfigureAwait(false); } catch { /* terminal receipt is saved below */ }
                    await NativeLaneSupport.PersistAsync(conversations, sessions, logger, turn.ProfileId ?? options.ProfileId, turn.ConversationId,
                        presentation.Id, transcript, null, DateTime.UtcNow - started, CancellationToken.None, persistedCount).ConfigureAwait(false);
                }
            }

            try { exitCode = await pump.ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await NativeLaneSupport.PersistAsync(conversations, sessions, logger, turn.ProfileId ?? options.ProfileId, turn.ConversationId,
                    presentation.Id, transcript, null, DateTime.UtcNow - started, CancellationToken.None, persistedCount).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                state.Error ??= "Gemini could not run: " + ex.Message;
                state.FailureCategory ??= LlmErrorPolicy.Classify(ex);
            }

            var completed = state.TurnCompleted && state.Error is null;
            var finalSession = !string.IsNullOrWhiteSpace(state.ConversationId)
                ? state.ConversationId
                : (completed || state.SawInit ? newSessionId : null);
            if (!string.IsNullOrWhiteSpace(finalSession) && !string.Equals(finalSession, storedSession, StringComparison.Ordinal))
            {
                await NativeLaneSupport.WriteStateAsync(conversations, logger, turn.ConversationId, SessionStateKey, finalSession, ct).ConfigureAwait(false);
                storedSession = finalSession;
            }
            var canRetryFreshResume = isAgy
                ? !state.SawUserInput
                : !state.SawInit;
            if (!completed && resumeId is not null && !retried && canRetryFreshResume
                && state.FailureCategory is null && NativeLaneSupport.ClassifyCliFailure(state.Error) is null
                && !transcript.Any(m => m.Parts.OfType<ToolUsePart>().Any()))
            {
                logger.LogInformation("Gemini did not resume session {Session} for {Conversation}; starting a fresh session.", resumeId, turn.ConversationId);
                await NativeLaneSupport.WriteStateAsync(conversations, logger, turn.ConversationId, SessionStateKey, "", ct).ConfigureAwait(false);
                storedSession = "";
                resumeId = null;
                retried = true;
                continue;
            }
            break;
        }

        var duration = DateTime.UtcNow - started;
        var finalText = state.TurnCompleted && state.Error is null ? state.Assistant.ToString().Trim() is { Length: > 0 } t ? t : NativeLaneSupport.LastAssistantText(transcript) ?? "" : null;
        if (finalText is null)
        {
            var detail = stderr.Length > 0 ? NativeLaneSupport.Truncate(stderr.ToString().Trim(), 800) : null;
            var message = state.Error ?? (exitCode == 0 ? "Gemini exited without completing the turn." : $"Gemini exited with code {exitCode}.");
            if (detail is not null && !message.Contains(detail, StringComparison.Ordinal)) message += " " + detail;
            state.FailureCategory ??= NativeLaneSupport.ClassifyCliFailure(message);
            await NativeLaneSupport.PersistAsync(conversations, sessions, logger, turn.ProfileId ?? options.ProfileId, turn.ConversationId, presentation.Id, transcript, null, duration, ct, persistedCount).ConfigureAwait(false);
            yield return new TurnErrored(turnId, message, detail) { FailureCategory = state.FailureCategory };
            yield break;
        }

        await NativeLaneSupport.PersistAsync(conversations, sessions, logger, turn.ProfileId ?? options.ProfileId, turn.ConversationId, presentation.Id, transcript, finalText, duration, ct, persistedCount).ConfigureAwait(false);
        yield return new TurnCompleted(turnId, finalText, duration, ReplacesStreamedText: false);
    }

    internal static bool IsPromptAdmission(JsonObject evt, bool agyEvent)
    {
        if (agyEvent)
        {
            return (string?)evt["event"] switch
            {
                "step_update" when evt["step_update"] is JsonObject step =>
                    string.Equals((string?)step["step_type"], "agent_response", StringComparison.OrdinalIgnoreCase)
                    || string.Equals((string?)step["step_type"], "tool", StringComparison.OrdinalIgnoreCase),
                "result" when evt["result"] is JsonObject result =>
                    string.Equals((string?)result["status"], "SUCCESS", StringComparison.OrdinalIgnoreCase),
                _ => false,
            };
        }

        return (string?)evt["type"] switch
        {
            "message" => string.Equals((string?)evt["role"], "assistant", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty((string?)evt["content"]),
            "tool_use" or "tool_result" => true,
            "result" => string.Equals((string?)evt["status"], "success", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    internal sealed class ParseState
    {
        public string Model = "gemini";
        public string? ConversationId;
        public bool SawInit;
        public bool SawUserInput;
        public bool StreamedSinceLastTool;
        public bool EmittedStepUsage;
        public string? Error;
        public LlmFailureCategory? FailureCategory;
        public bool TurnCompleted;
        /// <summary>Assistant text since the last tool call; flushed to the transcript when a tool starts or the turn ends.</summary>
        public readonly StringBuilder Assistant = new();
        public readonly Dictionary<string, (string Name, DateTime StartedAt, JsonObject? Input)> Started = new(StringComparer.Ordinal);
    }

    /// <summary>Maps one <c>agy --output-format stream-json</c> event to turn events and transcript parts.</summary>
    internal static void HandleAgyEvent(JsonObject evt, string turnId, ChannelWriter<TurnEvent> writer, List<ChatMessage> transcript, ParseState state,
        string? conversationId = null, string? hostToolBridgeCapability = null)
    {
        switch ((string?)evt["event"])
        {
            case "init":
                state.SawInit = true;
                if ((string?)evt["conversation_id"] is { Length: > 0 } initConv) state.ConversationId = initConv;
                if ((string?)evt["init"]?["model"] is { Length: > 0 } initModel) state.Model = initModel;
                break;
            case "step_update":
                if (evt["step_update"] is not JsonObject step) break;
                if ((string?)step["conversation_id"] is { Length: > 0 } stepConv && string.IsNullOrWhiteSpace(state.ConversationId))
                    state.ConversationId = stepConv;
                if ((string?)step["model"] is { Length: > 0 } stepModel)
                    state.Model = stepModel;
                var stepType = (string?)step["step_type"];
                var stepState = (string?)step["state"];
                if (string.Equals(stepType, "user_input", StringComparison.OrdinalIgnoreCase))
                {
                    state.SawUserInput = true;
                    break;
                }
                if (string.Equals(stepType, "thinking", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(stepType, "thought", StringComparison.OrdinalIgnoreCase))
                {
                    var thoughtDelta = (string?)step["thinking_delta"] ?? (string?)step["thought_delta"] ?? (string?)step["text_delta"] ?? "";
                    if (thoughtDelta.Length > 0)
                        writer.TryWrite(new ReasoningChunk(turnId, thoughtDelta));
                    break;
                }
                if (string.Equals(stepType, "agent_response", StringComparison.OrdinalIgnoreCase))
                {
                    if (((string?)step["thinking_delta"] ?? (string?)step["thought_delta"]) is { Length: > 0 } thoughtDelta)
                        writer.TryWrite(new ReasoningChunk(turnId, thoughtDelta));
                    var delta = (string?)step["text_delta"] ?? "";
                    if (delta.Length > 0)
                    {
                        state.Assistant.Append(delta);
                        state.StreamedSinceLastTool = true;
                        writer.TryWrite(new TextChunk(turnId, delta));
                    }
                    if (string.Equals(stepState, "DONE", StringComparison.OrdinalIgnoreCase)
                        && step["usage"] is JsonObject stepUsage)
                    {
                        state.EmittedStepUsage = true;
                        writer.TryWrite(NativeLaneSupport.Usage(turnId, ProviderId, state.Model, new JsonObject
                        {
                            ["input_tokens"] = stepUsage["input_tokens"]?.DeepClone(),
                            ["output_tokens"] = stepUsage["output_tokens"]?.DeepClone(),
                            ["cached_input_tokens"] = stepUsage["cache_read_tokens"]?.DeepClone(),
                        }));
                    }
                    break;
                }
                if (string.Equals(stepType, "tool", StringComparison.OrdinalIgnoreCase))
                {
                    var stepIndex = step["step_index"]?.ToString() ?? Guid.NewGuid().ToString("N");
                    var toolId = "agy-step-" + stepIndex;
                    var info = step["tool_info"] as JsonObject;
                    var toolName = (string?)step["tool_name"] ?? (string?)info?["name"] ?? "agy.tool";
                    var input = info?["parameters"] as JsonObject ?? new JsonObject();
                    if (!state.Started.ContainsKey(toolId))
                    {
                        FlushAssistant(transcript, state);
                        state.StreamedSinceLastTool = false;
                        state.Started[toolId] = (toolName, DateTime.UtcNow, input.DeepClone() as JsonObject);
                        transcript.Add(new ChatMessage(ChatRole.Assistant, [new ToolUsePart(toolId, toolName, input.DeepClone() as JsonObject ?? new JsonObject())]));
                        writer.TryWrite(new ToolCallStarted(turnId, toolId, toolName, input.DeepClone() as JsonObject ?? new JsonObject()) { SideEffect = NativeToolSideEffects.Gemini(toolName) });
                    }
                    var isTerminalStep = string.Equals(stepState, "DONE", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(stepState, "ERROR", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(stepState, "FAILED", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(stepState, "CANCELLED", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(stepState, "CANCELED", StringComparison.OrdinalIgnoreCase);
                    if (isTerminalStep && state.Started.Remove(toolId, out var call))
                    {
                        var errorObj = info?["error"];
                        var isError = errorObj is not null
                            || !string.Equals(stepState, "DONE", StringComparison.OrdinalIgnoreCase);
                        var output = isError
                            ? (string?)errorObj?["message"] ?? (string?)info?["output"] ?? "Tool error"
                            : (string?)info?["output"] ?? "";
                        var hostEvidence = TryTakeHostBridgeEvidence(conversationId, hostToolBridgeCapability, call.Name, call.Input, output, isError);
                        transcript.Add(new ChatMessage(ChatRole.Tool, [new ToolResultPart(toolId, output, isError)]));
                        writer.TryWrite(new ToolCallCompleted(turnId, toolId, call.Name, output, isError, DateTime.UtcNow - call.StartedAt)
                        {
                            SideEffect = hostEvidence?.SideEffect ?? NativeToolSideEffects.Gemini(call.Name),
                            WasDispatched = hostEvidence?.WasDispatched ?? true,
                            LocalProcessCompleted = hostEvidence?.LocalProcessCompleted ?? false,
                            WorkspaceChangeObserved = hostEvidence?.WorkspaceChangeObserved ?? false,
                        });
                    }
                }
                break;
            case "result":
                if (evt["result"] is not JsonObject result) break;
                if ((string?)result["conversation_id"] is { Length: > 0 } resConv) state.ConversationId = resConv;
                if (string.Equals((string?)result["status"], "SUCCESS", StringComparison.OrdinalIgnoreCase))
                {
                    // If the CLI delivered the final answer only in the terminal result (no streamed deltas since the last tool), surface it.
                    if (!state.StreamedSinceLastTool
                        && (string?)result["response"] is { Length: > 0 } finalResponse)
                    {
                        state.Assistant.Append(finalResponse);
                        state.StreamedSinceLastTool = true;
                        writer.TryWrite(new TextChunk(turnId, finalResponse));
                    }
                    FlushAssistant(transcript, state);
                    state.TurnCompleted = true;
                    state.Error = null;
                    if (!state.EmittedStepUsage && result["usage"] is JsonObject usage)
                        writer.TryWrite(NativeLaneSupport.Usage(turnId, ProviderId, state.Model, new JsonObject
                        {
                            ["input_tokens"] = usage["input_tokens"]?.DeepClone(),
                            ["output_tokens"] = usage["output_tokens"]?.DeepClone(),
                            ["cached_input_tokens"] = usage["cache_read_tokens"]?.DeepClone(),
                        }));
                }
                else
                {
                    FlushAssistant(transcript, state);
                    state.Error = (string?)result["error"] ?? "Antigravity CLI reported that the turn failed.";
                    state.FailureCategory = NativeLaneSupport.ClassifyCliFailure(state.Error);
                }
                break;
        }
    }

    /// <summary>Maps one <c>gemini -o stream-json</c> event to turn events and transcript parts.</summary>
    internal static void HandleEvent(JsonObject evt, string turnId, ChannelWriter<TurnEvent> writer, List<ChatMessage> transcript, ParseState state,
        string? conversationId = null, string? hostToolBridgeCapability = null)
    {
        switch ((string?)evt["type"])
        {
            case "init":
                state.SawInit = true;
                if ((string?)evt["session_id"] is { Length: > 0 } initSession) state.ConversationId = initSession;
                if ((string?)evt["model"] is { Length: > 0 } model) state.Model = model;
                break;
            case "message":
                if (!string.Equals((string?)evt["role"], "assistant", StringComparison.OrdinalIgnoreCase)) break;
                var text = (string?)evt["content"] ?? "";
                if (text.Length == 0) break;
                state.Assistant.Append(text);
                state.StreamedSinceLastTool = true;
                writer.TryWrite(new TextChunk(turnId, text));
                break;
            case "tool_use":
                FlushAssistant(transcript, state);
                state.StreamedSinceLastTool = false;
                var id = (string?)evt["tool_id"] ?? Guid.NewGuid().ToString("N");
                var name = (string?)evt["tool_name"] ?? "gemini.tool";
                var input = evt["parameters"] as JsonObject ?? new JsonObject();
                state.Started[id] = (name, DateTime.UtcNow, input.DeepClone() as JsonObject);
                transcript.Add(new ChatMessage(ChatRole.Assistant, [new ToolUsePart(id, name, input)]));
                writer.TryWrite(new ToolCallStarted(turnId, id, name, input.DeepClone() as JsonObject ?? new JsonObject()) { SideEffect = NativeToolSideEffects.Gemini(name) });
                break;
            case "tool_result":
                var resultId = (string?)evt["tool_id"] ?? "";
                if (!state.Started.Remove(resultId, out var call)) break;
                var isError = string.Equals((string?)evt["status"], "error", StringComparison.OrdinalIgnoreCase);
                var output = isError
                    ? (string?)evt["error"]?["message"] ?? (string?)evt["output"] ?? "Tool error"
                    : (string?)evt["output"] ?? "";
                var hostEvidence = TryTakeHostBridgeEvidence(conversationId, hostToolBridgeCapability, call.Name, call.Input, output, isError);
                transcript.Add(new ChatMessage(ChatRole.Tool, [new ToolResultPart(resultId, output, isError)]));
                writer.TryWrite(new ToolCallCompleted(turnId, resultId, call.Name, output, isError, DateTime.UtcNow - call.StartedAt)
                {
                    SideEffect = hostEvidence?.SideEffect ?? NativeToolSideEffects.Gemini(call.Name),
                    WasDispatched = hostEvidence?.WasDispatched ?? true,
                    LocalProcessCompleted = hostEvidence?.LocalProcessCompleted ?? false,
                    WorkspaceChangeObserved = hostEvidence?.WorkspaceChangeObserved ?? false,
                });
                break;
            case "error":
                // Warnings (loop detection, recoverable API errors) are not turn failures; the result event decides.
                if (!string.Equals((string?)evt["severity"], "warning", StringComparison.OrdinalIgnoreCase))
                {
                    state.Error = (string?)evt["message"] ?? "Gemini reported an error.";
                    state.FailureCategory = NativeLaneSupport.ClassifyCliFailure(state.Error);
                }
                break;
            case "result":
                if (string.Equals((string?)evt["status"], "success", StringComparison.OrdinalIgnoreCase))
                {
                    if (!state.StreamedSinceLastTool
                        && (string?)evt["response"] is { Length: > 0 } finalResponse)
                    {
                        state.Assistant.Append(finalResponse);
                        state.StreamedSinceLastTool = true;
                        writer.TryWrite(new TextChunk(turnId, finalResponse));
                    }
                    FlushAssistant(transcript, state);
                    state.TurnCompleted = true;
                    state.Error = null;
                    if (evt["stats"] is JsonObject stats)
                        writer.TryWrite(NativeLaneSupport.Usage(turnId, ProviderId, state.Model, new JsonObject
                        {
                            ["input_tokens"] = stats["input_tokens"]?.DeepClone(),
                            ["output_tokens"] = stats["output_tokens"]?.DeepClone(),
                            ["cached_input_tokens"] = stats["cached"]?.DeepClone(),
                        }));
                }
                else
                {
                    FlushAssistant(transcript, state);
                    state.Error = (string?)evt["error"]?["message"] ?? "Gemini reported that the turn failed.";
                    state.FailureCategory = NativeLaneSupport.ClassifyCliFailure(state.Error);
                }
                break;
        }
    }

    private static NativeHostReceiptJournal.Evidence? TryTakeHostBridgeEvidence(
        string? conversationId, string? hostToolBridgeCapability, string toolName, JsonObject? input, string output, bool isError)
    {
        if (input is null || !NativeToolSideEffects.TryStripHostBridgePrefix(toolName, out var bridgeTool))
            return null;
        var rawResult = new JsonObject
        {
            ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = output } },
            ["isError"] = isError,
        };
        return NativeHostReceiptJournal.TryTake(conversationId, hostToolBridgeCapability, bridgeTool, input, rawResult, out var evidence, isError)
            ? evidence
            : null;
    }

    /// <summary>Moves buffered assistant text into the transcript; the buffer keeps the last segment for the final answer.</summary>
    private static void FlushAssistant(List<ChatMessage> transcript, ParseState state)
    {
        var text = state.Assistant.ToString().Trim();
        state.Assistant.Clear();
        if (text.Length == 0) return;
        transcript.Add(ChatMessage.Text(ChatRole.Assistant, text));
    }

    internal static string? ResolveExecutable()
    {
        try
        {
            return NativeCliCapabilities.ResolveExecutable(SubscriptionCliDiscovery.ResolveExecutableCandidates(SubscriptionCliCatalog.GeminiCliProvider));
        }
        catch { return null; }
    }

    internal static ProcessStartInfo BuildStartInfo(string executable, NativeLaneTurn turn, string? resumeId, string? newSessionId, NativeAgentOptions native)
    {
        if (AntigravityCliProtocol.IsAntigravityExecutable(executable))
        {
            var agyArgs = new List<string>
            {
                "--input-format", "stream-json",
                "--output-format", "stream-json",
            };
            if (turn.PlanMode)
            {
                // agy ignores --mode plan when --disable-slash-commands is set.
                agyArgs.Add("--mode");
                agyArgs.Add("plan");
            }
            else
            {
                agyArgs.Add("--disable-slash-commands");
                agyArgs.Add("--dangerously-skip-permissions");
            }
            foreach (var folder in turn.Attachments.Select(a => Path.GetDirectoryName(a.LocalPath)!).Distinct())
            {
                agyArgs.Add("--add-dir");
                agyArgs.Add(folder);
            }
            var agyModel = AntigravityCliProtocol.ResolveModelArgument(turn.Lane.Model);
            if (agyModel is not null) { agyArgs.Add("--model"); agyArgs.Add(agyModel); }
            if (!string.IsNullOrWhiteSpace(resumeId)) { agyArgs.Add("--conversation"); agyArgs.Add(resumeId); }

            var agyPsi = NativeLaneSupport.TurnStartInfo(executable, agyArgs, turn.RepositoryRoot);
            NativeLaneSupport.ScrubApiKeys(agyPsi.EnvironmentVariables);
            return agyPsi;
        }

        var args = new List<string> { "-o", "stream-json", "--approval-mode", turn.PlanMode ? "plan" : "yolo", "--skip-trust" };
        foreach (var folder in turn.Attachments.Select(a => Path.GetDirectoryName(a.LocalPath)!).Distinct()) { args.Add("--include-directories"); args.Add(folder); }
        var model = NormalizeModel(turn.Lane.Model);
        if (model is not null) { args.Add("-m"); args.Add(model); }
        if (!string.IsNullOrWhiteSpace(resumeId)) { args.Add("--resume"); args.Add(resumeId); }
        else if (!string.IsNullOrWhiteSpace(newSessionId)) { args.Add("--session-id"); args.Add(newSessionId); }
        // The prompt arrives on stdin; -p only switches the CLI to headless mode and is appended to stdin.
        args.Add("-p"); args.Add("Follow the instructions above.");

        var psi = NativeLaneSupport.TurnStartInfo(executable, args, turn.RepositoryRoot);
        NativeLaneSupport.ScrubApiKeys(psi.EnvironmentVariables);
        // The person's own system settings path wins; nothing is written that this launch would not use.
        var externalMcp = turn.PlanMode ? null : native.ExternalMcpServers;
        if (!SystemSettingsPathInherited
            && NativeLaneSupport.WriteGeminiSettings(native.McpServer, turn.RepositoryRoot, externalMcp, turn.ConversationId, turn.HostToolBridgeCapability) is { } settings)
            psi.EnvironmentVariables[SystemSettingsVariable] = settings;
        return psi;
    }

    /// <summary>Where Gemini CLI reads system settings; the runner mounts the vault bridge and external servers through it.</summary>
    internal const string SystemSettingsVariable = "GEMINI_CLI_SYSTEM_SETTINGS_PATH";

    private static bool SystemSettingsPathInherited => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(SystemSettingsVariable));

    /// <summary>"gemini-cli:default" means Gemini's own default; "gemini-cli:pro" / "gemini-cli:flash" or a full model id pins a model.</summary>
    internal static string? NormalizeModel(string model)
    {
        var value = model;
        var colon = value.IndexOf(':');
        if (colon >= 0) value = value[(colon + 1)..];
        value = value.Trim();
        return value.Length == 0 || value.Equals("default", StringComparison.OrdinalIgnoreCase) ? null : value;
    }
}
