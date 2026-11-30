using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SwarmCode.Hosting;
using SwarmCore.Agent.Continual;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Computer;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Routing;

namespace SwarmCode.App.Tests;

public sealed partial class RuntimeSettingsLifecycleTests
{
    [Fact]
    public async Task Saved_settings_apply_between_goal_attempts_without_resuming_or_replaying_the_goal()
    {
        var script = new GoalScript();
        await using var fixture = await OpenGoalFixtureAsync(script);
        var runner = (await fixture.State.GetRunnerAsync(fixture.Session.Id))!;
        try
        {
            Assert.True(await runner.StartGoalAsync("Keep inspecting the synthetic fixture until accepted", "test",
                CodingPermissionMode.Ask, false, "selected-model"));
            await script.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var original = fixture.State.Workspace;
            var id = runner.Goal!.Id;
            await fixture.SaveAsync("computer", """{"chromeCdpEndpoint":"ws://127.0.0.1:12345/devtools/browser/synthetic","usePersonalChrome":false}""");
            Assert.Same(original, fixture.State.Workspace);
            script.ReleaseFirst.TrySetResult();
            var second = await script.Second.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal("ws://127.0.0.1:12345/devtools/browser/synthetic", second.Endpoint);
            Assert.NotSame(original, fixture.State.Workspace);
            await UntilAsync(() => fixture.State.TryGetRunner(fixture.Session.Id)?.Goal?.Status == ContinualObjectiveStatus.Completed);
            var goal = (await fixture.State.Goals.GetAsync(id))!;
            Assert.Equal(id, second.Request.GoalId);
            Assert.Equal(2, goal.AttemptCount);
            Assert.Null(CodingGoalPayload.Read(goal).LastUserControl);
            Assert.Single(goal.Receipts);
            Assert.Single(goal.Receipts.Select(x => x.ToolCallId).Distinct());
            Assert.Equal(CodingPermissionMode.Ask, second.Request.Permissions!.Mode);
            Assert.False(second.Request.AllowHandOff);
            Assert.Equal("selected-model", second.Request.ModelOverride);
        }
        finally { script.ReleaseFirst.TrySetResult(); runner.Cancel(); }
    }

    [Fact]
    public async Task Stop_on_published_replacement_before_continuation_admission_vetoes_handoff()
    {
        var script = new GoalScript();
        await using var fixture = await OpenGoalFixtureAsync(script);
        var originalWorkspace = fixture.State.Workspace;
        var original = (await fixture.State.GetRunnerAsync(fixture.Session.Id))!;
        ConversationRunner? replacement = null;
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopOnce = 0;
        void StopPublishedReplacement()
        {
            if (ReferenceEquals(fixture.State.Workspace, originalWorkspace)
                || fixture.State.TryGetRunner(fixture.Session.Id) is not { } published
                || ReferenceEquals(published, original) || Interlocked.Exchange(ref stopOnce, 1) != 0) return;
            replacement = published;
            // LoadHistory raises Changed after publication, before OpenRunnerAsync returns to
            // ContinueRuntimeGoalsAsync. Stop must precede its call to continuation admission.
            published.Cancel();
            stopped.TrySetResult();
        }
        fixture.State.Changed += StopPublishedReplacement;
        try
        {
            Assert.True(await original.StartGoalAsync("Keep inspecting the synthetic fixture until accepted", "test"));
            await script.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var id = original.Goal!.Id;
            await fixture.SaveAsync("computer", """{"chromeCdpEndpoint":"ws://127.0.0.1:12345/devtools/browser/synthetic"}""");
            script.ReleaseFirst.TrySetResult();
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await fixture.AppliedAsync();
            Assert.NotNull(replacement);
            Assert.NotSame(original, replacement);
            await UntilAsync(() => !replacement.IsRunning);
            Assert.False(script.Second.Task.IsCompleted);
            var retained = (await fixture.State.Goals.GetAsync(id))!;
            Assert.Equal(ContinualObjectiveStatus.RetryScheduled, retained.Status);
            Assert.Equal(1, retained.AttemptCount);
            Assert.Null(CodingGoalPayload.Read(retained).LastUserControl);
            Assert.Single(retained.Receipts);
        }
        finally
        {
            fixture.State.Changed -= StopPublishedReplacement;
            script.ReleaseFirst.TrySetResult();
            replacement?.Cancel();
            original.Cancel();
        }
    }

