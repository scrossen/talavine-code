using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Routing;
using Xunit;

namespace SwarmCore.Coding.Tests;

public sealed class RepeatedToolCallGuardTests
{
    [Fact]
    public async Task Identical_successful_empty_commands_require_readback_but_fresh_inspection_resets_recovery()
    {
        var transcript = TranscriptWith(3, asErrors: false);
        for (var i = 0; i < 3; i++) transcript[2 + i * 2] = new(ChatRole.Tool,
            [new ToolResultPart($"call-{i}", "{\"ExitCode\":0,\"Stdout\":\"\",\"Stderr\":\"\"}", false)]);
        var decision = await Guard().InspectAsync(Request(transcript));
        Assert.True(decision.IsRecoveryRedirect); Assert.False(decision.RequiresApproval);
        Assert.Contains("Inspect the actual files", decision.BlockReason);
        Assert.True((await Guard().InspectAsync(new("shell.exec", ToolSideEffect.ReadOnly, new Input { Command = "dotnet build" }, "c", transcript))).Allowed);
        transcript.Add(new(ChatRole.Assistant, [new ToolUsePart("check", "fs.read_file", new JsonObject { ["path"] = "result.txt" })]));
        transcript.Add(new(ChatRole.Tool, [new ToolResultPart("check", "The current result", false)]));
        Assert.True((await Guard().InspectAsync(Request(transcript))).Allowed);
    }
    private sealed class Input { public string Command { get; set; } = ""; public int? TimeoutSeconds { get; set; } }

    private static RepeatedToolCallGuard Guard(int limit = 3) => new(Options.Create(new CodingOptions { RepeatedCallLimit = limit }));

    private static List<ChatMessage> TranscriptWith(int failures, string command = "dotnet build", bool asErrors = true)
    {
        var messages = new List<ChatMessage> { ChatMessage.Text(ChatRole.User, "fix the build") };
        for (var i = 0; i < failures; i++)
        {
            var id = $"call-{i}";
            messages.Add(new ChatMessage(ChatRole.Assistant, [new ToolUsePart(id, "shell.exec", new JsonObject { ["command"] = command, ["timeoutSeconds"] = null })]));
            messages.Add(new ChatMessage(ChatRole.Tool, [new ToolResultPart(id, asErrors ? "{\"exitCode\":1,\"stdout\":\"\",\"stderr\":\"error CS0001\"}" : "{\"exitCode\":0,\"stdout\":\"ok\"}", IsError: asErrors)]));
        }
        return messages;
    }

    private static ToolInvocationRequest Request(IReadOnlyList<ChatMessage> transcript, string command = "dotnet build")
        => new("shell.exec", ToolSideEffect.Exec, new Input { Command = command }, "c", transcript);

    [Fact]
    public async Task Allows_until_the_identical_call_has_failed_limit_times()
    {
        var guard = Guard(limit: 3);
        Assert.True((await guard.InspectAsync(Request(TranscriptWith(2)))).Allowed);
        var blocked = await guard.InspectAsync(Request(TranscriptWith(3)));
        Assert.False(blocked.Allowed);
        Assert.Contains(RepeatedToolCallGuard.BlockMarker, blocked.BlockReason);
        Assert.Contains("3 times", blocked.BlockReason);
        Assert.False(blocked.RequiresApproval); // advice to the model, never a user gate
        Assert.True(blocked.IsRecoveryRedirect);
    }

    [Fact]
    public async Task Successes_do_not_count_but_changing_arguments_without_progress_does()
    {
        var guard = Guard(limit: 2);
        Assert.True((await guard.InspectAsync(Request(TranscriptWith(5, asErrors: false)))).Allowed);
        Assert.False((await guard.InspectAsync(Request(TranscriptWith(5), command: "dotnet test"))).Allowed);
        Assert.True((await guard.InspectAsync(Request([]))).Allowed);
    }

    [Fact]
    public void Counts_failures_by_normalized_input_regardless_of_property_order()
    {
        var transcript = new List<ChatMessage>
        {
            new(ChatRole.Assistant, [new ToolUsePart("a", "shell.exec", new JsonObject { ["timeoutSeconds"] = 5, ["command"] = "x" })]),
            new(ChatRole.Tool, [new ToolResultPart("a", "boom", IsError: true)]),
            new(ChatRole.Assistant, [new ToolUsePart("b", "shell.exec", new JsonObject { ["command"] = "x", ["timeoutSeconds"] = 5 })]),
            new(ChatRole.Tool, [new ToolResultPart("b", "{\"succeeded\":false}", IsError: false)]),
        };
        Assert.Equal(2, RepeatedToolCallGuard.CountIdenticalFailures(transcript, "shell.exec", "{\"command\":\"x\",\"timeoutSeconds\":5}"));
    }

