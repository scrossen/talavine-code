using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Communication;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding.Native;
using SwarmCore.Coding.Routing;
using Xunit;

namespace SwarmCore.Coding.Tests;

public sealed class GrokBuildNativeLaneRunnerTests
{
    private static readonly CodingLane Lane = new("grok-build", GrokBuildNativeLaneRunner.ProviderId, "grok-cli:grok-4.7");

    private static NativeLaneTurn Turn(string model = "grok-cli:grok-4.7", bool planMode = false, CodingExecutionLimits? limits = null)
        => new("conv", "do X", Lane with { Model = model }, Path.GetTempPath(), "swarmcode-cli", false)
        {
            PlanMode = planMode,
            ExecutionLimits = limits,
        };

    [Theory]
    [InlineData("grok-cli:default", null)]
    [InlineData("grok-cli:grok-4.7", "grok-4.7")]
    [InlineData("grok-cli:grok-code-fast-1", "grok-code-fast-1")]
    [InlineData("grok-4.7", "grok-4.7")]
    public void Model_tag_maps_to_the_cli_model_argument(string model, string? expected)
        => Assert.Equal(expected, GrokBuildNativeLaneRunner.NormalizeModel(model));

    [Fact]
    public void Start_info_runs_headless_streaming_json_with_prompt_file_session_limits_and_scrubs_keys()
    {
        var promptFile = Path.Combine(Path.GetTempPath(), "prompt.txt");
        var psi = GrokBuildNativeLaneRunner.BuildStartInfo(
            Path.Combine(Path.GetTempPath(), "grok.exe"),
            Turn(limits: new CodingExecutionLimits { MaxIterations = 12 }),
            null, "sess-1", promptFile);
        var args = psi.ArgumentList.ToList();

        Assert.Equal("streaming-json", args[args.IndexOf("--output-format") + 1]);
        Assert.Equal(promptFile, args[args.IndexOf("--prompt-file") + 1]);
        Assert.Contains("--always-approve", args);
        Assert.DoesNotContain("--sandbox", args);
        Assert.DoesNotContain("--permission-mode", args);
        Assert.Equal("12", args[args.IndexOf("--max-turns") + 1]);
        Assert.Equal("grok-4.7", args[args.IndexOf("-m") + 1]);
        Assert.Equal("sess-1", args[args.IndexOf("--session-id") + 1]);
        Assert.DoesNotContain("--resume", args);

        // Explicitly seed API keys on the dictionary and verify ScrubApiKeys strips all Grok/xAI keys.
        psi.EnvironmentVariables["XAI_API_KEY"] = "secret-xai";
        psi.EnvironmentVariables["GROK_API_KEY"] = "secret-grok";
        psi.EnvironmentVariables["GROK_CODE_XAI_API_KEY"] = "secret-grok-code";
        NativeLaneSupport.ScrubApiKeys(psi.EnvironmentVariables);
        Assert.False(psi.EnvironmentVariables.ContainsKey("XAI_API_KEY"));
        Assert.False(psi.EnvironmentVariables.ContainsKey("GROK_API_KEY"));
        Assert.False(psi.EnvironmentVariables.ContainsKey("GROK_CODE_XAI_API_KEY"));

        var resumed = GrokBuildNativeLaneRunner.BuildStartInfo(
            Path.Combine(Path.GetTempPath(), "grok.exe"), Turn("grok-cli:default"), "sess-1", null, promptFile).ArgumentList.ToList();
        Assert.Equal("sess-1", resumed[resumed.IndexOf("--resume") + 1]);
        Assert.DoesNotContain("--session-id", resumed);
        Assert.DoesNotContain("-m", resumed);
    }