    private static Task<Fixture> OpenGoalFixtureAsync(GoalScript script)
    {
        return Fixture.OpenAsync(services =>
        {
            services.RemoveAll<DecisionSessionCoordinator>();
            if (script.Clock is not null)
            {
                services.AddSingleton<SwarmCode.Hosting.Goals.FileCodingGoalStore>(sp =>
                    new(sp.GetRequiredService<SwarmCodeDataPaths>(), script.Clock));
                services.AddSingleton<ICodingGoalStore>(sp => sp.GetRequiredService<SwarmCode.Hosting.Goals.FileCodingGoalStore>());
            }
            services.AddSingleton<ICodingTurnOrchestrator>(sp => new GoalTurn(script, sp.GetRequiredService<IOptions<CodingComputerOptions>>().Value));
            services.AddSingleton(sp => new CodingGoalOrchestrator(sp.GetRequiredService<ICodingTurnOrchestrator>(),
                sp.GetRequiredService<ICodingGoalStore>(), new GoalAcceptance(),
                time: script.Clock,
                options: new() { BaseRetryDelay = script.RetryDelay, MaximumRetryDelay = script.RetryDelay,
                    VerificationRetryDelay = script.RetryDelay, PollInterval = TimeSpan.FromMilliseconds(10) },
                runtimeHandoff: sp.GetService<ICodingGoalRuntimeHandoff>()));
        });
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("cancel")]
    [InlineData("edit")]
    [InlineData("stop")]
    public async Task Newer_control_or_edit_during_settings_handoff_prevents_old_continuation(string change)
    {
        var script = new GoalScript();
        await using var fixture = await OpenGoalFixtureAsync(script);
        fixture.HoldStartup = true;
        var runner = (await fixture.State.GetRunnerAsync(fixture.Session.Id))!;
        Assert.True(await runner.StartGoalAsync("Keep inspecting the synthetic fixture until accepted", "test",
            CodingPermissionMode.Ask, false, "selected-model"));
        try
        {
            await script.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var id = runner.Goal!.Id;
            await fixture.SaveAsync("computer", """{"chromeCdpEndpoint":"ws://127.0.0.1:12345/devtools/browser/synthetic"}""");
            script.ReleaseFirst.TrySetResult();
            await fixture.StartupEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var settled = (await fixture.State.Goals.GetAsync(id))!;
            Assert.Null(settled.LeaseToken);
            Assert.Single(settled.Receipts);
            Assert.Equal(1, settled.AttemptCount);
            if (change == "pause") await runner.PauseGoalAsync();
            else if (change == "cancel") await runner.CancelGoalAsync();
            else if (change == "stop") runner.Cancel();
            else Assert.True(await fixture.State.Goals.UpdateAsync(id, settled.Version, "A newer authenticated objective", DateTimeOffset.UtcNow));
            var controlled = (await fixture.State.Goals.GetAsync(id))!;
            fixture.StartupRelease.TrySetResult();
            await fixture.AppliedAsync();
            Assert.False(script.Second.Task.IsCompleted);
            var after = (await fixture.State.Goals.GetAsync(id))!;
            Assert.Equal(controlled.Version, after.Version);
            Assert.Equal(controlled.Status, after.Status);
            Assert.Equal(controlled.ObjectiveText, after.ObjectiveText);
            Assert.Equal(controlled.Receipts, after.Receipts);
        }
        finally { script.ReleaseFirst.TrySetResult(); fixture.StartupRelease.TrySetResult(); runner.Cancel(); }
    }

