using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using SwarmCode.Hosting.Agents;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Routing;

namespace SwarmCode.Hosting.Tests;

public sealed class ObservedModelRoutesTests : TempDirTest
{
    private sealed class Routes : ICodingTurnOrchestrator
    {
        public IReadOnlyList<CodingLane> Lanes => [new("fixture", "FixtureCloud", "cloud")];
        public CodingLane? ResolveLane(string? name) => Lanes[0];
        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var i = 0; i < 14; i++)
            {
                await Task.Yield();
                yield return new CodingLaneSelected("fixture-turn", new("fixture", i % 2 == 0 ? "FixtureLocal" : "FixtureCloud", "model-" + i)
                { ModelLocation = i % 2 == 0 ? CodingModelLocation.ThisDevice : CodingModelLocation.Cloud }, i + 1);
            }
            yield return new TurnCompleted("fixture-turn", "Synthetic route observation complete.", TimeSpan.Zero);
        }
    }
    [Fact]
    public async Task Actual_runner_records_bounded_selected_routes_and_restore_is_explicitly_not_live_inference()
    {
        var config = new SwarmCodeHostOptions { RepositoryRoot = Tmp, DataPaths = Paths,
            ConfigureServices = s => s.AddSingleton<ICodingTurnOrchestrator>(new Routes()) };
        string id;
        await using (var workspace = await WorkspaceHost.CreateAsync(config))
        {
            var session = await workspace.Services.GetRequiredService<WorkspaceSessionCatalog>().CreateAsync(Tmp, "Route fixture", "fixture"); id = session.Id;
            var runner = (await workspace.Services.GetRequiredService<IConversationRunnerSource>().GetRunnerAsync(id))!;
            var finished = new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            runner.TurnFinished += result => finished.TrySetResult(result);
            Assert.True(runner.TrySend("Explain this fixture", "fixture")); await finished.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var routes = runner.ObservedModelRoutes;
            Assert.Equal(12, routes.Count); Assert.Equal("model-2", routes[0].Model); Assert.Equal("model-13", routes[^1].Model);
            Assert.Equal(CodingModelLocation.ThisDevice, routes[0].Location); Assert.Equal(CodingModelLocation.Cloud, routes[^1].Location);
            var status = runner.ReadRouteStatus("fixture", "new starting choice", handOffEnabled: true);
            Assert.Equal("new starting choice", status.StartingModel);
            Assert.Equal(routes[^1], status.SelectedRoute);
            Assert.Equal(routes, status.RouteHistory);
            Assert.False(status.IsRunning);
            Assert.True(status.HasRun);
            Assert.Null(status.ReportedCostUsd);
            Assert.Null(status.ReportedRoute);
            var observed = workspace.Services.GetRequiredService<SwarmCodeAgentHost>().ObserveRuntime(id);
            Assert.Equal(routes, observed.ModelRoutes);
        }
        await using (var restored = await WorkspaceHost.CreateAsync(config))
        {
            var runner = (await restored.Services.GetRequiredService<IConversationRunnerSource>().GetRunnerAsync(id))!;
            var route = Assert.Single(runner.ObservedModelRoutes);
            Assert.Equal("model-13", route.Model); Assert.Null(route.Provider); Assert.Equal(CodingModelLocation.Unknown, route.Location);
            Assert.Contains("Saved last route", route.Origin); Assert.False(runner.IsRunning);
            var status = runner.ReadRouteStatus("fixture", "new starting choice", handOffEnabled: false);
            Assert.Equal(route, status.SelectedRoute);
            Assert.Null(status.ReportedRoute);
            Assert.Equal(CodingRefusalFallbackState.Off, status.Fallback.State);
        }
    }

    private sealed class StopAfterSelection(bool reportedIdentity) : ICodingTurnOrchestrator
    {
        public IReadOnlyList<CodingLane> Lanes { get; } =
        [
            new("first", "FixtureProvider", "primary-alias") { ModelLocation = CodingModelLocation.Cloud },
            new("selected-only", "FixtureProvider", "fallback-alias"),
        ];
        public CodingLane? ResolveLane(string? name) => Lanes[0];

        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new CodingLaneSelected("route-fixture", Lanes[0], 1);
            yield return new TurnStarted("first-execution", Guid.Empty, "Fixture");
            if (reportedIdentity)
                yield return new TurnUsageReported("first-execution", "FixtureUpstream", "resolved-model", 1, 1);
            var estimated = new ChatUsage(120, 34) { Estimated = true };
            var response = new ChatToolUseResponse { Provider = "FixtureUpstream", Model = Lanes[0].Model,
                ModelIdentity = new(null), Usage = estimated, ToolCalls = [] };
            foreach (var evt in new TurnEventMapper().Map(UsageReportedEvent.FromResponse(response, estimated),
                new("first-execution", Guid.Empty, "Fixture", DateTime.UtcNow))) yield return evt;
            yield return new TurnUsageReported("first-execution", "FixtureUpstream", "configured:primary-alias", 1, 1, CostUsd: 0.00001m);
            yield return new TurnUsageReported("unbound-review", "FixtureReview", "review-model", 1, 1);
            yield return new CodingLaneSelected("route-fixture", Lanes[1], 2);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_after_second_selection_keeps_only_confirmed_identity_and_reported_tokens(bool reportedIdentity)
    {
        var config = new SwarmCodeHostOptions { RepositoryRoot = Tmp, DataPaths = Paths,
            ConfigureServices = s => s.AddSingleton<ICodingTurnOrchestrator>(new StopAfterSelection(reportedIdentity)) };
        await using var workspace = await WorkspaceHost.CreateAsync(config);
        var session = await workspace.Services.GetRequiredService<WorkspaceSessionCatalog>().CreateAsync(Tmp, "Route fixture", "first");
        var runner = (await workspace.Services.GetRequiredService<IConversationRunnerSource>().GetRunnerAsync(session.Id))!;
        var secondSelected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Changed += () => { if (runner.ActiveLane == "selected-only") secondSelected.TrySetResult(); };
        runner.TurnFinished += result => finished.TrySetResult(result);
        Assert.True(runner.TrySend("Explain this fixture", "first"));
        await secondSelected.Task.WaitAsync(TimeSpan.FromSeconds(15));
        runner.Cancel();
        Assert.True((await finished.Task.WaitAsync(TimeSpan.FromSeconds(15))).Cancelled);

        var status = runner.ReadRouteStatus("first", "primary-alias", handOffEnabled: true);
        Assert.Equal("selected-only", status.SelectedRoute?.Lane);
        Assert.Equal(reportedIdentity ? 6L : 4L, runner.ReportedTokens);
        if (reportedIdentity)
        {
            Assert.Equal("first", status.ReportedRoute?.Lane);
            Assert.Equal("FixtureUpstream", status.ReportedRoute?.Provider);
            Assert.Equal("resolved-model", status.ReportedRoute?.Model);
            Assert.Equal(CodingModelLocation.Unknown, status.ReportedRoute?.Location);
        }
        else Assert.Null(status.ReportedRoute);
        Assert.Equal(0.00001m, status.ReportedCostUsd);
    }
}
