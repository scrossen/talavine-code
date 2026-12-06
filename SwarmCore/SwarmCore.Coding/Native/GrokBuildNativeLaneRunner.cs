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
using SwarmCore.LlmRouting.Services;

namespace SwarmCore.Coding.Native;

/// <summary>
/// Runs the Grok Build CLI (<c>grok</c>) as a native coding agent in the repository, one CLI
/// session per conversation resumed across turns. <c>--output-format streaming-json</c> NDJSON
/// events become <see cref="TurnEvent"/>s and the turn is persisted in SwarmCore's neutral
/// transcript so another lane can continue from the receipts. Prompts are delivered via a
/// per-attempt <c>--prompt-file</c> (cleaned up when the attempt finishes) because Grok Build
/// headless mode does not read prompts from piped stdin. A session the CLI no longer knows is
/// forgotten and the turn retried once fresh; a cancelled turn keeps its receipts.
/// </summary>
public sealed class GrokBuildNativeLaneRunner(
    IConversationStore conversations,
    IAgentSessionStore sessions,
    IOptions<CodingOptions> coding,
    ILogger<GrokBuildNativeLaneRunner> logger,
    SwarmCore.Secrets.ISecretVault? vault = null,
    Planning.IConversationPlanStore? plans = null) : INativeLaneRunner
{
    public const string ProviderId = "GrokBuildNative";
    public const string SessionStateKey = "grokBuild.sessionId";

    /// <summary>Read-only built-in tool allowlist enforced in plan mode alongside <c>--permission-mode plan</c>.</summary>
    internal const string PlanModeTools = "read_file,list_dir,grep,glob";

    /// <summary>Grok Build CLI tool names that change the workspace; the orchestrator's mutation detection knows them.</summary>
    public static readonly string[] MutatingToolNames =
    [
        "write_file", "edit_file", "edit", "create_file", "apply_patch",
        "str_replace", "search_replace", "delete_file", "remove_file", "notebook_edit",
        "run_terminal_cmd", "bash", "shell", "execute_command",
    ];

    internal Func<string?> ExecutableResolver { get; init; } = ResolveExecutable;
    internal Func<ProcessStartInfo, IChildProcess> ProcessStarter { get; init; } = ChildProcessLauncher.Start;

    /// <summary>
    /// Grok Build offers sandbox profiles, but this host has not yet independently verified a
    /// workspace-write containment boundary on both Windows and macOS equivalent to its confined
    /// Claude and Codex lanes. Until verified, Grok Build is offered where native agents may run
    /// unconfined (Talavine Code).
    /// </summary>
    public bool SupportsContainment(NativeLaneContainment containment) => containment == NativeLaneContainment.Bypass;

    public bool Supports(CodingLane lane) => string.Equals(lane.Provider, ProviderId, StringComparison.OrdinalIgnoreCase);
    public string ModelCatalogProvider => SubscriptionCliCatalog.GrokCliProvider;

    /// <summary>Grok Build <c>--sandbox read-only</c> with a read-only <c>--tools</c> allowlist restricts turns to planning.</summary>
    public bool SupportsPlanMode => true;

    public async IAsyncEnumerable<TurnEvent> RunAsync(NativeLaneTurn turn, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var turnId = Guid.NewGuid().ToString("N");
        var started = DateTime.UtcNow;
        var options = coding.Value;
        if (turn.EffectiveContainment(options.NativeAgents) != NativeLaneContainment.Bypass)
        {
            yield return new TurnErrored(turnId, "Grok Build CLI confinement has not been verified for this host, so it does not run for this request.")
            { FailureCategory = LlmFailureCategory.ModelNotFound };
            yield break;
        }

        var executable = ExecutableResolver();
        if (executable is null)
        {
            yield return new TurnErrored(turnId, "Grok Build CLI executable (`grok`) was not found on this machine; install Grok Build and run `grok login` to use the native lane.")
            { FailureCategory = LlmFailureCategory.ModelNotFound };
            yield break;
        }

        var storedSession = await NativeLaneSupport.ReadStateAsync(conversations, logger, turn.ConversationId, SessionStateKey, ct).ConfigureAwait(false);
        var sharedHistory = await sessions.LoadAsync(turn.ConversationId, ct).ConfigureAwait(false);
        await sessions.AppendAsync(turn.ConversationId, ChatMessage.Text(ChatRole.User, turn.UserMessage), ct).ConfigureAwait(false);
        var presentation = turn.IsContinuation
            ? await conversations.AppendContinuationTurnAsync(turn.ConversationId, turn.UserMessage, ct).ConfigureAwait(false)
            : await conversations.AppendUserTurnAsync(turn.ConversationId, turn.UserMessage, ct: ct).ConfigureAwait(false);
        yield return new TurnStarted(turnId, turn.ReportedProfile(options).Id, turn.ReportedProfile(options).Name) { ConversationTurnId = presentation.Id };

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
            // Do not persist newSessionId before the CLI confirms progress so failed launches never leave a dead session id.
            var newSessionId = resumeId is null ? Guid.NewGuid().ToString() : null;

            // Grok Build reads repo .mcp.json and ~/.grok/config.toml rather than a per-launch CLI MCP flag;
            // pass mcp: null so the prompt does not advertise unmounted host-bridge tools.
            var prompt = NativeLaneSupport.BuildPrompt(turn, isFirstTurn: resumeId is null, mcp: null, "AGENTS.md", sharedHistory, options.MaxNativeHandoffCharacters);
            var workerId = "grok:" + turnId + ":" + (retried ? "retry" : "initial");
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

            var promptPath = NativeLaneSupport.WriteTempText("grok-prompt", ".txt", prompt);
            using var promptLease = new NativeLaneSupport.TempConfigLease(promptPath);
            var psi = BuildStartInfo(executable, turn, resumeId, newSessionId, promptPath);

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
                var processLaunched = false;
                try
                {
                    foreach (var notice in await NativeLaneSupport.PrepareHttpEnvironmentAsync(psi, options.NativeAgents,
                        confined: true, vault, pumpCt).ConfigureAwait(false))
                        channel.Writer.TryWrite(new CodingLaneNotice(turnId, turn.Lane.Name, notice));
                    process = ProcessStarter(NativeLaneSupport.ForLaunch(psi)) ?? throw new InvalidOperationException("The Grok Build process did not start.");
                    processLaunched = true;
                    diagnosticsProcess = process.AttachDiagnosticsProcess();
                    containment = diagnosticsProcess is null ? null : ChildProcessLifetimeContainment.Attach(diagnosticsProcess,
                        NativeLaneSupport.WorkloadKey(turn.RepositoryRoot, turn.ConversationId), logger);
                    heartbeat = NativeProcessHeartbeatMonitor.Start(diagnosticsProcess, turnId, channel.Writer, pumpCt);
                    process.ErrorLineReceived += line =>
                    {
                        if (line is null) return;
                        if (capturedStderr.Length < 64 * 1024) capturedStderr.AppendLine(line);
                        if (NativeLaneSupport.IsMcpDiagnostic(line))
                            channel.Writer.TryWrite(new CodingLaneNotice(turnId, turn.Lane.Name, NativeLaneSupport.DiagnosticNotice("Grok Build: ", line)));
                    };
                    process.BeginErrorReadLine();
                    try { process.StandardInput.Close(); }
                    catch (IOException ex) { logger.LogDebug(ex, "Grok Build closed stdin early."); }

                    using var killOnCancel = pumpCt.Register(() => { try { process.Kill(entireProcessTree: true); } catch { /* best effort */ } });
                    while (await process.StandardOutput.ReadLineAsync(pumpCt).ConfigureAwait(false) is { } line)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        JsonObject? evt;
                        try { evt = JsonNode.Parse(line) as JsonObject; }
                        catch (JsonException) { evt = null; }
                        if (evt is null) { logger.LogDebug("Grok Build emitted a non-JSON line: {Line}", NativeLaneSupport.Truncate(line, 200)); continue; }
                        heartbeat?.RecordActivity();

                        if (!initialAdmitted && capturedInitialDelivery is not null
                            && IsPromptAdmission(evt))
                        {
                            initialAdmitted = true;
                            await GoalMailboxBoundary.TryRecordAsync(turn.GoalMailbox!, capturedInitialDelivery, GoalDeliveryState.Delivered,
                                "Grok Build produced a worker response after the complete goal context was written.").ConfigureAwait(false);
                            capturedTranscript.Add(ChatMessage.Text(ChatRole.User, capturedInitialDelivery.ContextText));
                        }

                        var pendingEvents = Channel.CreateUnbounded<TurnEvent>();
                        HandleEvent(evt, turnId, pendingEvents.Writer, capturedTranscript, capturedState);

                        if (!sessionPersisted && capturedState.SawProgress)
                        {
                            var confirmedSession = !string.IsNullOrWhiteSpace(capturedState.SessionId)
                                ? capturedState.SessionId
                                : newSessionId;
                            if (!string.IsNullOrWhiteSpace(confirmedSession)
                                && !string.Equals(confirmedSession, storedSession, StringComparison.Ordinal))
                            {
                                sessionPersisted = true;
                                storedSession = confirmedSession;
                                await NativeLaneSupport.WriteStateAsync(conversations, logger, turn.ConversationId, SessionStateKey, confirmedSession, CancellationToken.None).ConfigureAwait(false);
                            }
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
                                processLaunched ? GoalDeliveryState.Uncertain : GoalDeliveryState.Received,
                                processLaunched ? "Grok Build prompt admission was not confirmed; inspect before retrying." : "Grok Build did not launch with the prompt.").ConfigureAwait(false);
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
                            logger.LogWarning("Could not mirror the Grok Build task list for {Conversation} ({Error}).", turn.ConversationId, ex.GetType().Name);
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
                state.Error ??= "Grok Build could not run: " + ex.Message;
                state.FailureCategory ??= LlmErrorPolicy.Classify(ex);
            }

            var completed = state.TurnCompleted && state.Error is null;
            var finalSession = state.SawProgress || completed
                ? (!string.IsNullOrWhiteSpace(state.SessionId) ? state.SessionId : newSessionId)
                : null;
            if (!string.IsNullOrWhiteSpace(finalSession) && !string.Equals(finalSession, storedSession, StringComparison.Ordinal))
            {
                await NativeLaneSupport.WriteStateAsync(conversations, logger, turn.ConversationId, SessionStateKey, finalSession, ct).ConfigureAwait(false);
                storedSession = finalSession;
            }

            if (!completed && resumeId is not null && !retried && !state.SawProgress
                && state.FailureCategory is null && NativeLaneSupport.ClassifyCliFailure(state.Error) is null
                && !transcript.Any(m => m.Parts.OfType<ToolUsePart>().Any()))
            {
                logger.LogInformation("Grok Build did not resume session {Session} for {Conversation}; starting a fresh session.", resumeId, turn.ConversationId);
                await NativeLaneSupport.WriteStateAsync(conversations, logger, turn.ConversationId, SessionStateKey, "", ct).ConfigureAwait(false);
                storedSession = "";
                resumeId = null;
                retried = true;
                continue;
            }
            break;
        }

        var duration = DateTime.UtcNow - started;
        var finalText = state.TurnCompleted && state.Error is null
            ? state.Assistant.ToString().Trim() is { Length: > 0 } t ? t : NativeLaneSupport.LastAssistantText(transcript) ?? ""
            : null;
        if (finalText is null)
        {
            var detail = stderr.Length > 0 ? NativeLaneSupport.Truncate(stderr.ToString().Trim(), 800) : null;
            var message = state.Error ?? (exitCode == 0 ? "Grok Build exited without completing the turn." : $"Grok Build exited with code {exitCode}.");
            if (detail is not null && !message.Contains(detail, StringComparison.Ordinal)) message += " " + detail;
            state.FailureCategory ??= NativeLaneSupport.ClassifyCliFailure(message);
            await NativeLaneSupport.PersistAsync(conversations, sessions, logger, turn.ProfileId ?? options.ProfileId, turn.ConversationId, presentation.Id, transcript, null, duration, ct, persistedCount).ConfigureAwait(false);
            yield return new TurnErrored(turnId, message, detail) { FailureCategory = state.FailureCategory };
            yield break;
        }

        await NativeLaneSupport.PersistAsync(conversations, sessions, logger, turn.ProfileId ?? options.ProfileId, turn.ConversationId, presentation.Id, transcript, finalText, duration, ct, persistedCount).ConfigureAwait(false);
        yield return new TurnCompleted(turnId, finalText, duration, ReplacesStreamedText: false);
    }

    internal static bool IsPromptAdmission(JsonObject evt)
    {
        var type = ReadString(evt, "type")?.ToLowerInvariant();
        return type switch
        {
            "text" => !string.IsNullOrEmpty(ReadString(evt, "data") ?? ReadString(evt, "text") ?? ReadString(evt, "content")),
            "thought" => !string.IsNullOrEmpty(ReadString(evt, "data") ?? ReadString(evt, "text") ?? ReadString(evt, "content")),
            "tool_call" or "tool_call_update" => true,
            "end" => IsSuccessStopReason((ReadString(evt, "stopReason") ?? ReadString(evt, "stop_reason") ?? "").Trim())
                && ReadErrorMessage(evt) is null,
            _ => false,
        };
    }

    internal sealed class ParseState
    {
        public string Model = "grok";
        public string? SessionId;
        /// <summary>True once the CLI emitted positive model/tool progress (never set on pure error events).</summary>
        public bool SawProgress;
        public bool StreamedSinceLastTool;
        public bool EmittedUsage;
        public string? Error;
        public LlmFailureCategory? FailureCategory;
        public bool TurnCompleted;
        public readonly StringBuilder Assistant = new();
        public readonly Dictionary<string, (string Name, string? Kind, DateTime StartedAt)> Started = new(StringComparer.Ordinal);
    }

    /// <summary>Maps one <c>grok --output-format streaming-json</c> NDJSON event to turn events and transcript parts.</summary>
    internal static void HandleEvent(JsonObject evt, string turnId, ChannelWriter<TurnEvent> writer, List<ChatMessage> transcript, ParseState state)
    {
        if ((ReadString(evt, "sessionId") ?? ReadString(evt, "session_id")) is { Length: > 0 } sid)
            state.SessionId = sid;
        if (ReadString(evt, "model") is { Length: > 0 } model)
            state.Model = model;

        switch (ReadString(evt, "type")?.ToLowerInvariant())
        {
            case "text":
            {
                var delta = ReadString(evt, "data") ?? ReadString(evt, "text") ?? ReadString(evt, "content") ?? "";
                if (delta.Length == 0) break;
                state.SawProgress = true;
                state.StreamedSinceLastTool = true;
                state.Assistant.Append(delta);
                writer.TryWrite(new TextChunk(turnId, delta));
                break;
            }
            case "thought":
            {
                var delta = ReadString(evt, "data") ?? ReadString(evt, "text") ?? ReadString(evt, "content") ?? "";
                if (delta.Length > 0)
                {
                    state.SawProgress = true;
                    writer.TryWrite(new ReasoningChunk(turnId, delta));
                }
                break;
            }
            case "tool_call":
            {
                state.SawProgress = true;
                var id = ReadString(evt, "toolCallId") ?? ReadString(evt, "tool_call_id") ?? ReadString(evt, "id") ?? Guid.NewGuid().ToString("N");
                var name = ReadToolName(evt) ?? "grok.tool";
                var kind = ReadString(evt, "kind");
                var input = ReadToolInput(evt);
                if (!state.Started.ContainsKey(id))
                {
                    FlushAssistant(transcript, state);
                    state.StreamedSinceLastTool = false;
                    state.Started[id] = (name, kind, DateTime.UtcNow);
                    transcript.Add(new ChatMessage(ChatRole.Assistant, [new ToolUsePart(id, name, input.DeepClone() as JsonObject ?? new JsonObject())]));
                    writer.TryWrite(new ToolCallStarted(turnId, id, name, input.DeepClone() as JsonObject ?? new JsonObject()) { SideEffect = NativeToolSideEffects.Grok(name, kind) });
                }
                if (IsTerminalToolStatus(ReadString(evt, "status"), out var isError))
                    CompleteToolCall(id, evt, isError, turnId, writer, transcript, state);
                break;
            }
            case "tool_call_update":
            {
                var id = ReadString(evt, "toolCallId") ?? ReadString(evt, "tool_call_id") ?? ReadString(evt, "id") ?? "";
                if (id.Length == 0) break;
                state.SawProgress = true;
                if (!state.Started.ContainsKey(id) && ReadToolName(evt) is { Length: > 0 } lateName)
                {
                    var kind = ReadString(evt, "kind");
                    var input = ReadToolInput(evt);
                    FlushAssistant(transcript, state);
                    state.StreamedSinceLastTool = false;
                    state.Started[id] = (lateName, kind, DateTime.UtcNow);
                    transcript.Add(new ChatMessage(ChatRole.Assistant, [new ToolUsePart(id, lateName, input.DeepClone() as JsonObject ?? new JsonObject())]));
                    writer.TryWrite(new ToolCallStarted(turnId, id, lateName, input.DeepClone() as JsonObject ?? new JsonObject()) { SideEffect = NativeToolSideEffects.Grok(lateName, kind) });
                }
                if (IsTerminalToolStatus(ReadString(evt, "status"), out var isError))
                    CompleteToolCall(id, evt, isError, turnId, writer, transcript, state);
                break;
            }
            case "usage":
            {
                if (TryBuildUsageNode(evt["usage"] as JsonObject ?? evt) is { } usage)
                {
                    state.EmittedUsage = true;
                    writer.TryWrite(NativeLaneSupport.Usage(turnId, ProviderId, state.Model, usage));
                }
                break;
            }
            case "error":
            {
                state.Error = ReadErrorMessage(evt) ?? "Grok Build reported an error.";
                state.FailureCategory = NativeLaneSupport.ClassifyCliFailure(state.Error);
                break;
            }
            case "end":
            {
                FlushAssistant(transcript, state);
                var stopReason = (ReadString(evt, "stopReason") ?? ReadString(evt, "stop_reason") ?? "").Trim();
                if (!state.EmittedUsage && TryBuildUsageNode(evt["usage"] as JsonObject ?? evt) is { } endUsage)
                {
                    state.EmittedUsage = true;
                    writer.TryWrite(NativeLaneSupport.Usage(turnId, ProviderId, state.Model, endUsage));
                }

                if (stopReason.Equals("refusal", StringComparison.OrdinalIgnoreCase))
                {
                    state.Error = ReadErrorMessage(evt) ?? "Grok Build declined the request (refusal).";
                    state.FailureCategory = LlmFailureCategory.ContentPolicy;
                }
                else if (stopReason.Equals("cancelled", StringComparison.OrdinalIgnoreCase)
                         || stopReason.Equals("canceled", StringComparison.OrdinalIgnoreCase))
                {
                    state.Error = ReadErrorMessage(evt) ?? "Grok Build cancelled the turn.";
                }
                else if (stopReason.Equals("max_turns", StringComparison.OrdinalIgnoreCase)
                         || stopReason.Equals("max_tokens", StringComparison.OrdinalIgnoreCase))
                {
                    state.Error ??= ReadErrorMessage(evt) ?? $"Grok Build stopped early ({stopReason}).";
                    state.FailureCategory ??= LlmFailureCategory.Timeout;
                }
                else if (stopReason.Equals("error", StringComparison.OrdinalIgnoreCase))
                {
                    state.Error ??= ReadErrorMessage(evt) ?? "Grok Build ended with an error.";
                    state.FailureCategory ??= NativeLaneSupport.ClassifyCliFailure(state.Error);
                }
                else if (!IsSuccessStopReason(stopReason))
                {
                    state.Error ??= ReadErrorMessage(evt) ?? $"Grok Build ended the turn with {stopReason}.";
                    state.FailureCategory ??= NativeLaneSupport.ClassifyCliFailure(state.Error);
                }
                else if (state.Error is not null || ReadErrorMessage(evt) is not null)
                {
                    // Preserve any earlier error event rather than masking it as success.
                    state.Error ??= ReadErrorMessage(evt);
                    state.FailureCategory ??= NativeLaneSupport.ClassifyCliFailure(state.Error);
                }
                else
                {
                    // If the CLI delivered the final answer only on `end` (nothing streamed since the last tool), surface it.
                    if (!state.StreamedSinceLastTool
                        && (ReadString(evt, "text") ?? ReadString(evt, "response")) is { Length: > 0 } finalResponse)
                    {
                        state.Assistant.Append(finalResponse);
                        state.StreamedSinceLastTool = true;
                        writer.TryWrite(new TextChunk(turnId, finalResponse));
                        FlushAssistant(transcript, state);
                    }
                    state.SawProgress = true;
                    state.TurnCompleted = true;
                }
                break;
            }
        }
    }

    private static bool IsSuccessStopReason(string stopReason)
        => stopReason.Length == 0
           || stopReason.Equals("end_turn", StringComparison.OrdinalIgnoreCase)
           || stopReason.Equals("stop", StringComparison.OrdinalIgnoreCase)
           || stopReason.Equals("complete", StringComparison.OrdinalIgnoreCase)
           || stopReason.Equals("completed", StringComparison.OrdinalIgnoreCase)
           || stopReason.Equals("success", StringComparison.OrdinalIgnoreCase);

    private static string? ReadToolName(JsonObject evt)
        => ReadString(evt, "toolName")
           ?? ReadString(evt, "tool_name")
           ?? ReadString(evt, "name")
           ?? ReadString(evt, "title");

    private static JsonObject ReadToolInput(JsonObject evt)
        => evt["rawInput"] as JsonObject
           ?? evt["input"] as JsonObject
           ?? evt["arguments"] as JsonObject
           ?? new JsonObject();

    private static string? ReadErrorMessage(JsonObject evt)
    {
        if (evt["error"] is JsonObject errObj)
        {
            var nested = ReadString(errObj, "message")
                         ?? ReadString(errObj, "detail")
                         ?? ReadString(errObj, "error");
            if (!string.IsNullOrWhiteSpace(nested)) return nested;
        }
        return ReadString(evt, "message")
               ?? ReadString(evt, "error")
               ?? ReadString(evt, "data");
    }

    private static void CompleteToolCall(
        string id, JsonObject evt, bool isError, string turnId, ChannelWriter<TurnEvent> writer, List<ChatMessage> transcript, ParseState state)
    {
        if (!state.Started.Remove(id, out var call)) return;
        var output = isError
            ? ReadString(evt, "error") ?? (evt["error"] is JsonObject errObj ? ReadString(errObj, "message") : null)
              ?? NativeLaneSupport.FlattenContent(evt["rawOutput"] ?? evt["output"] ?? evt["content"])
            : NativeLaneSupport.FlattenContent(evt["rawOutput"] ?? evt["output"] ?? evt["content"]);
        if (isError && string.IsNullOrWhiteSpace(output)) output = "Tool error";
        transcript.Add(new ChatMessage(ChatRole.Tool, [new ToolResultPart(id, output, isError)]));
        writer.TryWrite(new ToolCallCompleted(turnId, id, call.Name, output, isError, DateTime.UtcNow - call.StartedAt)
        { SideEffect = NativeToolSideEffects.Grok(call.Name, call.Kind) });
    }

    private static bool IsTerminalToolStatus(string? status, out bool isError)
    {
        isError = false;
        if (string.IsNullOrWhiteSpace(status)) return false;
        switch (status.Trim().ToLowerInvariant())
        {
            case "completed" or "succeeded" or "success" or "done":
                return true;
            case "failed" or "error" or "cancelled" or "canceled" or "rejected" or "denied":
                isError = true;
                return true;
            default:
                return false;
        }
    }

    private static JsonObject? TryBuildUsageNode(JsonObject? source)
    {
        if (source is null) return null;
        var input = source["input_tokens"] ?? source["inputTokens"] ?? source["prompt_tokens"];
        var output = source["output_tokens"] ?? source["outputTokens"] ?? source["completion_tokens"];
        if (input is null && output is null) return null;
        return new JsonObject
        {
            ["input_tokens"] = input?.DeepClone(),
            ["output_tokens"] = output?.DeepClone(),
            ["cached_input_tokens"] = (source["cache_read_input_tokens"] ?? source["cached_input_tokens"] ?? source["cachedInputTokens"])?.DeepClone(),
        };
    }

    private static string? ReadString(JsonObject obj, string key)
        => obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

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
            return NativeCliCapabilities.ResolveExecutable(SubscriptionCliDiscovery.ResolveExecutableCandidates(SubscriptionCliCatalog.GrokCliProvider));
        }
        catch { return null; }
    }

    internal static ProcessStartInfo BuildStartInfo(
        string executable, NativeLaneTurn turn, string? resumeId, string? newSessionId, string promptFilePath)
    {
        var args = new List<string>
        {
            "--output-format", "streaming-json",
            "--prompt-file", promptFilePath,
        };

        if (turn.PlanMode)
        {
            args.Add("--permission-mode");
            args.Add("plan");
            if (!OperatingSystem.IsWindows())
            {
                args.Add("--sandbox");
                args.Add("read-only");
            }
            args.Add("--tools");
            args.Add(PlanModeTools);
            args.Add("--disable-web-search");
            args.Add("--no-subagents");
        }
        else
        {
            args.Add("--always-approve");
        }

        foreach (var folder in turn.Attachments.Select(a => Path.GetDirectoryName(a.LocalPath)!).Distinct())
        {
            args.Add("--add-dir");
            args.Add(folder);
        }

        if (turn.ExecutionLimits?.MaxIterations is > 0 and var maxTurns)
        {
            args.Add("--max-turns");
            args.Add(maxTurns.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var model = NormalizeModel(turn.Lane.Model);
        if (model is not null) { args.Add("-m"); args.Add(model); }
        if (!string.IsNullOrWhiteSpace(resumeId)) { args.Add("--resume"); args.Add(resumeId); }
        else if (!string.IsNullOrWhiteSpace(newSessionId)) { args.Add("--session-id"); args.Add(newSessionId); }

        var psi = NativeLaneSupport.TurnStartInfo(executable, args, turn.RepositoryRoot);
        NativeLaneSupport.ScrubApiKeys(psi.EnvironmentVariables);
        return psi;
    }

    /// <summary>"grok-cli:default" lets Grok Build choose its default; "grok-cli:grok-4.7" or a concrete model id pins it.</summary>
    internal static string? NormalizeModel(string model)
    {
        var value = model;
        var colon = value.IndexOf(':');
        if (colon >= 0) value = value[(colon + 1)..];
        value = value.Trim();
        return value.Length == 0 || value.Equals("default", StringComparison.OrdinalIgnoreCase) ? null : value;
    }
}