    [Fact]
    public async Task Failed_settings_reload_retains_the_settled_goal_without_dispatch_or_error_spin()
    {
        var script = new GoalScript();
        await using var fixture = await OpenGoalFixtureAsync(script);
        fixture.Fail = true;
        var original = fixture.State.Workspace;
        var runner = (await fixture.State.GetRunnerAsync(fixture.Session.Id))!;
        Assert.True(await runner.StartGoalAsync("Keep inspecting the synthetic fixture until accepted", "test",
            CodingPermissionMode.Ask, false, "selected-model"));
        try
        {
            await script.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var id = runner.Goal!.Id;
            await fixture.SaveAsync("computer", """{"chromeCdpEndpoint":"ws://127.0.0.1:12345/devtools/browser/synthetic"}""");
            script.ReleaseFirst.TrySetResult();
            await UntilAsync(() => fixture.Builds >= 2 && fixture.ReloadTask.IsCompleted);
            var settled = (await fixture.State.Goals.GetAsync(id))!;
            Assert.Equal(ContinualObjectiveStatus.RetryScheduled, settled.Status);
            Assert.Null(settled.LeaseToken);
            Assert.Null(CodingGoalPayload.Read(settled).LastUserControl);
            Assert.Single(settled.Receipts);
            Assert.False(script.Second.Task.IsCompleted);
            Assert.Same(original, fixture.State.Workspace);
            Assert.True(fixture.Pending);
            var builds = fixture.Builds;
            await Task.Delay(350);
            Assert.Equal(builds, fixture.Builds);
            fixture.Fail = false;
            // A new independent saved request retries the existing activation, not the action.
            await fixture.SaveAsync("computer", """{"usePersonalChrome":false}""");
            var second = await script.Second.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(id, second.Request.GoalId);
            Assert.Equal("ws://127.0.0.1:12345/devtools/browser/synthetic", second.Endpoint);
            await UntilAsync(() => fixture.State.TryGetRunner(fixture.Session.Id)?.Goal?.Status == ContinualObjectiveStatus.Completed);
            var done = (await fixture.State.Goals.GetAsync(id))!;
            Assert.Equal(2, done.AttemptCount);
            Assert.Single(done.Receipts);
            Assert.Null(CodingGoalPayload.Read(done).LastUserControl);
        }
        finally { script.ReleaseFirst.TrySetResult(); runner.Cancel(); }
    }

    [Fact]
    public async Task Queued_user_message_drains_before_reload_and_same_goal_continues_with_new_settings()
    {
        var script = new GoalScript();
        await using var fixture = await OpenGoalFixtureAsync(script);
        var runner = (await fixture.State.GetRunnerAsync(fixture.Session.Id))!;
        Assert.True(await runner.StartGoalAsync("Keep inspecting the synthetic fixture until accepted", "test",
            CodingPermissionMode.Ask, false, "selected-model"));
        try
        {
            await script.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var id = runner.Goal!.Id;
            Assert.True(await runner.EnqueueAsync("Inspect the queued synthetic note", "test", CodingPermissionMode.Ask, false, "selected-model"));
            Assert.Single(runner.QueuedMessages);
            await fixture.SaveAsync("computer", """{"chromeCdpEndpoint":"ws://127.0.0.1:12345/devtools/browser/synthetic"}""");
            script.ReleaseFirst.TrySetResult();
            var queued = await script.Queued.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("Inspect the queued synthetic note", queued.UserMessage);
            var second = await script.Second.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(id, second.Request.GoalId);
            Assert.Equal("ws://127.0.0.1:12345/devtools/browser/synthetic", second.Endpoint);
            await UntilAsync(() => fixture.State.TryGetRunner(fixture.Session.Id)?.Goal?.Status == ContinualObjectiveStatus.Completed);
            var reopened = fixture.State.TryGetRunner(fixture.Session.Id)!;
            Assert.Empty(reopened.QueuedMessages);
            Assert.Contains(reopened.Entries.OfType<UserEntry>(), x => x.Text == "Inspect the queued synthetic note");
            Assert.Single((await fixture.State.Goals.GetAsync(id))!.Receipts);
        }
        finally { script.ReleaseFirst.TrySetResult(); runner.Cancel(); }
    }

