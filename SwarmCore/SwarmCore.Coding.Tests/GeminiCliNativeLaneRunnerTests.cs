using System.Diagnostics;
using System.Text;
using System.Text.Json;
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

public sealed class GeminiCliNativeLaneRunnerTests
{
    private static readonly CodingLane Lane = new("gemini-cli", GeminiCliNativeLaneRunner.ProviderId, "gemini-cli:pro");

    private static NativeLaneTurn Turn(string model = "gemini-cli:pro", bool planMode = false)
        => new("conv", "do X", Lane with { Model = model }, Path.GetTempPath(), "swarmcode-cli", false) { PlanMode = planMode };

    [Theory]
    [InlineData("gemini-cli:default", null)]
    [InlineData("gemini-cli:pro", "pro")]
    [InlineData("gemini-cli:flash", "flash")]
    [InlineData("gemini-cli:gemini-3-pro", "gemini-3-pro")]
    public void Model_tag_maps_to_the_cli_model_argument(string model, string? expected)
        => Assert.Equal(expected, GeminiCliNativeLaneRunner.NormalizeModel(model));

    [Fact]
    public void Start_info_runs_headless_stream_json_with_auto_approval_and_a_chosen_session()
    {
        var args = GeminiCliNativeLaneRunner.BuildStartInfo(Path.Combine(Path.GetTempPath(), "gemini.exe"), Turn(), null, "sess-1", new NativeAgentOptions()).ArgumentList.ToList();
        Assert.Contains("stream-json", args);
        Assert.Equal("yolo", args[args.IndexOf("--approval-mode") + 1]);
        Assert.Equal("pro", args[args.IndexOf("-m") + 1]);
        Assert.Equal("sess-1", args[args.IndexOf("--session-id") + 1]);
        Assert.DoesNotContain("--resume", args);

        var resumed = GeminiCliNativeLaneRunner.BuildStartInfo(Path.Combine(Path.GetTempPath(), "gemini.exe"), Turn(), "sess-1", null, new NativeAgentOptions()).ArgumentList.ToList();
        Assert.Equal("sess-1", resumed[resumed.IndexOf("--resume") + 1]);
        Assert.DoesNotContain("--session-id", resumed);
    }