    [Fact]
    public async Task Changed_arguments_do_not_evade_recovery_and_progress_or_a_new_turn_resets_it()
    {
        var transcript = TranscriptWith(3);
        for (var i = 0; i < 3; i++)
        {
            transcript[1 + i * 2] = new(ChatRole.Assistant, [new ToolUsePart($"call-{i}", "shell.exec", new JsonObject { ["command"] = $"different-{i}" })]);
            transcript[2 + i * 2] = new(ChatRole.Tool, [new ToolResultPart($"call-{i}", "ArgumentException: choose one mode", true)]);
        }
        var blocked = await Guard().InspectAsync(Request(transcript, "another-guess"));
        Assert.False(blocked.Allowed);
        Assert.Contains(RepeatedToolCallGuard.RecoveryMarker, blocked.BlockReason);
        Assert.True(RepeatedToolCallGuard.IsRecoveryBlock(blocked.BlockReason));
        Assert.True((await Guard().InspectAsync(new("fs.list_files", ToolSideEffect.ReadOnly, new { path = "." }, "c", transcript))).Allowed);
        var fresh = transcript.Append(ChatMessage.Text(ChatRole.User, "try again after repair")).ToList();
        Assert.True((await Guard().InspectAsync(Request(fresh))).Allowed);
        transcript.Add(new(ChatRole.Assistant, [new ToolUsePart("inspect", "fs.list_files", new JsonObject())]));
        transcript.Add(new(ChatRole.Tool, [new ToolResultPart("inspect", "[]", false)]));
        Assert.True((await Guard().InspectAsync(Request(transcript))).Allowed);
    }

    [Theory]
    [InlineData("{\"ExitCode\": 1, \"Stdout\": \"\"}", false)]
    [InlineData("{\"Ok\": false, \"Error\": \"bad input\"}", false)]
    [InlineData("{\"ExitCode\": 0, \"Stdout\": \"success\"}", true)]
    [InlineData("{\"Ok\": true, \"Error\": \"\"}", true)]
    public async Task Structured_results_are_parsed_instead_of_matching_json_substrings(string result, bool allowed)
    {
        var transcript = TranscriptWith(3);
        for (var i = 0; i < 3; i++) transcript[2 + i * 2] = new(ChatRole.Tool, [new ToolResultPart($"call-{i}", result, false)]);
        Assert.Equal(allowed, (await Guard().InspectAsync(Request(transcript))).Allowed);
    }

    [Fact]
    public async Task A_successful_edit_allows_the_same_build_command_to_be_retried()
    {
        var transcript = TranscriptWith(3);
        transcript.Add(new(ChatRole.Assistant, [new ToolUsePart("edit", "code.edit_file", new JsonObject())]));
        transcript.Add(new(ChatRole.Tool, [new ToolResultPart("edit", "{\"Succeeded\":true}", false)]));
        Assert.True((await Guard().InspectAsync(Request(transcript))).Allowed);
    }

    [Fact]
    public async Task Automatic_notices_between_failures_do_not_reset_recovery()
    {
        var transcript = TranscriptWith(3);
        for (var i = 2; i >= 0; i--)
            transcript.Insert(1 + i * 2, ChatMessage.Text(ChatRole.User,
                EngineAuthoredNotice.Create("retry notice", "Continue the task.")));
        transcript.Add(ChatMessage.Text(ChatRole.User, EngineAuthoredNotice.Create("working-context summary", "Current checkpoint.")));
        Assert.False((await Guard().InspectAsync(Request(transcript))).Allowed);
        transcript.Add(ChatMessage.Text(ChatRole.User, "I changed the setup; try again."));
        Assert.True((await Guard().InspectAsync(Request(transcript))).Allowed);
    }

    [Fact]
    public async Task Changing_file_paths_does_not_hide_the_same_structured_edit_error()
    {
        var transcript = new List<ChatMessage> { ChatMessage.Text(ChatRole.User, "Build a calculator") };
        foreach (var path in new[] { "main.c", "src/Calculator.cs", "calculator.py" })
        {
            transcript.Add(new(ChatRole.Assistant, [new ToolUsePart(path, "code.edit_file", new JsonObject { ["path"] = path, ["newText"] = path })]));
            transcript.Add(new(ChatRole.Tool, [new ToolResultPart(path,
                new JsonObject { ["Path"] = path, ["Succeeded"] = false, ["Error"] = "Use fs.write_file to create new files" }.ToJsonString())]));
        }
        var decision = await Guard().InspectAsync(new("code.edit_file", ToolSideEffect.WritesLocal,
            new { path = "another.txt", newText = "text" }, "c", transcript));
        Assert.False(decision.Allowed);
        Assert.True(decision.IsRecoveryRedirect);
        Assert.False(decision.RequiresApproval);
    }

