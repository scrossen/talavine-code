using SwarmCore.Coding.Agents;

namespace SwarmCore.Coding.Tests;

public sealed class AgentRecoveryTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Utc = new(2026, 10, 25, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Utc;
        public void Advance(int seconds) => Utc = Utc.AddSeconds(seconds);
    }

    private sealed class Host : IAgentTeamHost
    {
        private int _next;
        public int Deliveries;
        public bool Accept = true;
        public bool Busy;
        public AgentReportReadiness Readiness = AgentReportReadiness.Ready;
        public AgentRuntimeObservation? Observation;
        public Func<Task<bool>>? Dispatch;
        public Task<string> CreateConversationAsync(string parent, string title, string? lane, string? model, CancellationToken ct)
            => Task.FromResult($"child{++_next}");
        public Task<bool> StartTurnAsync(string id, string message, string? lane, string? model, CancellationToken ct) => Task.FromResult(true);
        public bool IsBusy(string id) => Busy;
        public void Cancel(string id) { }
        public AgentReportReadiness ReportReadiness(string id) => Readiness;
        public AgentRuntimeObservation? ObserveRuntime(string id) => Observation;
        public Task<bool> DeliverAsync(string id, string text, CancellationToken ct)
        {
            Interlocked.Increment(ref Deliveries);
            return Dispatch?.Invoke() ?? Task.FromResult(Accept);
        }
    }

    private static AgentTeam Team(Host host, Clock clock, IAgentTeamStore? store = null, int attempts = 3, int timeoutSeconds = 30)
    {
        var team = new AgentTeam(store ?? new InMemoryAgentTeamStore(), () => new()
        {
            RecoveryIntervalSeconds = 3600, HandoffRetrySeconds = 10, HandoffMaxAttempts = attempts,
            HandoffDeliveryTimeoutSeconds = timeoutSeconds,
        }, time: clock);
        team.AttachHost(host);
        return team;
    }

    private static Task Finish(AgentTeam team, string id, string result = "Verified output")
        => team.ReportTurnFinishedAsync(id, new(true, false, null, result, 1));

    [Fact]
    public async Task Status_requires_fresh_ordered_evidence_and_separates_presence_from_activity()
    {
        var host = new Host(); var clock = new Clock();
        await using var team = Team(host, clock);
        var child = await team.SpawnAsync("parent", new("Work"));
        Assert.Equal("Status unknown", team.Get(child.Id)!.RuntimeStatus!.Label);
        var at = clock.Utc.UtcDateTime;
        team.ReportRuntime(child.Id, new(2, at, AgentPresence.Present, AgentActivity.Working, AgentResumability.Live,
            1, "Waiting for approval"));
        Assert.Equal("Needs your input", team.Get(child.Id)!.RuntimeStatus!.Label);
        team.ReportRuntime(child.Id, new(1, at, AgentPresence.Absent, AgentActivity.Idle, AgentResumability.Resumable));
        Assert.Equal(1, team.Get(child.Id)!.RuntimeStatus!.NeedsInputCount);
        clock.Advance(46);
        Assert.Equal("Status unknown", team.Get(child.Id)!.RuntimeStatus!.Label);
        Assert.Equal(AgentState.Running, team.Get(child.Id)!.State); // uncertainty never ends or restarts work
        host.Observation = new(3, clock.Utc.UtcDateTime, AgentPresence.Present, AgentActivity.Unknown, AgentResumability.Live);
        await team.RecoverAsync();
        Assert.Equal(AgentPresence.Present, team.Get(child.Id)!.RuntimeStatus!.Presence);
        Assert.Equal("Status unknown", team.Get(child.Id)!.RuntimeStatus!.Label);
        Assert.NotNull(AgentView.From(team.Get(child.Id)!, clock.Utc.UtcDateTime).RuntimeStatus);
        host.Observation = host.Observation with { Sequence = 4, Activity = AgentActivity.Working, ActivityObservedUtc = at };
        await team.RecoverAsync();
        Assert.Equal(AgentPresence.Present, team.Get(child.Id)!.RuntimeStatus!.Presence);
        Assert.Equal(AgentActivity.Unknown, team.Get(child.Id)!.RuntimeStatus!.Activity); // a heartbeat cannot invent progress
    }

    [Fact]
    public async Task Rejected_notification_retries_after_backoff_without_repeating_child_work()
    {
        var host = new Host { Accept = false }; var clock = new Clock();
        await using var team = Team(host, clock);
        var child = await team.SpawnAsync("parent", new("Work"));
        await Finish(team, child.Id);
        Assert.False(team.Get(child.Id)!.ResultDelivered);
        await team.RecoverAsync();
        Assert.Equal(1, host.Deliveries);
        host.Accept = true; clock.Advance(10);
        await team.RecoverAsync(); await team.RecoverAsync();
        Assert.Equal(2, host.Deliveries);
        Assert.Equal(1, team.Get(child.Id)!.Turns);
        Assert.True(team.Get(child.Id)!.ResultDelivered);
        Assert.Equal(AgentHandoffState.Accepted, team.Get(child.Id)!.Handoff!.State);
    }

    [Fact]
    public async Task Rejection_exhaustion_is_visible_and_can_be_collected_without_resending()
    {
        var host = new Host { Accept = false }; var clock = new Clock();
        await using var team = Team(host, clock, attempts: 2);
        var child = await team.SpawnAsync("parent", new("Work"));
        await Finish(team, child.Id); clock.Advance(10); await team.RecoverAsync();
        clock.Advance(100); await team.RecoverAsync();
        Assert.Equal(2, host.Deliveries);
        Assert.Equal(AgentHandoffState.NeedsAttention, team.Get(child.Id)!.Handoff!.State);
        Assert.NotNull(team.Get(child.Id)!.Handoff!.Attention);
        var reports = await team.WaitAsync("parent", null, true, TimeSpan.FromSeconds(1));
        Assert.Equal("Verified output", Assert.Single(reports).Result);
        Assert.Equal(AgentHandoffState.Collected, team.Get(child.Id)!.Handoff!.State);
        Assert.Empty(await team.WaitAsync("parent", null, true, TimeSpan.FromSeconds(1)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exception_or_cancellation_after_dispatch_is_uncertain_and_never_retried(bool cancellation)
    {
        var host = new Host { Dispatch = () => cancellation ? Task.FromCanceled<bool>(new(true)) : Task.FromException<bool>(new IOException()) };
        var clock = new Clock();
        await using var team = Team(host, clock);
        var child = await team.SpawnAsync("parent", new("Work"));
        await Finish(team, child.Id); clock.Advance(100); await team.RecoverAsync();
        Assert.Equal(1, host.Deliveries);
        Assert.Equal(AgentHandoffState.Uncertain, team.Get(child.Id)!.Handoff!.State);
        Assert.False(team.Get(child.Id)!.ResultDelivered);
    }

    [Fact]
    public async Task Timeout_is_uncertain_even_if_the_host_later_accepts_the_report()
    {
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new Host { Dispatch = () => release.Task }; var clock = new Clock();
        await using var team = Team(host, clock, timeoutSeconds: 1);
        var child = await team.SpawnAsync("parent", new("Work"));
        try
        {
            await Finish(team, child.Id).WaitAsync(TimeSpan.FromSeconds(5));
            release.TrySetResult(true);
            clock.Advance(100); await team.RecoverAsync();
            Assert.Equal(AgentHandoffState.Uncertain, team.Get(child.Id)!.Handoff!.State);
            Assert.Equal(1, host.Deliveries);
        }
        finally { release.TrySetResult(true); }
    }

    [Fact]
    public async Task Deferred_parent_does_not_consume_attempts_or_resume_paused_work()
    {
        var host = new Host { Readiness = AgentReportReadiness.Deferred }; var clock = new Clock();
        await using var team = Team(host, clock);
        var child = await team.SpawnAsync("parent", new("Work"));
        await Finish(team, child.Id); await team.RecoverAsync();
        Assert.Equal(0, host.Deliveries);
        Assert.Equal(0, team.Get(child.Id)!.Handoff!.Attempts);
        host.Readiness = AgentReportReadiness.Ready;
        await team.RecoverAsync();
        Assert.Equal(1, host.Deliveries);
    }

    [Fact]
    public async Task Concurrent_recovery_does_not_duplicate_a_dispatch()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new Host { Dispatch = () => { entered.TrySetResult(); return release.Task; } };
        var clock = new Clock();
        await using var team = Team(host, clock);
        var child = await team.SpawnAsync("parent", new("Work"));
        var finished = Finish(team, child.Id);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try { await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => team.RecoverAsync())); Assert.Equal(1, host.Deliveries); }
        finally { release.TrySetResult(true); }
        await finished;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_acknowledgement_cannot_overwrite_new_result_or_resurrect_deleted_agent(bool delete)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new InMemoryAgentTeamStore(); var clock = new Clock();
        var host = new Host { Dispatch = () => { entered.TrySetResult(); return release.Task; } };
        await using var team = Team(host, clock, store);
        var child = await team.SpawnAsync("parent", new("Work"));
        var finished = Finish(team, child.Id);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            if (delete) Assert.True(await team.ForgetAsync(child.Id));
            else
            {
                await team.SendAsync("parent", child.Id, "A different task");
                await Finish(team, child.Id, "New result");
            }
        }
        finally { release.TrySetResult(true); }
        await finished; await team.FlushAsync();
        if (delete) { Assert.Null(team.Get(child.Id)); Assert.Empty(await store.LoadAsync(default)); }
        else { Assert.Equal("New result", team.Get(child.Id)!.Result); Assert.False(team.Get(child.Id)!.ResultDelivered); }
    }

    [Fact]
    public async Task File_store_restart_preserves_retry_budget_and_ambiguity_without_replaying()
    {
        var directory = Talavine.TestSupport.TestTempRoot.CreateDirectory("agent-recovery");
        try
        {
            var store = new JsonFileAgentTeamStore(directory); var clock = new Clock();
            var host = new Host { Accept = false };
            await using (var team = Team(host, clock, store))
            {
                var child = await team.SpawnAsync("parent", new("Work")); await Finish(team, child.Id);
            }
            clock.Advance(10);
            await using (var restarted = Team(host, clock, store))
            {
                await restarted.RecoverAsync(); await restarted.FlushAsync();
                Assert.Equal(2, Assert.Single(restarted.Snapshot()).Handoff!.Attempts);
            }
            var saved = Assert.Single(await store.LoadAsync(default));
            await store.SaveAsync(saved with { Handoff = saved.Handoff! with { State = AgentHandoffState.Dispatching } }, default);
            await using (var restarted = Team(host, clock, store))
            {
                clock.Advance(100); await restarted.RecoverAsync();
                Assert.Equal(AgentHandoffState.Uncertain, Assert.Single(restarted.Snapshot()).Handoff!.State);
                Assert.Equal(2, host.Deliveries);
                Assert.Equal("Verified output", Assert.Single(restarted.Snapshot()).Result);
            }
        }
        finally { Assert.True(Talavine.TestSupport.TestTempRoot.DeleteDirectory(directory)); }
    }

    private sealed class FailingStore : IAgentTeamStore
    {
        private readonly InMemoryAgentTeamStore _store = new();
        public Task<IReadOnlyList<AgentRecord>> LoadAsync(CancellationToken ct) => _store.LoadAsync(ct);
        public Task DeleteAsync(string id, CancellationToken ct) => _store.DeleteAsync(id, ct);
        public Task SaveAsync(AgentRecord record, CancellationToken ct) => record.Handoff?.State == AgentHandoffState.Dispatching
            ? Task.FromException(new IOException("Disk unavailable")) : _store.SaveAsync(record, ct);
    }

    [Fact]
    public async Task Independent_file_writers_reject_competing_edits_and_delete_then_save()
    {
        var directory = Talavine.TestSupport.TestTempRoot.CreateDirectory("agent-writers");
        try
        {
            var a = new JsonFileAgentTeamStore(directory);
            var initial = new AgentRecord { Id = "child", ParentId = "parent", RootId = "parent", Title = "Work", Task = "Work" };
            await a.SaveAsync(initial, default);
            var b = new JsonFileAgentTeamStore(directory);
            var baseline = Assert.Single(await b.LoadAsync(default));
            await a.SaveAsync(initial with { Result = "Newer result", ResultDelivered = true }, default);
            await Assert.ThrowsAsync<InvalidOperationException>(() => b.SaveAsync(baseline with { Activity = "Old edit" }, default));
            baseline = Assert.Single(await b.LoadAsync(default));
            await b.SaveAsync(baseline with { ResultDelivered = false, Result = null }, default); // intentional clears
            Assert.Null(Assert.Single(await b.LoadAsync(default)).Result);
            await a.LoadAsync(default);
            await a.DeleteAsync(initial.Id, default);
            await Assert.ThrowsAsync<InvalidOperationException>(() => b.SaveAsync(baseline, default));
            Assert.Empty(await new JsonFileAgentTeamStore(directory).LoadAsync(default));
        }
        finally { Assert.True(Talavine.TestSupport.TestTempRoot.DeleteDirectory(directory)); }
    }

    [Fact]
    public async Task Failed_durable_dispatch_marker_prevents_physical_delivery()
    {
        var host = new Host(); var clock = new Clock();
        await using var team = Team(host, clock, new FailingStore());
        var child = await team.SpawnAsync("parent", new("Work")); await Finish(team, child.Id);
        Assert.Equal(0, host.Deliveries);
        Assert.False(team.Get(child.Id)!.ResultDelivered);
    }
}