    [Fact]
    public void Stream_json_events_become_turn_events_and_attach_host_bridge_journal_evidence()
    {
        const string capability = "cap-gem-1";
        using var scope = NativeHostReceiptJournal.Begin("conv", capability);
        var bridgeInput = JsonSerializer.SerializeToElement(new { name = "test" });
        NativeHostReceiptJournal.Record("conv", capability, "notebook_edit", bridgeInput,
            new HostToolResult("updated cell", [], false)
            {
                WasDispatched = true,
                LocalProcessCompleted = true,
                SideEffect = ToolSideEffect.WritesLocal,
                WorkspaceChangeObserved = true,
            });

        string[] lines =
        [
            """{"type":"init","session_id":"s","model":"gemini-3-pro"}""",
            """{"type":"message","role":"user","content":"do X"}""",
            """{"type":"message","role":"assistant","content":"Creating the file.","delta":true}""",
            """{"type":"tool_use","tool_name":"write_file","tool_id":"t1","parameters":{"file_path":"a.txt","content":"hi"}}""",
            """{"type":"tool_result","tool_id":"t1","status":"success","output":"ok"}""",
            """{"type":"tool_use","tool_name":"swarmcode__notebook_edit","tool_id":"t_bridge","parameters":{"name":"test"}}""",
            """{"type":"tool_result","tool_id":"t_bridge","status":"success","output":"updated cell"}""",
            """{"type":"tool_use","tool_name":"run_shell_command","tool_id":"t2","parameters":{"command":"false"}}""",
            """{"type":"tool_result","tool_id":"t2","status":"error","error":{"type":"EXEC","message":"exit 1"}}""",
            """{"type":"result","status":"success","response":"Done after tools.","stats":{"total_tokens":30,"input_tokens":20,"output_tokens":10,"cached":5}}""",
        ];
        var channel = Channel.CreateUnbounded<TurnEvent>();
        var transcript = new List<ChatMessage>();
        var state = new GeminiCliNativeLaneRunner.ParseState();
        foreach (var line in lines)
            GeminiCliNativeLaneRunner.HandleEvent((JsonObject)JsonNode.Parse(line)!, "t", channel.Writer, transcript, state, "conv", capability);
        channel.Writer.Complete();
        var events = new List<TurnEvent>();
        while (channel.Reader.TryRead(out var e)) events.Add(e);

        Assert.True(state.TurnCompleted);
        Assert.Null(state.Error);
        Assert.Equal("gemini-3-pro", state.Model);
        Assert.Equal("s", state.ConversationId);
        Assert.Equal(["write_file", "swarmcode__notebook_edit", "run_shell_command"], events.OfType<ToolCallStarted>().Select(s => s.ToolName));
        var completed = events.OfType<ToolCallCompleted>().ToList();
        Assert.False(completed[0].IsError);
        Assert.True(completed[1].LocalProcessCompleted);
        Assert.True(completed[1].WorkspaceChangeObserved);
        Assert.Equal(ToolSideEffect.WritesLocal, completed[1].SideEffect);
        Assert.True(completed[2].IsError);
        Assert.Equal("exit 1", completed[2].Result);
        var usage = Assert.Single(events.OfType<TurnUsageReported>());
        Assert.Equal(20, usage.InputTokens);
        Assert.Equal("Done after tools.", NativeLaneSupport.LastAssistantText(transcript));
        Assert.All(GeminiCliNativeLaneRunner.MutatingToolNames, n => Assert.Contains(n, CodingTurnOrchestrator.MutatingToolIds));
        Assert.Contains("swarmcode__notebook_edit", CodingTurnOrchestrator.MutatingToolIds);
    }

    [Fact]
    public void Failed_result_is_an_error_and_warnings_are_not()
    {
        var channel = Channel.CreateUnbounded<TurnEvent>();
        var transcript = new List<ChatMessage>();
        var state = new GeminiCliNativeLaneRunner.ParseState();
        GeminiCliNativeLaneRunner.HandleEvent((JsonObject)JsonNode.Parse("""{"type":"error","severity":"warning","message":"Loop detected"}""")!, "t", channel.Writer, transcript, state);
        Assert.Null(state.Error);
        GeminiCliNativeLaneRunner.HandleEvent((JsonObject)JsonNode.Parse("""{"type":"result","status":"error","error":{"type":"Auth","message":"401 Unauthorized"}}""")!, "t", channel.Writer, transcript, state);
        Assert.False(state.TurnCompleted);
        Assert.Contains("401", state.Error);
        Assert.Equal(LlmFailureCategory.AuthInvalid, state.FailureCategory);
    }

    [Fact]
    public void Antigravity_start_info_uses_stream_json_stdin_and_conversation_resume()
    {
        var agy = Path.Combine(Path.GetTempPath(), "agy.exe");
        var freshPsi = GeminiCliNativeLaneRunner.BuildStartInfo(agy, Turn("gemini-cli:gemini-4-neon-high"), null, "ignored", new NativeAgentOptions());
        var freshArgs = freshPsi.ArgumentList.ToList();
        Assert.Equal("stream-json", freshArgs[freshArgs.IndexOf("--input-format") + 1]);
        Assert.Equal("stream-json", freshArgs[freshArgs.IndexOf("--output-format") + 1]);
        Assert.Contains("--dangerously-skip-permissions", freshArgs);
        Assert.Contains("--disable-slash-commands", freshArgs);
        Assert.Equal("gemini-4-neon-high", freshArgs[freshArgs.IndexOf("--model") + 1]);
        Assert.DoesNotContain("--session-id", freshArgs);
        Assert.DoesNotContain("--conversation", freshArgs);
        Assert.False(freshPsi.Environment.ContainsKey(GeminiCliNativeLaneRunner.SystemSettingsVariable));

        var aliasArgs = GeminiCliNativeLaneRunner.BuildStartInfo(agy, Turn("gemini-cli:pro"), "conv-42", null, new NativeAgentOptions()).ArgumentList.ToList();
        Assert.DoesNotContain("--model", aliasArgs);
        Assert.Equal("conv-42", aliasArgs[aliasArgs.IndexOf("--conversation") + 1]);
    }