    [Fact]
    public async Task Identical_successful_readonly_calls_without_intervening_writes_are_redirected_and_escalate_if_ignored()
    {
        var transcript = new List<ChatMessage> { ChatMessage.Text(ChatRole.User, "Inspect the repository") };

        void AppendRead(string id, string tool, JsonObject input, string result)
        {
            transcript.Add(new(ChatRole.Assistant, [new ToolUsePart(id, tool, input)]));
            transcript.Add(new(ChatRole.Tool, [new ToolResultPart(id, result, IsError: false)]));
        }

        // Iteration 1: three pure read-only tools succeed.
        AppendRead("g1", "code.glob", new JsonObject { ["pattern"] = "*.cs", ["root"] = "." }, "{\"files\":[\"a.cs\"]}");
        AppendRead("s1", "skills.read", new JsonObject { ["name"] = "coding" }, "{\"text\":\"guide\"}");
        AppendRead("h1", "history.search", new JsonObject { ["query"] = "edit" }, "{\"hits\":[]}");

        // 2nd identical call is still allowed (1 prior success < 2).
        var second = await Guard().InspectAsync(new("code.glob", ToolSideEffect.ReadOnly,
            new { root = ".", pattern = "*.cs" }, "c", transcript));
        Assert.True(second.Allowed);

        // Iteration 2: same three read-only tools succeed again (with different JSON property order).
        AppendRead("g2", "code.glob", new JsonObject { ["root"] = ".", ["pattern"] = "*.cs" }, "{\"files\":[\"a.cs\"]}");
        AppendRead("s2", "skills.read", new JsonObject { ["name"] = "coding" }, "{\"text\":\"guide\"}");
        AppendRead("h2", "history.search", new JsonObject { ["query"] = "edit" }, "{\"hits\":[]}");

        // Iteration 3: 3rd identical call is soft-redirected (not yet a hard recovery block, so parallel
        // read-only calls still let the model see the redirect and pivot on the next iteration).
        var softRedirect = await Guard().InspectAsync(new("code.glob", ToolSideEffect.ReadOnly,
            new { pattern = "*.cs", root = "." }, "c", transcript));
        Assert.False(softRedirect.Allowed);
        Assert.True(softRedirect.IsRecoveryRedirect);
        Assert.False(softRedirect.RequiresApproval);
        Assert.Contains(RepeatedToolCallGuard.ReadOnlyRepeatMarker, softRedirect.BlockReason);
        Assert.False(RepeatedToolCallGuard.IsRecoveryBlock(softRedirect.BlockReason));

        // ExecutionMetadata side effect is guarded identically.
        var metadataRedirect = await Guard().InspectAsync(new("history.search", ToolSideEffect.ExecutionMetadata,
            new { query = "edit" }, "c", transcript));
        Assert.False(metadataRedirect.Allowed);
        Assert.True(metadataRedirect.IsRecoveryRedirect);
        Assert.Contains(RepeatedToolCallGuard.ReadOnlyRepeatMarker, metadataRedirect.BlockReason);

        // Iteration 4: if the model ignores the soft redirect and insists on calling the same read again,
        // the guard escalates to RecoveryMarker so the orchestrator can hand off a stuck lane.
        transcript.Add(new(ChatRole.Assistant, [new ToolUsePart("g3", "code.glob", new JsonObject { ["pattern"] = "*.cs", ["root"] = "." })]));
        transcript.Add(new(ChatRole.Tool, [new ToolResultPart("g3", $"Stopped by recovery guard: {softRedirect.BlockReason}", IsError: true)]));

        var escalated = await Guard().InspectAsync(new("code.glob", ToolSideEffect.ReadOnly,
            new { pattern = "*.cs", root = "." }, "c", transcript));
        Assert.False(escalated.Allowed);
        Assert.True(escalated.IsRecoveryRedirect);
        Assert.False(escalated.RequiresApproval);
        Assert.Contains(RepeatedToolCallGuard.RecoveryMarker, escalated.BlockReason);
        Assert.True(RepeatedToolCallGuard.IsRecoveryBlock(escalated.BlockReason));
    }

