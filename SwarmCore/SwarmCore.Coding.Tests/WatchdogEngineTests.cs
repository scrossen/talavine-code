using SwarmCore.Coding.Supervision;

namespace SwarmCore.Coding.Tests;

public sealed class WatchdogEngineTests
{
    private sealed class Clock : TimeProvider { public DateTimeOffset Now = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Now; }
    private sealed class Store(SupervisionState state) : ISupervisionStateStore
    {
        public SupervisionState State = state;
        public Action<Store>? AfterClaim;
        public Task<SupervisionState> ReadAsync(CancellationToken ct = default) => Task.FromResult(State);
        public Task<SupervisionState> UpdateAsync(Func<SupervisionState, SupervisionState?> edit, CancellationToken ct = default)
        {
            var before = State; var changed = edit(before); if (changed is not null) State = changed;
            var result = State;
            if (changed?.RestartToken is not null && before.RestartToken is null) AfterClaim?.Invoke(this);
            return Task.FromResult(result);
        }
    }
    private sealed class Driver(Clock clock) : ISupervisedProcessControl
    {
        public bool Alive = true, Matches = true, UncertainStart, UnverifiableIdentity;
        public int Stops, Starts, ExitUnverifiableProbes;
        public Action? OnStop;
        public bool IsExactProcessAlive(SupervisorHost h)
        {
            if (UnverifiableIdentity || !Alive && ExitUnverifiableProbes-- > 0) throw new IOException("Unknown process identity");
            return Alive;
        }
        public bool ArtifactMatches(SupervisionState s) => Matches;
        public Task VerifyArtifactAsync(string executable, CancellationToken ct) => Task.CompletedTask;
        public void StopExact(SupervisorHost h) { Stops++; Alive = false; OnStop?.Invoke(); }
        public SupervisorHost StartExact(SupervisionState s, string token)
        { Starts++; if (UncertainStart) throw new IOException("Spawn acknowledgment lost"); return new("starting-" + token, 2, 2, s.Executable!, clock.Now, clock.Now, 0); }
    }
    private static SupervisionState Hung(Clock c) => new() { Mode = SupervisionMode.Active, Exit = SupervisorExit.Running,
        Executable = "/owned/app", Goals = [new(Guid.NewGuid(), "fixture", "digest")],
        Host = new("first", 1, 1, "/owned/app", c.Now, c.Now.AddMinutes(-3), 1) };
    [Fact] public async Task Recovered_dispatcher_after_claim_is_not_killed()
    {
        var c = new Clock(); var s = new Store(Hung(c)); var p = new Driver(c);
        s.AfterClaim = state => state.State = state.State with { Host = state.State.Host! with { UiAt = c.Now, Sequence = 2 } };
        await new WatchdogEngine(s, p, () => false, c).TickAsync();
        Assert.Equal(0, p.Stops); Assert.Equal(0, p.Starts); Assert.Equal(0, s.State.Restarts); Assert.Null(s.State.RestartToken);
    }
    [Fact] public async Task Pause_after_claim_fences_all_process_effects()
    {
        var c = new Clock(); var s = new Store(Hung(c)); var p = new Driver(c);
        s.AfterClaim = state => state.State = state.State with { Generation = 2, Mode = SupervisionMode.Shadow };
        await new WatchdogEngine(s, p, () => false, c).TickAsync();
        Assert.Equal(0, p.Stops); Assert.Equal(0, p.Starts);
    }
    [Fact] public async Task Newer_control_after_stop_fences_launch()
    {
        var c = new Clock(); var s = new Store(Hung(c)); var p = new Driver(c);
        p.OnStop = () => s.State = s.State with { Generation = 2, Exit = SupervisorExit.UserQuit };
        await new WatchdogEngine(s, p, () => false, c).TickAsync();
        Assert.Equal(1, p.Stops); Assert.Equal(0, p.Starts);
    }
    [Fact] public async Task Installation_owner_arriving_after_claim_keeps_exclusive_control()
    {
        var c = new Clock(); var s = new Store(Hung(c)); var p = new Driver(c); var installing = false;
        s.AfterClaim = _ => installing = true;
        await new WatchdogEngine(s, p, () => installing, c).TickAsync();
        Assert.Equal(0, p.Stops); Assert.Equal(0, p.Starts);
    }
    [Fact] public async Task Backoff_and_circuit_survive_recreated_watchdog()
    {
        var c = new Clock(); var s = new Store(Hung(c)); var p = new Driver(c) { Alive = false };
        for (var i = 0; i < 5; i++)
        {
            await new WatchdogEngine(s, p, () => false, c).TickAsync();
            c.Now = c.Now.AddMinutes(6);
        }
        Assert.Equal(3, p.Starts); Assert.Equal(3, s.State.Restarts);
    }
    [Fact] public async Task Unverifiable_process_identity_holds_without_any_process_effect()
    {
        var c = new Clock(); var s = new Store(Hung(c)); var p = new Driver(c) { UnverifiableIdentity = true };
        await Assert.ThrowsAsync<IOException>(() => new WatchdogEngine(s, p, () => false, c).TickAsync());
        Assert.Equal(0, p.Stops); Assert.Equal(0, p.Starts); Assert.Equal(0, s.State.Restarts);
    }
    [Theory] [InlineData(1, true)] [InlineData(200, false)]
    public async Task Post_stop_identity_uncertainty_is_observed_without_spending_a_second_attempt(int probes, bool recovers)
    {
        var c = new Clock(); var s = new Store(Hung(c)); var p = new Driver(c) { ExitUnverifiableProbes = probes };
        await new WatchdogEngine(s, p, () => false, c).TickAsync();
        Assert.Equal(1, p.Stops); Assert.Equal(recovers ? 1 : 0, p.Starts); Assert.Equal(1, s.State.Restarts);
        if (!recovers)
        {
            Assert.True(s.State.RecoveryHeld); Assert.NotNull(s.State.RestartToken); Assert.Null(s.State.StartupToken);
            p.ExitUnverifiableProbes = 0; c.Now = c.Now.AddHours(1);
            await new WatchdogEngine(s, p, () => false, c).TickAsync();
            Assert.Equal(0, p.Starts); Assert.Equal(1, s.State.Restarts);
        }
    }
    [Fact] public async Task Uncertain_spawn_keeps_charged_budget_backoff_and_unpublished_startup_fence()
    {
        var c = new Clock(); var s = new Store(Hung(c)); var p = new Driver(c) { UncertainStart = true };
        await Assert.ThrowsAsync<IOException>(() => new WatchdogEngine(s, p, () => false, c).TickAsync());
        Assert.Equal(1, s.State.Restarts); Assert.NotNull(s.State.NextRestartAt);
        Assert.NotNull(s.State.RestartToken); Assert.Null(s.State.StartupToken); Assert.True(s.State.RecoveryHeld);
        await new WatchdogEngine(s, p, () => false, c).TickAsync();
        Assert.Equal(1, p.Starts); Assert.Equal("first", s.State.Host!.Instance);
    }
    [Fact] public async Task Artifact_drift_or_human_wait_never_forces_restart()
    {
        var c = new Clock(); var s = new Store(Hung(c)); var p = new Driver(c) { Matches = false };
        await new WatchdogEngine(s, p, () => false, c).TickAsync(); Assert.Equal(0, p.Stops);
        p.Matches = true; s.State = s.State with { Host = s.State.Host! with { WaitingForHuman = true } };
        await new WatchdogEngine(s, p, () => false, c).TickAsync(); Assert.Equal(0, p.Stops);
    }
}