    [Fact]
    public void Antigravity_stream_json_events_become_turn_events_and_surface_post_tool_final_response()
    {
        string[] lines =
        [
            """{"event":"init","conversation_id":"agy-conv-1","init":{"model":"gemini-3.8-flash-low","cwd":"C:\\repo"}}""",
            """{"event":"step_update","step_update":{"conversation_id":"agy-conv-1","step_index":0,"state":"DONE","step_type":"user_input"}}""",
            """{"event":"step_update","step_update":{"conversation_id":"agy-conv-1","step_index":1,"state":"ACTIVE","step_type":"agent_response","text_delta":"Checking file."}}""",
            """{"event":"step_update","step_update":{"conversation_id":"agy-conv-1","step_index":2,"state":"ACTIVE","step_type":"tool","tool_name":"write_to_file","tool_info":{"name":"write_to_file","parameters":{"Path":"a.txt"}}}}""",
            """{"event":"step_update","step_update":{"conversation_id":"agy-conv-1","step_index":2,"state":"DONE","step_type":"tool","tool_name":"write_to_file","tool_info":{"name":"write_to_file","parameters":{"Path":"a.txt"},"output":"wrote a.txt"}}}""",
            """{"event":"step_update","step_update":{"conversation_id":"agy-conv-1","step_index":3,"state":"ACTIVE","step_type":"tool","tool_name":"run_command","tool_info":{"name":"run_command","parameters":{"CommandLine":"Get-ChildItem"}}}}""",
            """{"event":"step_update","step_update":{"conversation_id":"agy-conv-1","step_index":3,"state":"ERROR","step_type":"tool","tool_name":"run_command","tool_info":{"name":"run_command","parameters":{"CommandLine":"Get-ChildItem"},"error":{"type":"TOOL_ERROR","message":"permission denied"}}}}""",
            """{"event":"result","result":{"conversation_id":"agy-conv-1","status":"SUCCESS","response":"Final summary after tool.","usage":{"input_tokens":100,"output_tokens":20,"cache_read_tokens":30}}}""",
        ];

        var channel = Channel.CreateUnbounded<TurnEvent>();
        var transcript = new List<ChatMessage>();
        var state = new GeminiCliNativeLaneRunner.ParseState();
        foreach (var line in lines)
            GeminiCliNativeLaneRunner.HandleAgyEvent((JsonObject)JsonNode.Parse(line)!, "t", channel.Writer, transcript, state);
        channel.Writer.Complete();

        var events = new List<TurnEvent>();
        while (channel.Reader.TryRead(out var e)) events.Add(e);

        Assert.True(state.TurnCompleted);
        Assert.True(state.SawInit);
        Assert.True(state.SawUserInput);
        Assert.Empty(state.Started); // Both DONE and ERROR tool steps must settle out of state.Started.
        Assert.Equal("agy-conv-1", state.ConversationId);
        var completed = events.OfType<ToolCallCompleted>().ToList();
        Assert.Equal(2, completed.Count);
        Assert.False(completed[0].IsError);
        Assert.True(completed[1].IsError);
        Assert.Equal("permission denied", completed[1].Result);
        Assert.Equal("Final summary after tool.", NativeLaneSupport.LastAssistantText(transcript));
    }