    [Fact]
    public async Task Unsettled_action_receipts_continue_only_through_read_only_reconciliation()
    {
        var script = new GoalScript { UnknownOutcome = true };
        await using var fixture = await OpenGoalFixtureAsync(script);
        var runner = (await fixture.State.GetRunnerAsync(fixture.Session.Id))!;
        Assert.True(await runner.StartGoalAsync("Keep inspecting the synthetic fixture until accepted", "test"));
        try
        {
            await script.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var id = runner.Goal!.Id;
            await fixture.SaveAsync("computer", """{"chromeCdpEndpoint":"ws://127.0.0.1:12345/devtools/browser/synthetic"}""");
            script.ReleaseFirst.TrySetResult();
            var inspection = await script.Second.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(inspection.Request.PlanMode);
            Assert.True(inspection.Request.ReviewOnly);
            Assert.False(inspection.Request.AllowNativeLanes);
            await UntilAsync(() => fixture.State.TryGetRunner(fixture.Session.Id)?.Goal?.Status == ContinualObjectiveStatus.Uncertain);
            var held = (await fixture.State.Goals.GetAsync(id))!;
            Assert.Equal(ContinualObjectiveStatus.Uncertain, held.Status);
            Assert.Null(CodingGoalPayload.Read(held).LastUserControl);
            Assert.Equal("read-once", Assert.Single(held.Receipts).ToolCallId);
            Assert.Equal("ws://127.0.0.1:12345/devtools/browser/synthetic", inspection.Endpoint);
        }
        finally { script.ReleaseFirst.TrySetResult(); runner.Cancel(); }
    }

    [Fact]
    public async Task Settings_handoff_retains_a_future_retry_deadline_instead_of_dispatching_early()
    {
        var clock = new GoalClock();
        var script = new GoalScript { Clock = clock, RetryDelay = TimeSpan.FromHours(1) };
        await using var fixture = await OpenGoalFixtureAsync(script);
        fixture.HoldStartup = true;
        var runner = (await fixture.State.GetRunnerAsync(fixture.Session.Id))!;
        Assert.True(await runner.StartGoalAsync("Keep inspecting the synthetic fixture until accepted", "test"));
        try
        {
            await script.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var id = runner.Goal!.Id;
            await fixture.SaveAsync("computer", """{"chromeCdpEndpoint":"ws://127.0.0.1:12345/devtools/browser/synthetic"}""");
            script.ReleaseFirst.TrySetResult();
            await fixture.StartupEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var settled = (await fixture.State.Goals.GetAsync(id))!;
            var deadline = settled.NextAttemptAtUtc;
            Assert.True(deadline > clock.GetUtcNow());
            fixture.StartupRelease.TrySetResult();
            await fixture.AppliedAsync();
            Assert.False(script.Second.Task.IsCompleted);
            var waiting = (await fixture.State.Goals.GetAsync(id))!;
            Assert.Equal(settled.Version, waiting.Version);
            Assert.Equal(deadline, waiting.NextAttemptAtUtc);
            Assert.Equal(1, waiting.AttemptCount);
            clock.Advance(TimeSpan.FromHours(1));
            var second = await script.Second.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(id, second.Request.GoalId);
            Assert.Equal("ws://127.0.0.1:12345/devtools/browser/synthetic", second.Endpoint);
            await UntilAsync(() => fixture.State.TryGetRunner(fixture.Session.Id)?.Goal?.Status == ContinualObjectiveStatus.Completed);
        }
        finally { script.ReleaseFirst.TrySetResult(); fixture.StartupRelease.TrySetResult(); runner.Cancel(); }
    }