    [Theory]
    [InlineData("code.edit_file")]
    [InlineData("fs.write_file")]
    [InlineData("shell.exec")]
    [InlineData("git.commit")]
    [InlineData("browser.act")]
    public async Task Intervening_mutating_tool_call_resets_identical_readonly_repeat_count(string mutatingToolId)
    {
        var transcript = new List<ChatMessage> { ChatMessage.Text(ChatRole.User, "Edit and verify file") };
        for (var i = 0; i < 2; i++)
        {
            transcript.Add(new(ChatRole.Assistant, [new ToolUsePart($"r{i}", "fs.read_file", new JsonObject { ["path"] = "Program.cs" })]));
            transcript.Add(new(ChatRole.Tool, [new ToolResultPart($"r{i}", "{\"content\":\"v1\"}", IsError: false)]));
        }

        // Before any mutation, a 3rd identical read is redirected.
        var beforeEdit = await Guard().InspectAsync(new("fs.read_file", ToolSideEffect.ReadOnly,
            new { path = "Program.cs" }, "c", transcript));
        Assert.False(beforeEdit.Allowed);

        // Even if a soft redirect happened, an intervening mutating call resets both counts.
        transcript.Add(new(ChatRole.Assistant, [new ToolUsePart("r2", "fs.read_file", new JsonObject { ["path"] = "Program.cs" })]));
        transcript.Add(new(ChatRole.Tool, [new ToolResultPart("r2", beforeEdit.BlockReason!, IsError: true)]));
        transcript.Add(new(ChatRole.Assistant, [new ToolUsePart("m1", mutatingToolId, new JsonObject { ["path"] = "Program.cs" })]));
        transcript.Add(new(ChatRole.Tool, [new ToolResultPart("m1", "{\"succeeded\":true}", IsError: false)]));

        var afterEdit = await Guard().InspectAsync(new("fs.read_file", ToolSideEffect.ReadOnly,
            new { path = "Program.cs" }, "c", transcript));
        Assert.True(afterEdit.Allowed);
    }

    [Fact]
    public async Task Different_arguments_to_same_readonly_tool_remain_allowed()
    {
        var transcript = new List<ChatMessage> { ChatMessage.Text(ChatRole.User, "Read multiple files") };
        for (var i = 0; i < 2; i++)
        {
            transcript.Add(new(ChatRole.Assistant, [new ToolUsePart($"a{i}", "fs.read_file", new JsonObject { ["path"] = "a.cs" })]));
            transcript.Add(new(ChatRole.Tool, [new ToolResultPart($"a{i}", "{\"content\":\"a\"}", IsError: false)]));
        }

        Assert.True((await Guard().InspectAsync(new("fs.read_file", ToolSideEffect.ReadOnly,
            new { path = "b.cs" }, "c", transcript))).Allowed);
    }

    [Fact]
    public async Task Identical_successful_readonly_call_in_prior_user_turn_does_not_block_current_turn()
    {
        var transcript = new List<ChatMessage> { ChatMessage.Text(ChatRole.User, "Turn 1: check files") };
        for (var i = 0; i < 2; i++)
        {
            transcript.Add(new(ChatRole.Assistant, [new ToolUsePart($"g{i}", "code.glob", new JsonObject { ["pattern"] = "*.cs" })]));
            transcript.Add(new(ChatRole.Tool, [new ToolResultPart($"g{i}", "{\"files\":[\"a.cs\"]}", IsError: false)]));
        }

        // Engine-authored notices in the same turn do not reset the counter.
        transcript.Add(ChatMessage.Text(ChatRole.User, EngineAuthoredNotice.Create("working-context summary", "Checkpoint.")));
        Assert.False((await Guard().InspectAsync(new("code.glob", ToolSideEffect.ReadOnly,
            new { pattern = "*.cs" }, "c", transcript))).Allowed);

        // A genuine new user turn resets the read-only repeat scope completely.
        transcript.Add(ChatMessage.Text(ChatRole.Assistant, "Checked."));
        transcript.Add(ChatMessage.Text(ChatRole.User, "Turn 2: check files again"));
        Assert.True((await Guard().InspectAsync(new("code.glob", ToolSideEffect.ReadOnly,
            new { pattern = "*.cs" }, "c", transcript))).Allowed);
    }

    [Theory]
    [InlineData("shell.background.output")]
    [InlineData("agents.wait")]
    [InlineData("browser.observe")]
    public async Task Polling_and_live_observation_readonly_tools_are_not_blocked_on_identical_successes(string toolId)
    {
        var transcript = new List<ChatMessage> { ChatMessage.Text(ChatRole.User, "Monitor progress") };
        for (var i = 0; i < 3; i++)
        {
            transcript.Add(new(ChatRole.Assistant, [new ToolUsePart($"p{i}", toolId, new JsonObject { ["id"] = "job-1" })]));
            transcript.Add(new(ChatRole.Tool, [new ToolResultPart($"p{i}", "{\"running\":true}", IsError: false)]));
        }

        Assert.True((await Guard().InspectAsync(new(toolId, ToolSideEffect.ReadOnly,
            new { id = "job-1" }, "c", transcript))).Allowed);
    }