    [Fact]
    public void Plan_mode_uses_plan_flags_and_scrubs_gemini_and_vertex_keys()
    {
        var planTurn = Turn(planMode: true);

        var geminiPsi = GeminiCliNativeLaneRunner.BuildStartInfo(
            Path.Combine(Path.GetTempPath(), "gemini.exe"), planTurn, null, "sess-plan", new NativeAgentOptions());
        var geminiArgs = geminiPsi.ArgumentList.ToList();
        Assert.Equal("plan", geminiArgs[geminiArgs.IndexOf("--approval-mode") + 1]);

        geminiPsi.EnvironmentVariables["GEMINI_API_KEY"] = "secret-1";
        geminiPsi.EnvironmentVariables["GOOGLE_API_KEY"] = "secret-2";
        geminiPsi.EnvironmentVariables["GOOGLE_AI_API_KEY"] = "secret-3";
        geminiPsi.EnvironmentVariables["GOOGLE_GENAI_USE_VERTEXAI"] = "true";
        geminiPsi.EnvironmentVariables["GOOGLE_CLOUD_PROJECT"] = "proj";
        NativeLaneSupport.ScrubApiKeys(geminiPsi.EnvironmentVariables);
        Assert.False(geminiPsi.EnvironmentVariables.ContainsKey("GEMINI_API_KEY"));
        Assert.False(geminiPsi.EnvironmentVariables.ContainsKey("GOOGLE_API_KEY"));
        Assert.False(geminiPsi.EnvironmentVariables.ContainsKey("GOOGLE_AI_API_KEY"));
        Assert.False(geminiPsi.EnvironmentVariables.ContainsKey("GOOGLE_GENAI_USE_VERTEXAI"));
        Assert.False(geminiPsi.EnvironmentVariables.ContainsKey("GOOGLE_CLOUD_PROJECT"));

        var agyPsi = GeminiCliNativeLaneRunner.BuildStartInfo(
            Path.Combine(Path.GetTempPath(), "agy.exe"), planTurn, null, null, new NativeAgentOptions());
        var agyArgs = agyPsi.ArgumentList.ToList();
        Assert.Equal("plan", agyArgs[agyArgs.IndexOf("--mode") + 1]);
        Assert.DoesNotContain("--dangerously-skip-permissions", agyArgs);
        Assert.DoesNotContain("--disable-slash-commands", agyArgs);
    }

    [Theory]
    [InlineData("accepted", GoalDeliveryState.Delivered)]
    [InlineData("no-start", GoalDeliveryState.Received)]
    [InlineData("unknown", GoalDeliveryState.Uncertain)]
    public async Task RunAsync_settles_goal_mailbox_deliveries_and_skips_unmounted_mcp_on_agy(string scenario, GoalDeliveryState expected)
    {
        var mailbox = new FakeMailbox { Pending = true };
        var conversations = new FakeConversations();
        var sessions = new InMemoryAgentSessionStore();
        FakeChildProcess? launched = null;

        // Include a Required HTTP external MCP server with missing secret; agy/plan mode must stay confined and NOT throw.
        var codingOptions = new CodingOptions
        {
            NativeAgents = new NativeAgentOptions
            {
                McpServer = new McpServerLaunch { Command = "swarmcode", Arguments = ["--mcp-server"] },
                ExternalMcpServers =
                [
                    new McpServerLaunch
                    {
                        ServerName = "required-http",
                        Url = "https://example.invalid/mcp",
                        BearerTokenReference = "{{secret:missing_token}}",
                        Required = true,
                    },
                ],
            },
        };

        var runner = new GeminiCliNativeLaneRunner(conversations, sessions, Options.Create(codingOptions), NullLogger<GeminiCliNativeLaneRunner>.Instance)
        {
            ExecutableResolver = () => Path.Combine(Path.GetTempPath(), "agy.exe"),
            ProcessStarter = _ =>
            {
                if (scenario == "no-start") throw new IOException("Process never started");
                launched = new FakeChildProcess(scenario == "accepted"
                    ? """
                      {"event":"init","conversation_id":"agy-c1","init":{"model":"gemini-3.5-flash"}}
                      {"event":"step_update","step_update":{"conversation_id":"agy-c1","step_index":0,"state":"DONE","step_type":"user_input"}}
                      {"event":"step_update","step_update":{"conversation_id":"agy-c1","step_index":1,"state":"DONE","step_type":"agent_response","text_delta":"Done."}}
                      {"event":"result","result":{"conversation_id":"agy-c1","status":"SUCCESS","response":"Done."}}
                      """
                    : "");
                return launched;
            },
        };

        var turn = Turn(planMode: true) with
        {
            GoalId = mailbox.GoalId,
            GoalMailbox = mailbox,
            GoalMessageLeaseToken = "lease-gem",
        };
        var events = new List<TurnEvent>();
        await foreach (var evt in runner.RunAsync(turn)) events.Add(evt);

        Assert.Equal([expected], mailbox.States);
        Assert.Contains(events.OfType<CodingLaneNotice>(), n => n.Message.Contains("Live goal inbox checkpoints are unavailable", StringComparison.Ordinal));
        if (expected == GoalDeliveryState.Delivered)
        {
            var stdin = Encoding.UTF8.GetString(launched!.Input.ToArray());
            Assert.Contains("goal inbox message for gemini", stdin);
            // agy never mounts host MCP servers; prompt must not advertise unmounted swarmcode MCP tools.
            Assert.DoesNotContain("required-http", stdin);
            Assert.Contains(await sessions.LoadAsync("conv"), m => m.Parts.OfType<TextPart>().Any(p => p.Text.Contains("goal inbox message for gemini")));
            Assert.Single(events.OfType<TurnCompleted>());
        }
        else
        {
            Assert.Single(events.OfType<TurnErrored>());
        }
    }

