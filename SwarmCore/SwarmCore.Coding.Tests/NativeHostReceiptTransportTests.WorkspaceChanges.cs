using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Native;
using SwarmCore.Testing;
using Talavine.TestSupport;

namespace SwarmCore.Coding.Tests;

public sealed partial class NativeHostReceiptTransportTests
{
    internal static async Task<ToolCallCompleted> WorkspaceReceipt(string root, bool change, bool commit = false,
        string lane = "codex")
    {
        void Git(params string[] args)
        {
            var result = TestGit.Run(root, args);
            Assert.True(result.ExitCode == 0, result.Error);
        }
        Git("init"); Git("config", "user.name", "Test"); Git("config", "user.email", "test@example.invalid");
        File.WriteAllText(Path.Combine(root, "tracked.txt"), "before");
        Git("add", "."); Git("commit", "-m", "before");
        var conversation = "test" + Guid.NewGuid().ToString("N");
        var capability = Guid.NewGuid().ToString("N");
        var tool = ToolDescriptor.Create<Input, Result>("shell.exec", "test", "Workspace write",
            ToolCostClass.Cheap, ToolSideEffect.Exec, async (_, _) =>
            {
                if (change) await File.WriteAllTextAsync(Path.Combine(root, "tracked.txt"), "after");
                else _ = File.ReadAllText(Path.Combine(root, "tracked.txt"));
                if (commit) { Git("add", "."); Git("commit", "--allow-empty", "-m", "after"); }
                return new Result(true, true);
            });
        using var journal = NativeHostReceiptJournal.Begin(conversation, capability);
        await using var broker = new HostToolBridgeBroker(new Host(tool, conversation, capability, root));
        var arguments = new JsonObject { ["text"] = "same" };
        var response = await new HostToolBridgeProxy(broker.GetEndpoint(), conversation, capability)
            .CallAsync("shell_exec", JsonSerializer.SerializeToElement(arguments), default);
        var completion = lane switch
        {
            "claude" => CompleteClaude(conversation, capability, arguments, McpResult(response), "shell_exec"),
            "app-server" => CompleteAppServer(conversation, capability, arguments, ProjectedResult(response), "completed", tool: "shell_exec"),
            _ => Complete(conversation, capability, arguments, McpResult(response), tool: "shell_exec"),
        };
        Assert.False(response.IsError);
        Assert.Equal(change, response.WorkspaceChangeObserved);
        Assert.Equal(change ? "after" : "before", File.ReadAllText(Path.Combine(root, "tracked.txt")));
        if (commit) Assert.Empty(TestGit.Run(root, ["status", "--porcelain"]).Output.Trim());
        return completion;
    }

    [Theory]
    [InlineData("codex", true, false)]
    [InlineData("codex", true, true)]
    [InlineData("codex", false, false)]
    [InlineData("app-server", true, true)]
    [InlineData("app-server", false, true)]
    [InlineData("claude", true, true)]
    [InlineData("claude", false, false)]
    public async Task Workspace_change_survives_real_host_pipe_journal_and_native_parser(string lane, bool change, bool commit)
    {
        using var owned = TestTempDirectory.Create("native-workspace-receipt");
        var completed = await WorkspaceReceipt(owned.Path, change, commit, lane);
        Assert.True(completed.WasDispatched);
        Assert.False(completed.IsError);
        Assert.Equal(change, completed.WorkspaceChangeObserved);
    }

    [Theory]
    [InlineData("foreign-server")]
    [InlineData("wrong-attempt")]
    [InlineData("wrong-input")]
    [InlineData("wrong-result")]
    [InlineData("no-host-entry")]
    [InlineData("ambiguous-calls")]
    [InlineData("retired-attempt")]
    [InlineData("already-consumed")]
    public void Workspace_change_cannot_be_forged_or_borrowed_from_another_receipt(string scenario)
    {
        var conversation = "test" + Guid.NewGuid().ToString("N");
        var capability = Guid.NewGuid().ToString("N");
        using var journal = NativeHostReceiptJournal.Begin(conversation, capability);
        var result = new HostToolResult("{\"WorkspaceChangeObserved\":true}", [], false)
            { WorkspaceChangeObserved = true, SideEffect = ToolSideEffect.Exec };
        var args = new JsonObject { ["text"] = "same" };
        if (scenario != "no-host-entry") NativeHostReceiptJournal.Record(conversation, capability, "shell_exec", JsonSerializer.SerializeToElement(args), result);
        // Identical wire output from overlapping calls, only one of which changed files, is ambiguous.
        if (scenario == "ambiguous-calls") NativeHostReceiptJournal.Record(conversation, capability, "shell_exec", JsonSerializer.SerializeToElement(args), result with { WorkspaceChangeObserved = false });
        if (scenario == "retired-attempt") journal.Dispose();
        if (scenario == "already-consumed") Assert.True(Complete(conversation, capability, (JsonObject)args.DeepClone(), McpResult(result), tool: "shell_exec").WorkspaceChangeObserved);
        if (scenario == "wrong-input") args["text"] = "different";
        if (scenario == "wrong-result") result = result with { Text = "different" };
        var payload = McpResult(result);
        payload["WorkspaceChangeObserved"] = true;
        payload["_meta"] = new JsonObject { ["workspaceChangeObserved"] = true };
        var completed = Complete(conversation, scenario == "wrong-attempt" ? capability + "x" : capability,
            args, payload, scenario == "foreign-server" ? "foreign" : "swarmcode", "shell_exec");
        Assert.False(completed.WorkspaceChangeObserved);
    }
}