    [Fact]
    public void Plan_mode_enforces_plan_permission_mode_and_read_only_tools_without_always_approve()
    {
        var promptFile = Path.Combine(Path.GetTempPath(), "plan.txt");
        var args = GrokBuildNativeLaneRunner.BuildStartInfo(
            Path.Combine(Path.GetTempPath(), "grok.exe"), Turn(planMode: true), null, "sess-plan", promptFile).ArgumentList.ToList();

        Assert.DoesNotContain("--always-approve", args);
        Assert.Equal("plan", args[args.IndexOf("--permission-mode") + 1]);
        Assert.Equal(GrokBuildNativeLaneRunner.PlanModeTools, args[args.IndexOf("--tools") + 1]);
        Assert.Contains("--disable-web-search", args);
        Assert.Contains("--no-subagents", args);
    }

    [Fact]
    public void Streaming_json_events_become_turn_events_and_a_neutral_transcript()
    {
        string[] lines =
        [
            """{"type":"thought","data":"Checking the repo layout."}""",
            """{"type":"text","data":"Updating the file."}""",
            """{"type":"tool_call","toolCallId":"c1","toolName":"write_file","kind":"edit","status":"in_progress","rawInput":{"path":"a.txt","content":"hi"}}""",
            """{"type":"tool_call_update","toolCallId":"c1","status":"completed","rawOutput":"wrote a.txt"}""",
            """{"type":"tool_call","toolCallId":"c2","toolName":"run_terminal_cmd","kind":"execute","status":"in_progress","rawInput":{"command":"false"}}""",
            """{"type":"tool_call_update","toolCallId":"c2","status":"failed","error":"exit 1"}""",
            """{"type":"usage","model":"grok-4.7","usage":{"input_tokens":120,"output_tokens":35,"cache_read_input_tokens":40}}""",
            """{"type":"end","stopReason":"end_turn","sessionId":"grok-sess-99","text":"Done after tool."}""",
        ];

        var channel = Channel.CreateUnbounded<TurnEvent>();
        var transcript = new List<ChatMessage>();
        var state = new GrokBuildNativeLaneRunner.ParseState();
        foreach (var line in lines)
            GrokBuildNativeLaneRunner.HandleEvent((JsonObject)JsonNode.Parse(line)!, "t", channel.Writer, transcript, state);
        channel.Writer.Complete();

        var events = new List<TurnEvent>();
        while (channel.Reader.TryRead(out var e)) events.Add(e);

        Assert.True(state.TurnCompleted);
        Assert.True(state.SawProgress);
        Assert.Null(state.Error);
        Assert.Equal("grok-sess-99", state.SessionId);
        Assert.Equal("grok-4.7", state.Model);
        var reasoning = Assert.Single(events.OfType<ReasoningChunk>());
        Assert.Equal("Checking the repo layout.", reasoning.Delta);
        var started = events.OfType<ToolCallStarted>().ToList();
        Assert.Equal(["write_file", "run_terminal_cmd"], started.Select(s => s.ToolName));
        Assert.Equal(ToolSideEffect.WritesLocal, started[0].SideEffect);
        Assert.Equal(ToolSideEffect.Exec, started[1].SideEffect);
        var completed = events.OfType<ToolCallCompleted>().ToList();
        Assert.False(completed[0].IsError);
        Assert.Equal("wrote a.txt", completed[0].Result);
        Assert.True(completed[1].IsError);
        Assert.Equal("exit 1", completed[1].Result);
        var usage = Assert.Single(events.OfType<TurnUsageReported>());
        Assert.Equal(120, usage.InputTokens);
        Assert.Equal(35, usage.OutputTokens);
        // Final answer delivered only on `end` after a tool call must still be surfaced.
        Assert.Equal("Done after tool.", NativeLaneSupport.LastAssistantText(transcript));
        Assert.All(GrokBuildNativeLaneRunner.MutatingToolNames, n => Assert.Contains(n, CodingTurnOrchestrator.MutatingToolIds));
    }