    private sealed class FakeChildProcess(string output) : IChildProcess
    {
        public MemoryStream Input { get; } = new();
        private StreamWriter? _stdin;
        public StreamWriter StandardInput => _stdin ??= new(Input, Encoding.UTF8, leaveOpen: true);
        public StreamReader StandardOutput { get; } = new(new MemoryStream(Encoding.UTF8.GetBytes(output)));
        public StreamReader StandardError { get; } = new(new MemoryStream());
        public int Id => -1;
        public bool HasExited => true;
        public int ExitCode => 0;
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
            Assert.Equal("lease-gem", expectedLeaseToken);
            if (!Pending) return Task.FromResult<GoalDelivery?>(null);
            Pending = false;
            GoalInboxMessage msg = new("m1", goalId, 1, GoalMessageKind.Idea, "goal inbox message for gemini", new("ui", "ui", "user"), DateTimeOffset.UtcNow, GoalDeliveryState.Presenting, "d1");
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

    [Fact]
    public void Native_update_steps_focus_thinking_step_usage_and_file_activity_are_tracked()
    {
        var stepsInput = JsonNode.Parse("""
        {
          "steps": [
            { "title": "Audit MCP surfaces", "status": "done" },
            { "title": "Add PIM tools", "status": "in_progress" },
            { "title": "Run full test verification", "status": "pending" }
          ]
        }
        """)!.AsObject();
        var plan = SwarmCore.Coding.Planning.PlanTools.FromNativeTodoCall("update_steps", stepsInput);
        Assert.NotNull(plan);
        Assert.Equal(3, plan!.Count);
        Assert.Equal(SwarmCore.Coding.Planning.PlanItemStatus.Completed, plan[0].Status);
        Assert.Equal(SwarmCore.Coding.Planning.PlanItemStatus.InProgress, plan[1].Status);
        Assert.Equal(SwarmCore.Coding.Planning.PlanItemStatus.Pending, plan[2].Status);

        var focus = SwarmCore.Coding.Planning.PlanTools.FromNativeFocusCall("update_focus", JsonNode.Parse("""{"focus":"Wiring up briefing tools"}""")!.AsObject());
        Assert.Equal("Wiring up briefing tools", focus);

        // Agy thinking deltas + intermediate DONE step usage (no double counting on terminal result)
        var channel = System.Threading.Channels.Channel.CreateUnbounded<TurnEvent>();
        var transcript = new List<ChatMessage>();
        var state = new GeminiCliNativeLaneRunner.ParseState();
        GeminiCliNativeLaneRunner.HandleAgyEvent(
            JsonNode.Parse("""{"event":"init","conversation_id":"c1","init":{"model":"gemini-4-neon-high"}}""")!.AsObject(),
            "t1", channel.Writer, transcript, state);
        GeminiCliNativeLaneRunner.HandleAgyEvent(
            JsonNode.Parse("""{"event":"step_update","step_update":{"step_type":"thinking","state":"ACTIVE","thinking_delta":"Planning handlers..."}}""")!.AsObject(),
            "t1", channel.Writer, transcript, state);
        GeminiCliNativeLaneRunner.HandleAgyEvent(
            JsonNode.Parse("""{"event":"step_update","step_update":{"step_type":"agent_response","state":"DONE","text_delta":"Working","usage":{"input_tokens":1200,"output_tokens":300,"cache_read_tokens":500}}}""")!.AsObject(),
            "t1", channel.Writer, transcript, state);
        GeminiCliNativeLaneRunner.HandleAgyEvent(
            JsonNode.Parse("""{"event":"result","result":{"status":"SUCCESS","response":"Done","usage":{"input_tokens":1200,"output_tokens":300}}}""")!.AsObject(),
            "t1", channel.Writer, transcript, state);

        var events = new List<TurnEvent>();
        while (channel.Reader.TryRead(out var e)) events.Add(e);
        Assert.Contains(events, e => e is ReasoningChunk r && r.Delta == "Planning handlers...");
        var usageEvent = Assert.Single(events.OfType<TurnUsageReported>());
        Assert.Equal("gemini-4-neon-high", usageEvent.Model);
        Assert.Equal(1200, usageEvent.InputTokens);
        Assert.Equal(300, usageEvent.OutputTokens);

        // Live file tracker keeps Created across subsequent edits and normalizes repo-relative paths
        var repoRoot = Path.Combine(Path.GetTempPath(), "repo-live-files-test");
        var tracker = new SwarmCore.Coding.Files.LiveFileActivityTracker();
        tracker.Record("write_file", JsonNode.Parse(JsonSerializer.Serialize(new { Path = Path.Combine(repoRoot, "Talavine.McpServer", "CalendarTools.cs"), Content = "// new" }))!.AsObject(), repoRoot);
        tracker.Record("edit_file", JsonNode.Parse(JsonSerializer.Serialize(new { Path = Path.Combine(repoRoot, "Talavine.McpServer", "CalendarTools.cs"), Target = "a", Replacement = "b" }))!.AsObject(), repoRoot);
        tracker.Record("edit_file", JsonNode.Parse(JsonSerializer.Serialize(new { Path = Path.Combine(repoRoot, "Talavine.McpServer", "MatterTools.cs"), Target = "a", Replacement = "b" }))!.AsObject(), repoRoot);
        tracker.Record("codex.file_change", JsonNode.Parse("""{"changes":[{"path":"Talavine.McpServer/OldTools.cs","kind":"delete"}]}""")!.AsObject(), repoRoot);

        var snapshot = tracker.Snapshot();
        Assert.Equal(3, snapshot.Count);
        Assert.Equal(("Talavine.McpServer/CalendarTools.cs", SwarmCore.Coding.Files.LiveFileChangeKind.Created), (snapshot[0].Path, snapshot[0].Kind));
        Assert.Equal(("Talavine.McpServer/MatterTools.cs", SwarmCore.Coding.Files.LiveFileChangeKind.Updated), (snapshot[1].Path, snapshot[1].Kind));
        Assert.Equal(("Talavine.McpServer/OldTools.cs", SwarmCore.Coding.Files.LiveFileChangeKind.Deleted), (snapshot[2].Path, snapshot[2].Kind));
    }
}