    [Fact]
    public async Task A_newer_saved_settings_request_during_handoff_applies_before_continuation()
    {
        var script = new GoalScript();
        await using var fixture = await OpenGoalFixtureAsync(script);
        fixture.HoldStartup = true;
        var runner = (await fixture.State.GetRunnerAsync(fixture.Session.Id))!;
        Assert.True(await runner.StartGoalAsync("Keep inspecting the synthetic fixture until accepted", "test"));
        try
        {
            await script.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await fixture.SaveAsync("computer", """{"chromeCdpEndpoint":"ws://127.0.0.1:12345/devtools/browser/first"}""");
            script.ReleaseFirst.TrySetResult();
            await fixture.StartupEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await fixture.SaveAsync("computer", """{"chromeCdpEndpoint":"ws://127.0.0.1:12345/devtools/browser/newer"}""");
            fixture.StartupRelease.TrySetResult();
            var second = await script.Second.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal("ws://127.0.0.1:12345/devtools/browser/newer", second.Endpoint);
            Assert.Equal(3, fixture.Builds);
            await UntilAsync(() => fixture.State.TryGetRunner(fixture.Session.Id)?.Goal?.Status == ContinualObjectiveStatus.Completed);
        }
        finally { script.ReleaseFirst.TrySetResult(); fixture.StartupRelease.TrySetResult(); runner.Cancel(); }
    }

    private sealed class GoalClock : TimeProvider
    {
        // The audit contract rejects wall-clock-future evidence. Advance a historical
        // engine/store clock while retaining deterministic retry timing.
        private long _ticks = DateTimeOffset.UtcNow.AddHours(-2).Ticks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private sealed class GoalScript
    {
        public TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<(CodingTurnRequest Request, string? Endpoint)> Second { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<CodingTurnRequest> Queued { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool UnknownOutcome;
        public GoalClock? Clock;
        public TimeSpan RetryDelay = TimeSpan.FromTicks(1);
        public int Calls;
    }
    private sealed class GoalTurn(GoalScript script, CodingComputerOptions computer) : ICodingTurnOrchestrator
    {
        private static readonly CodingLane Lane = new("test", "Test", "selected-model");
        public IReadOnlyList<CodingLane> Lanes => [Lane];
        public CodingLane? ResolveLane(string? name) => Lane;
        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            if (request.GoalId is null)
            {
                script.Queued.TrySetResult(request);
                yield return new TurnCompleted(request.ConversationId, "Queued note inspected", TimeSpan.Zero);
                yield break;
            }
            var call = Interlocked.Increment(ref script.Calls);
            yield return new CodingLaneSelected(request.ConversationId, Lane, 1);
            if (call == 1)
            {
                script.FirstEntered.TrySetResult();
                await script.ReleaseFirst.Task.WaitAsync(ct);
                yield return new ToolCallStarted(request.ConversationId, "read-once", "fixture.read",
                    new System.Text.Json.Nodes.JsonObject()) { SideEffect = script.UnknownOutcome ? ToolSideEffect.ExternalSend : ToolSideEffect.ReadOnly };
                if (script.UnknownOutcome) throw new InvalidOperationException("Synthetic outcome was not saved");
                yield return new ToolCallCompleted(request.ConversationId, "read-once", "fixture.read", "synthetic evidence",
                    false, TimeSpan.Zero) { SideEffect = ToolSideEffect.ReadOnly };
            }
            else script.Second.TrySetResult((request, computer.ChromeCdpEndpoint));
            yield return new TurnCompleted(request.ConversationId, "synthetic candidate", TimeSpan.Zero);
        }
    }
    private sealed class GoalAcceptance : IContinualObjectiveAcceptanceService
    {
        public Task<ContinualAcceptanceVerdict> EvaluateAsync(ContinualAcceptanceRequest request, CancellationToken ct = default)
            => Task.FromResult(request.Objective!.AttemptCount == 1
                ? new ContinualAcceptanceVerdict(ContinualAcceptanceOutcome.Retry, "One further inspection")
                : ContinualAcceptanceVerdict.Delivered);
    }
}
