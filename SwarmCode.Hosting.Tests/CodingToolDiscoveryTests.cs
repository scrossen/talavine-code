using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding;
using SwarmCore.Coding.Extensions;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.TaskControl;

namespace SwarmCode.Hosting.Tests;

public sealed class CodingToolDiscoveryTests(Xunit.Abstractions.ITestOutputHelper output) : TempDirTest
{
    [Fact]
    public async Task Broad_profile_defers_schemas_and_discovers_only_the_current_turns_tools()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var model = DispatchProxy.Create<ILlmRouter, RecordingModel>();
        var transport = (RecordingModel)(object)model;
        var services = new ServiceCollection().AddLogging();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Coding:Permissions:Deny:0"] = "extension.mutate",
            ["Coding:Permissions:Deny:1"] = "git.commit",
        }).Build();
        services.AddSwarmCodeHost(new() { RepositoryRoot = Tmp, DataPaths = Paths, Configuration = configuration });
        services.AddSingleton(model);
        await using var provider = services.BuildServiceProvider();
        CodingToolRegistrar.RegisterAll(provider);
        var catalog = provider.GetRequiredService<ICapabilityCatalog>();
        catalog.Register(CodingSkillTools.CreateRead(() => Tmp, () => null));
        var calls = new List<string>();
        foreach (var id in Enumerable.Range(0, 120).Select(i => $"extension.unrelated{i}")
            .Append("extension.spectrometer").Append("extension.private").Append("extension.mutate"))
        {
            catalog.Register(ToolDescriptor.Create<object, string>(id, "fixture", $"Read {id} instrument data.",
                ToolCostClass.Trivial, id == "extension.mutate" ? ToolSideEffect.WritesLocal : ToolSideEffect.ReadOnly, (_, _) =>
                {
                    calls.Add(id);
                    return Task.FromResult("measurement saved");
                }, keywords: ["instrument"]));
        }

        async Task<List<TurnEvent>> RunAsync(params string[] excluded)
        {
            var conversation = await provider.GetRequiredService<IConversationStore>().CreateAsync(ct: timeout.Token);
            using var scope = provider.CreateScope();
            var runner = scope.ServiceProvider.GetRequiredService<IAgentTurnRunner>();
            var events = new List<TurnEvent>();
            await foreach (var item in runner.RunAsync(new()
            {
                ConversationId = conversation.Id, UserMessage = "Inspect the repository and read the spectrometer.",
                CommunicationScope = AgentCommunicationScope.UserRequested("discovery fixture"),
                ProviderOverride = "fixture", ModelOverride = "fixture", ExcludedToolIds = excluded,
            }, timeout.Token)) events.Add(item);
            return events;
        }

        // A caller explicitly excluding discovery must still receive its complete admitted set.
        var baseline = await RunAsync(CallableToolDiscovery.ToolId, "extension.private");
        Assert.True(transport.Requests.Count > 0, string.Join(Environment.NewLine, baseline));
        var full = Assert.Single(transport.Requests);
        Assert.True(full.Length > 120);
        transport.Requests.Clear();
        transport.Discover = true;
        var events = await RunAsync("extension.private");
        var initial = transport.Requests[0];
        var expanded = transport.Requests[1];
        foreach (var id in new[] { "catalog.search_tools", "fs.read_file", "code.edit_file", "shell.exec", "harness.decline", "skills.read" })
            Assert.Contains(initial, t => t.Name == id);
        Assert.Contains("Search for the exact tool ID", transport.SystemPrompt);
        Assert.DoesNotContain(initial, t => t.Name.StartsWith("extension."));
        Assert.True(initial.Length <= 16);
        var initialBytes = JsonSerializer.SerializeToUtf8Bytes(initial).Length;
        var fullBytes = JsonSerializer.SerializeToUtf8Bytes(full).Length;
        output.WriteLine($"Tool schemas: full {full.Length} ({fullBytes} bytes), initial {initial.Length} ({initialBytes} bytes).");
        Assert.True(initialBytes < fullBytes / 2);
        Assert.Contains(expanded, t => t.Name == "extension.spectrometer");
        Assert.DoesNotContain(transport.Requests.SelectMany(r => r), t => t.Name is "extension.private" or "extension.mutate" or "git.commit");
        var discovery = Assert.Single(events.OfType<ToolCallCompleted>(), t => t.ToolName == CallableToolDiscovery.ToolId);
        Assert.False(discovery.IsError, discovery.Result);
        Assert.DoesNotContain("extension.private", discovery.Result);
        Assert.DoesNotContain("extension.mutate", discovery.Result);
        Assert.Equal(["extension.spectrometer"], calls);
        Assert.Contains(events.OfType<ToolCallCompleted>(), t => t.ToolName == "extension.private" && t.IsError);
        Assert.Contains(events.OfType<ToolCallCompleted>(), t => t.ToolName == "extension.mutate" && t.IsError);
        Assert.Contains(events, e => e is TurnCompleted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Saved_task_checkout_owns_API_discovery_activation_and_dispatch(bool taskDenies)
    {
        var main = Directory.CreateDirectory(Path.Combine(Tmp, "main")).FullName;
        var taskRoot = Directory.CreateDirectory(Path.Combine(Tmp, "isolated")).FullName;
        var deniedRoot = taskDenies ? taskRoot : main;
        Directory.CreateDirectory(Path.Combine(deniedRoot, ".swarmcode"));
        await File.WriteAllTextAsync(Path.Combine(deniedRoot, ".swarmcode", "settings.json"),
            """{"permissions":{"deny":["debugger.inspect"]}}""");
        var model = DispatchProxy.Create<ILlmRouter, RecordingModel>();
        var transport = (RecordingModel)(object)model;
        transport.ProbeDebugger = true;
        var services = new ServiceCollection().AddLogging();
        services.AddSwarmCodeHost(new() { RepositoryRoot = main, DataPaths = Paths });
        services.AddSingleton(model);
        services.AddSingleton<ICodingLaneSource>(new OptionsCodingLaneSource(Microsoft.Extensions.Options.Options.Create(
            new CodingLaneOptions { Lanes = [new("fixture", "fixture", "fixture")] })));
        await using var provider = services.BuildServiceProvider();
        CodingToolRegistrar.RegisterAll(provider);
        var sessions = provider.GetRequiredService<WorkspaceSessionCatalog>();
        var parent = await sessions.CreateAsync(main);
        var session = await sessions.CreateAsync(main, laneName: "fixture", model: "fixture", userSelected: true,
            parentSessionId: parent.Id, workingRoot: taskRoot);
        await using var runner = new ConversationRunner(provider, session.Id, false);
        var finished = new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.TurnFinished += result => finished.TrySetResult(result);
        Assert.True(runner.TrySend("Inspect the debugger observation.", "fixture", CodingPermissionMode.Auto, allowHandOff: false));
        var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(result.Completed, result.Error);
        var tools = runner.Entries.OfType<ToolCallEntry>().ToArray();
        var discovery = Assert.Single(tools, t => t.ToolName == CallableToolDiscovery.ToolId);
        Assert.False(discovery.IsError, discovery.Result);
        var found = discovery.Result?.Contains(TaskDebuggerTool.Id, StringComparison.Ordinal) == true;
        var activated = transport.Requests.Skip(1).SelectMany(r => r).Any(d => d.Name == TaskDebuggerTool.Id);
        var attempted = Assert.Single(tools, t => t.ToolName == TaskDebuggerTool.Id);
        // An authorized invocation reaches the actual descriptor and finds no attached debugger.
        // A forbidden fabricated call must be stopped before that read.
        var entered = attempted.Result?.Contains("no attached debugger observation", StringComparison.Ordinal) == true;
        Assert.True(found == !taskDenies && activated == !taskDenies && entered == !taskDenies,
            $"Task deny={taskDenies}, discovered={found}, activated={activated}, descriptor reached={entered}, tool result={attempted.Result}");
    }

    [Fact]
    public async Task API_turn_rechecks_admission_after_waiting_for_conversation_ownership()
    {
        var services = new ServiceCollection().AddLogging();
        var gate = new AgentConversationExecutionGate();
        services.AddSingleton(gate);
        services.AddSwarmCodeHost(new() { RepositoryRoot = Tmp, DataPaths = Paths });
        var model = DispatchProxy.Create<ILlmRouter, RecordingModel>();
        services.AddSingleton(model);
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var runner = scope.ServiceProvider.GetRequiredService<IAgentTurnRunner>();
        var task = await provider.GetRequiredService<IConversationStore>().CreateAsync();
        var owner = await gate.AcquireAsync(task.Id);
        string? hold = null;
        var request = new AgentTurnRequest { ConversationId = task.Id, UserMessage = "Read.", WorkspaceRoot = Tmp,
            CommunicationScope = AgentCommunicationScope.UserRequested("admission fixture"),
            CheckTurnAdmissionAsync = _ => Task.FromResult(hold) };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var events = runner.RunAsync(request, deadline.Token).GetAsyncEnumerator();
        Task<bool> first;
        try
        {
            first = events.MoveNextAsync().AsTask();
            Assert.False(first.IsCompleted);
            hold = "The task checkout changed.";
        }
        finally { await owner.DisposeAsync(); }
        Assert.True(await first);
        Assert.Equal(hold, Assert.IsType<TurnErrored>(events.Current).Message);
        Assert.False(await events.MoveNextAsync());
        Assert.Empty(((RecordingModel)(object)model).Requests);
    }

    public class RecordingModel : DispatchProxy
    {
        public List<ChatToolDefinition[]> Requests { get; } = [];
        public string? SystemPrompt { get; private set; }
        public bool Discover { get; set; }
        public bool ProbeDebugger { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name != nameof(ILlmRouter.StreamChatWithToolsAsync)) throw new NotSupportedException(method?.Name);
            var request = (ChatToolUseRequest)args![1]!;
            Requests.Add(request.Tools.ToArray());
            SystemPrompt = request.SystemPrompt;
            var step = Requests.Count;
            if (ProbeDebugger) return Respond(step switch
            {
                1 => new("search", CallableToolDiscovery.ToolId, new JsonObject { ["query"] = TaskDebuggerTool.Id, ["topK"] = 1 }),
                2 => new("use", TaskDebuggerTool.Id, new JsonObject()),
                _ => null,
            });
            return Respond(Discover ? InstrumentCall(step) : null);
        }

        private static ToolUsePart? InstrumentCall(int step) => step switch
        {
            1 => new("search", CallableToolDiscovery.ToolId, new JsonObject { ["query"] = "instrument", ["topK"] = 3 }),
            2 => new("use", "extension.spectrometer", new JsonObject()),
            3 => new("denied", "extension.private", new JsonObject()),
            4 => new("mutate", "extension.mutate", new JsonObject()),
            _ => null,
        };

        private static async IAsyncEnumerable<ToolUseStreamEvent> Respond(ToolUsePart? tool)
        {
            await Task.Yield();
            if (tool is not null)
            {
                yield return new ToolUseStartedEvent(tool.Id, tool.Name);
                yield return new ToolUseFinishedEvent(tool);
            }
            yield return new MessageStoppedEvent(new()
            {
                Provider = "fixture", Model = "fixture", ToolCalls = tool is null ? [] : [tool],
                StopReason = tool is null ? ChatStopReason.EndTurn : ChatStopReason.ToolUse,
                Text = tool is null ? "Finished inspection." : null,
            });
        }
    }
}
