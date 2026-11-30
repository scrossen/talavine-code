using SwarmCode.Hosting.Improvement;
using SwarmCode.Hosting.Scheduling;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.SelfImprovement;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCode.Hosting.Tests;

public sealed class TaskInferenceDestinationTests : TempDirTest
{
    [Fact]
    public async Task Direct_restricted_orchestrator_compacts_history_without_an_unbound_summary_call()
    {
        var model = DispatchProxy.Create<ILlmRouter, CompactionTransport>();
        var services = new ServiceCollection().AddLogging();
        services.AddSwarmCodeHost(new() { RepositoryRoot = Tmp, DataPaths = Paths });
        services.AddSingleton(model);
        var lanes = OllamaCodingLanes.Merge([], "http://127.0.0.1:11434",
            [new OllamaInstalledModel("fixture", "fixture-digest", 20, ["tools"], true) { HasInstalledWeights = true }], [], false);
        services.AddSingleton<ICodingLaneSource>(new OptionsCodingLaneSource(Options.Create(new CodingLaneOptions { Lanes = lanes.ToList() })));
        await using var provider = services.BuildServiceProvider();
        var conversation = await provider.GetRequiredService<IConversationStore>().CreateAsync();
        await provider.GetRequiredService<IAgentSessionStore>().AppendRangeAsync(conversation.Id, [
            ChatMessage.Text(ChatRole.User, "private-fixture-marker: check the build"),
            ChatMessage.Text(ChatRole.Assistant, "The first check passed. " + new string('x', 30_000))]);
        var events = new List<TurnEvent>();
        Assert.False(LocalInferenceTaskScope.Required);
        await foreach (var item in provider.GetRequiredService<ICodingTurnOrchestrator>().RunAsync(new()
        {
            ConversationId = conversation.Id, UserMessage = "Summarize the existing results.",
            LocalInferenceOnly = true, CompactWorkingContextFirst = true, LaneName = lanes.Single().Name,
            Workspace = new() { RepositoryRoot = Tmp },
        })) events.Add(item);
        var transport = (CompactionTransport)(object)model;
        Assert.Contains(events, e => e is WorkingContextCompactionCompleted { Applied: true });
        Assert.Contains(events, e => e is TurnCompleted);
        Assert.Equal([nameof(ILlmRouter.StreamChatWithToolsAsync)], transport.Calls.Where(c => c.Bound).Select(c => c.Name));
        Assert.Empty(transport.Calls.Where(c => !c.Bound));
        Assert.False(LocalInferenceTaskScope.Required);
        var sessions = provider.GetRequiredService<WorkspaceSessionCatalog>();
        var source = await sessions.CreateAsync(Tmp);
        await sessions.SetLocalInferenceOnlyAsync(source.Id, true, 0);
        var panel = provider.GetRequiredService<SwarmCore.Coding.Review.ModelPanelReviewService>();
        var held = await panel.ReviewAsync(new("private-panel-marker", ConversationId: source.Id));
        Assert.False(held.Success);
        Assert.Contains("local inference", held.Message);
        Assert.Single(transport.Calls);
    }