    [Fact]
    public async Task RepeatedToolCallGuard_OptsIntoReadOnlyInspection_AndDoesNotEscalateSameBatchDuplicates()
    {
        var guard = Guard();
        Assert.True(guard.InspectsReadOnlyCalls);

        var transcript = new List<ChatMessage> { ChatMessage.Text(ChatRole.User, "Search files") };
        for (var i = 0; i < 2; i++)
        {
            transcript.Add(new(ChatRole.Assistant, [new ToolUsePart($"g{i}", "code.glob", new JsonObject { ["pattern"] = "*.cs" })]));
            transcript.Add(new(ChatRole.Tool, [new ToolResultPart($"g{i}", "{\"files\":[\"a.cs\"]}", IsError: false)]));
        }

        // Simulate unscheduled execution of two duplicate calls inside a single trailing assistant batch:
        // call #1 receives a soft redirect, and call #2 in the SAME batch must remain a soft redirect
        // rather than immediately escalating to RecoveryMarker before the model sees the redirect.
        var firstSoft = await guard.InspectAsync(new("code.glob", ToolSideEffect.ReadOnly,
            new { pattern = "*.cs" }, "c", transcript) { ReadOnlyLoopCheckOnly = true });
        Assert.False(firstSoft.Allowed);
        Assert.True(firstSoft.IsRecoveryRedirect);
        Assert.Contains(RepeatedToolCallGuard.ReadOnlyRepeatMarker, firstSoft.BlockReason!);
        Assert.False(RepeatedToolCallGuard.IsRecoveryBlock(firstSoft.BlockReason));

        transcript.Add(new(ChatRole.Assistant,
        [
            new ToolUsePart("batch1", "code.glob", new JsonObject { ["pattern"] = "*.cs" }),
            new ToolUsePart("batch2", "code.glob", new JsonObject { ["pattern"] = "*.cs" })
        ]));
        transcript.Add(new(ChatRole.Tool, [new ToolResultPart("batch1", firstSoft.BlockReason!, IsError: true)]));

        var secondInSameBatch = await guard.InspectAsync(new("code.glob", ToolSideEffect.ReadOnly,
            new { pattern = "*.cs" }, "c", transcript) { ReadOnlyLoopCheckOnly = true });
        Assert.False(secondInSameBatch.Allowed);
        Assert.True(secondInSameBatch.IsRecoveryRedirect);
        Assert.Contains(RepeatedToolCallGuard.ReadOnlyRepeatMarker, secondInSameBatch.BlockReason!);
        Assert.False(RepeatedToolCallGuard.IsRecoveryBlock(secondInSameBatch.BlockReason));
    }

    [Fact]
    public async Task HookedToolInvocationGuard_ForwardsReadOnlyLoopChecksWithoutRunningHooks()
    {
        var inner = Guard();
        var hooks = new SwarmCore.Coding.Extensions.CodingHooks(
            new SwarmCore.Coding.Extensions.CodingHookSource(
                Microsoft.Extensions.Options.Options.Create(new CodingOptions()),
                new SwarmCore.Coding.Extensions.NoCodingHookApprovals()),
            new SwarmCore.Coding.Extensions.CodingHookRunner());
        var hooked = new SwarmCore.Coding.Extensions.HookedToolInvocationGuard(inner, hooks);
        Assert.True(hooked.InspectsReadOnlyCalls);

        var transcript = new List<ChatMessage> { ChatMessage.Text(ChatRole.User, "Search files") };
        for (var i = 0; i < 2; i++)
        {
            transcript.Add(new(ChatRole.Assistant, [new ToolUsePart($"g{i}", "code.glob", new JsonObject { ["pattern"] = "*.cs" })]));
            transcript.Add(new(ChatRole.Tool, [new ToolResultPart($"g{i}", "{\"files\":[\"a.cs\"]}", IsError: false)]));
        }

        var decision = await hooked.InspectAsync(new("code.glob", ToolSideEffect.ReadOnly,
            new { pattern = "*.cs" }, "c", transcript) { ReadOnlyLoopCheckOnly = true });
        Assert.False(decision.Allowed);
        Assert.True(decision.IsRecoveryRedirect);
        Assert.Contains(RepeatedToolCallGuard.ReadOnlyRepeatMarker, decision.BlockReason!);
    }
}