    [Fact]
    public void Error_and_non_success_end_events_are_never_masked_as_success()
    {
        // Refusal -> ContentPolicy
        var refusalState = new GrokBuildNativeLaneRunner.ParseState();
        GrokBuildNativeLaneRunner.HandleEvent(
            (JsonObject)JsonNode.Parse("""{"type":"end","stopReason":"refusal","sessionId":"s1"}""")!,
            "t", Channel.CreateUnbounded<TurnEvent>().Writer, [], refusalState);
        Assert.False(refusalState.TurnCompleted);
        Assert.Equal(LlmFailureCategory.ContentPolicy, refusalState.FailureCategory);

        // Structured error object followed by end without stopReason:"error" must keep the error.
        var maskedState = new GrokBuildNativeLaneRunner.ParseState();
        var ch = Channel.CreateUnbounded<TurnEvent>();
        GrokBuildNativeLaneRunner.HandleEvent(
            (JsonObject)JsonNode.Parse("""{"type":"error","error":{"message":"Please run grok login"}}""")!,
            "t", ch.Writer, [], maskedState);
        GrokBuildNativeLaneRunner.HandleEvent(
            (JsonObject)JsonNode.Parse("""{"type":"end","stopReason":"end_turn"}""")!,
            "t", ch.Writer, [], maskedState);
        Assert.False(maskedState.TurnCompleted);
        Assert.False(maskedState.SawProgress);
        Assert.Contains("grok login", maskedState.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(LlmFailureCategory.AuthInvalid, maskedState.FailureCategory);

        // max_turns -> Timeout, unknown stopReason -> error
        var maxTurnsState = new GrokBuildNativeLaneRunner.ParseState();
        GrokBuildNativeLaneRunner.HandleEvent(
            (JsonObject)JsonNode.Parse("""{"type":"end","stopReason":"max_turns"}""")!,
            "t", Channel.CreateUnbounded<TurnEvent>().Writer, [], maxTurnsState);
        Assert.False(maxTurnsState.TurnCompleted);
        Assert.Equal(LlmFailureCategory.Timeout, maxTurnsState.FailureCategory);

        var unknownState = new GrokBuildNativeLaneRunner.ParseState();
        GrokBuildNativeLaneRunner.HandleEvent(
            (JsonObject)JsonNode.Parse("""{"type":"end","stopReason":"tool_error"}""")!,
            "t", Channel.CreateUnbounded<TurnEvent>().Writer, [], unknownState);
        Assert.False(unknownState.TurnCompleted);
        Assert.Contains("tool_error", unknownState.Error);
    }

    [Theory]
    [InlineData("accepted", GoalDeliveryState.Delivered)]
    [InlineData("no-start", GoalDeliveryState.Received)]
    [InlineData("unknown", GoalDeliveryState.Uncertain)]
    public async Task RunAsync_settles_goal_mailbox_deliveries_and_cleans_up_prompt_file(string scenario, GoalDeliveryState expected)
    {
        var mailbox = new FakeMailbox { Pending = true };
        var conversations = new FakeConversations();
        var sessions = new InMemoryAgentSessionStore();
        string? capturedPromptPath = null;
        string? capturedPromptContent = null;

        var runner = new GrokBuildNativeLaneRunner(conversations, sessions, Options.Create(new CodingOptions()), NullLogger<GrokBuildNativeLaneRunner>.Instance)
        {
            ExecutableResolver = () => Path.Combine(Path.GetTempPath(), "grok.exe"),
            ProcessStarter = psi =>
            {
                var idx = psi.ArgumentList.IndexOf("--prompt-file");
                capturedPromptPath = psi.ArgumentList[idx + 1];
                capturedPromptContent = File.ReadAllText(capturedPromptPath);
                if (scenario == "no-start") throw new IOException("Process never started");
                return new FakeChildProcess(scenario == "accepted"
                    ? """
                      {"type":"text","data":"All set."}
                      {"type":"end","stopReason":"end_turn","sessionId":"grok-s1"}
                      """
                    : "");
            },
        };

        var turn = Turn() with
        {
            GoalId = mailbox.GoalId,
            GoalMailbox = mailbox,
            GoalMessageLeaseToken = "lease-tok",
        };
        var events = new List<TurnEvent>();
        await foreach (var evt in runner.RunAsync(turn)) events.Add(evt);

        Assert.Equal([expected], mailbox.States);
        Assert.Contains(events.OfType<CodingLaneNotice>(), n => n.Message.Contains("Live goal inbox checkpoints are unavailable", StringComparison.Ordinal));
        Assert.NotNull(capturedPromptPath);
        Assert.False(File.Exists(capturedPromptPath)); // Temp prompt file must always be cleaned up.

        var savedState = await conversations.GetStateAsync("conv");
        if (expected == GoalDeliveryState.Delivered)
        {
            Assert.Contains("full goal inbox update", capturedPromptContent);
            Assert.Contains(await sessions.LoadAsync("conv"), m => m.Parts.OfType<TextPart>().Any(p => p.Text.Contains("full goal inbox update")));
            Assert.Single(events.OfType<TurnCompleted>());
            Assert.Equal("grok-s1", savedState[GrokBuildNativeLaneRunner.SessionStateKey]);
        }
        else
        {
            Assert.Single(events.OfType<TurnErrored>());
            // Failed initial launch must never persist a dead pre-generated session id.
            Assert.False(savedState.ContainsKey(GrokBuildNativeLaneRunner.SessionStateKey));
        }
    }

    [Fact]
    public async Task RunAsync_retries_fresh_session_when_resume_emits_a_json_error_event()
    {
        var conversations = new FakeConversations();
        await conversations.UpdateStateAsync("conv", new Dictionary<string, object> { [GrokBuildNativeLaneRunner.SessionStateKey] = "stale-sess" });
        var sessions = new InMemoryAgentSessionStore();
        var launches = new List<List<string>>();

        var runner = new GrokBuildNativeLaneRunner(conversations, sessions, Options.Create(new CodingOptions()), NullLogger<GrokBuildNativeLaneRunner>.Instance)
        {
            ExecutableResolver = () => Path.Combine(Path.GetTempPath(), "grok.exe"),
            ProcessStarter = psi =>
            {
                launches.Add(psi.ArgumentList.ToList());
                if (launches.Count == 1)
                {
                    return new FakeChildProcess("""{"type":"error","message":"session not found"}""", exitCode: 1);
                }
                return new FakeChildProcess(
                    """
                    {"type":"text","data":"Recovered on fresh session."}
                    {"type":"end","stopReason":"end_turn","sessionId":"fresh-sess-2"}
                    """);
            },
        };

        var events = new List<TurnEvent>();
        await foreach (var evt in runner.RunAsync(Turn())) events.Add(evt);

        Assert.Equal(2, launches.Count);
        Assert.Contains("--resume", launches[0]);
        Assert.Equal("stale-sess", launches[0][launches[0].IndexOf("--resume") + 1]);
        Assert.DoesNotContain("--resume", launches[1]);
        Assert.Contains("--session-id", launches[1]);
        var done = Assert.Single(events.OfType<TurnCompleted>());
        Assert.Equal("Recovered on fresh session.", done.FinalText);
        var state = await conversations.GetStateAsync("conv");
        Assert.Equal("fresh-sess-2", state[GrokBuildNativeLaneRunner.SessionStateKey]);
    }

    private sealed class FakeChildProcess(string output, int exitCode = 0) : IChildProcess
    {
        private StreamWriter? _stdin;
        public StreamWriter StandardInput => _stdin ??= new(new MemoryStream(), Encoding.UTF8);
        public StreamReader StandardOutput { get; } = new(new MemoryStream(Encoding.UTF8.GetBytes(output)));
        public StreamReader StandardError { get; } = new(new MemoryStream());
        public int Id => -1;
        public bool HasExited => true;
        public int ExitCode => exitCode;
        public event EventHandler? Exited { add { } remove { } }
        public event Action<string?>? OutputLineReceived { add { } remove { } }
        public event Action<string?>? ErrorLineReceived { add { } remove { } }
        public void BeginOutputReadLine() { }
        public void BeginErrorReadLine() { }
        public void Kill(bool entireProcessTree = false) { }
        public bool WaitForExit(TimeSpan timeout) => true;
        public Task WaitForExitAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Process? DiagnosticsProcess => null;
        public Process? AttachDiagnosticsProcess() => null;
        public void Dispose() { _stdin?.Dispose(); StandardOutput.Dispose(); StandardError.Dispose(); }
    }

    private sealed class FakeConversations : IConversationStore
    {
        private readonly Dictionary<string, object> _state = [];
        public Task<IReadOnlyDictionary<string, object>> GetStateAsync(string id, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, object>>(new Dictionary<string, object>(_state));
        public Task UpdateStateAsync(string id, IReadOnlyDictionary<string, object> changes, CancellationToken ct = default) { foreach (var item in changes) _state[item.Key] = item.Value; return Task.CompletedTask; }
        public Task<ChatTurnInfo> AppendUserTurnAsync(string id, string text, IReadOnlyList<TurnImageAttachment>? images = null, IReadOnlyList<TurnFileAttachment>? files = null, CancellationToken ct = default)
            => Task.FromResult(new ChatTurnInfo(Guid.NewGuid(), id, 1, text, null, null, null, DateTime.UtcNow, null));
        public Task CompleteAssistantTurnAsync(Guid id, string text, Guid? profile, TimeSpan duration, string? reasoningContent = null, CancellationToken ct = default, string? metadataJson = null) => Task.CompletedTask;
        public Task<ChatConversationInfo> GetOrCreateAsync(string id, string title, Guid? profileId = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ChatConversationInfo> CreateAsync(Guid? profileId = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ChatConversationInfo?> GetAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatConversationInfo>> ListRecentAsync(int take = 25, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> GetLatestIdAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatTurnInfo>> LoadTurnsAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenameAsync(string id, string title, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetPinnedAsync(string id, bool pinned, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeMailbox : IGoalMailbox, IGoalWorkerDeliverySink
    {
        public Guid GoalId { get; } = Guid.NewGuid();
        public volatile bool Pending;
        public List<GoalDeliveryState> States { get; } = [];
        public Task<GoalDelivery?> BeginDeliveryAsync(Guid goalId, string conversationId, string workerId, int maxCharacters = 16000, CancellationToken ct = default)
            => throw new InvalidOperationException("Must use private bound lease.");
        public Task<GoalDelivery?> BeginDeliveryForWorkerAsync(Guid goalId, string conversationId, string workerId, string expectedLeaseToken, int maxCharacters = 16000, CancellationToken ct = default)
        {
            Assert.Equal("lease-tok", expectedLeaseToken);
            if (!Pending) return Task.FromResult<GoalDelivery?>(null);
            Pending = false;
            GoalInboxMessage msg = new("m1", goalId, 1, GoalMessageKind.Idea, "full goal inbox update", new("ui", "ui", "user"), DateTimeOffset.UtcNow, GoalDeliveryState.Presenting, "d1");
            return Task.FromResult<GoalDelivery?>(new("d1", goalId, conversationId, workerId, [msg], GoalMessaging.FormatDelivery("d1", [msg])));
        }
        public Task RecordDeliveryAsync(string id, GoalDeliveryState state, string? detail = null, CancellationToken ct = default) { States.Add(state); return Task.CompletedTask; }
        public Task<GoalMailboxIdentity> GetIdentityAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<GoalContact>> ListAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GoalContact> RenameAsync(Guid id, string name, string handle, long revision, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GoalMessageThread> ReadAsync(Guid id, long afterSequence = 0, int take = 200, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GoalInboxMessage> SendAsync(Guid id, GoalMessageCommand message, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GoalReply> ReplyAsync(Guid id, string conversation, string delivery, string message, string text, GoalDeliveryState state, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