    public class CompactionTransport : CodingToolDiscoveryTests.RecordingModel
    {
        public List<(string Name, bool Bound)> Calls { get; } = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(ILlmRouter.GetRouteContextWindowAsync))
            {
                Assert.Equal(["Ollama", "fixture"], args!.OfType<string>());
                return Task.FromResult<int?>(65_536);
            }
            Calls.Add((method!.Name, LocalInferenceTaskScope.Required && args?.OfType<ChatToolUseRequest>().FirstOrDefault()?.Options?.LocalInferenceRoute is not null));
            return base.Invoke(method, args);
        }
    }

    [Fact]
    public async Task Detached_reports_keep_their_original_source_and_cannot_start_after_tightening_or_deletion()
    {
        var sessions = new WorkspaceSessionCatalog(Paths);
        var first = await sessions.CreateAsync(Tmp);
        var second = await sessions.CreateAsync(Tmp);
        var backlog = new InMemorySelfImprovementBacklog();
        var reporter = new SelfImprovementReporter(backlog, () => new(), privacy: sessions);
        var report = new SelfImprovementReport(SelfImprovementKind.Defect, "tool failed", "private-fixture-marker",
            Fingerprint: new string('a', 64), ConversationId: first.Id);
        Assert.NotNull(await reporter.ReportAsync(report));
        var queued = await reporter.ReportAsync(report with { ConversationId = second.Id, Details = "other task" });
        Assert.Equal(first.Id, queued!.DetailsConversationId);
        Assert.Equal(second.Id, queued.ConversationId);
        Assert.Equal("private-fixture-marker", queued.Details);
        await using var workspaces = new ScheduledRunWorkspaces((_, _, _) => throw new InvalidOperationException("Unexpected repair run"),
            (_, _) => throw new InvalidOperationException("Unexpected repair workspace"));
        var host = new SwarmCodeSelfImprovementCycleHost(new WorkspaceSessionCatalog(Paths), new(Paths), workspaces,
            new(), Paths, () => new());
        Assert.True(await host.CanRunAsync(queued));
        await sessions.SetLocalInferenceOnlyAsync(first.Id, true, 0);
        Assert.False(await host.CanRunAsync(queued));
        Assert.Null(await reporter.ReportFeatureRequestAsync("private-fixture-marker", "missing new tool", null, "decline", first.Id));
        using (LocalInferenceTaskScope.Enter(true))
            Assert.Null(await reporter.ReportFeatureRequestAsync("private-fixture-marker", "missing tool", null, "decline", second.Id));
        Assert.Single(await backlog.ListAsync());
        // Legacy writes kept the first Details and only the most recent sighting's task id.
        var legacy = queued with { Id = "legacy", DetailsSourceRecorded = false, DetailsConversationId = null,
            Fingerprint = new string('b', 64), Occurrences = 2 };
        Assert.False(await host.CanRunAsync(legacy));
        await backlog.UpsertByFingerprintAsync(legacy.Fingerprint, () => legacy, current => current);
        var repeated = await reporter.ReportAsync(report with { ConversationId = second.Id, Fingerprint = legacy.Fingerprint });
        Assert.False(repeated!.DetailsSourceRecorded);
        Assert.Null(repeated.DetailsConversationId);
        Assert.False(await host.CanRunAsync(repeated));
        await sessions.DeleteAsync(first.Id);
        Assert.False(await host.CanRunAsync(queued));
    }

    [Fact]
    public async Task Revisioned_destination_survives_selection_fork_child_restart_and_deletion()
    {
        var first = new WorkspaceSessionCatalog(Paths);
        var second = new WorkspaceSessionCatalog(Paths);
        var original = await first.CreateAsync(Tmp);
        var child = await first.CreateAsync(Tmp, parentSessionId: original.Id);
        await first.SetLocalInferenceOnlyAsync(child.Id, true, 0);
        await first.SetLocalInferenceOnlyAsync(child.Id, false, 1);
        await Task.WhenAll(first.SetLocalInferenceOnlyAsync(original.Id, true, 0),
            second.SetUserLaneAsync(original.Id, "manually-selected", "model"));
        var reopened = (await second.GetAsync(original.Id))!;
        Assert.True(reopened.LocalInferenceOnly);
        Assert.Equal("manually-selected", reopened.Selection?.Route);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.SetLocalInferenceOnlyAsync(original.Id, false, 0));
        var fork = await first.PublishForkAsync(original.Id, (_, _) => Task.CompletedTask, default);
        Assert.True(fork.LocalInferenceOnly);
        Assert.False(fork.InheritedLocalInferenceOnly);
        await second.SetLocalInferenceOnlyAsync(fork.Id, false, fork.DestinationRevision);
        var laterChild = await second.CreateAsync(Tmp, parentSessionId: original.Id);
        await first.DeleteAsync(original.Id);
        foreach (var id in new[] { child.Id, laterChild.Id })
        {
            var restricted = (await first.GetAsync(id))!;
            Assert.True(restricted.LocalInferenceOnly && restricted.InheritedLocalInferenceOnly);
            await Assert.ThrowsAsync<InvalidOperationException>(() => first.SetLocalInferenceOnlyAsync(id, false, restricted.DestinationRevision));
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.SetLocalInferenceOnlyAsync(original.Id, false, reopened.DestinationRevision));
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.EnsureAsync(original.Id, Tmp));
        Assert.Null(await second.GetAsync(original.Id));
    }
}
