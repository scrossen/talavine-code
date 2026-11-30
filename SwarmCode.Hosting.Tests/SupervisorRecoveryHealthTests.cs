using SwarmCode.Hosting.Supervision;
using SwarmCode.Hosting.Goals;
using SwarmCore.Coding.Supervision;
using SwarmCore.Coding.Goals;
using SwarmCore.Agent.Continual;

namespace SwarmCode.Hosting.Tests;

public sealed class SupervisorRecoveryHealthTests : TempDirTest
{
    private static SupervisorArtifactStartup.ArtifactPin Pin(string hash = "new") => new("/installed/app", hash, "new-seal", "helper", "helper-hash")
    { Signing = new("fixture.app", "fixture-team") };
    private sealed class Clock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
    private async Task<SupervisionStore> Active()
    {
        var store = new SupervisionStore(Paths);
        await store.ControlAsync(0, SupervisionMode.Active, [new(Guid.NewGuid(), "existing", "intent")]);
        await store.UpdateAsync(s => s with { Executable = "/installed/app", ExecutableHash = "old", BundleSealHash = "old-seal",
            SigningIdentifier = "fixture.app", SigningTeam = "fixture-team",
            CheckpointAt = DateTimeOffset.UtcNow,
            Host = new("current", 1, 1, "/installed/app", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1) });
        return store;
    }

    [Fact] public async Task Verified_replacement_preserves_authority_and_concurrent_heartbeat_fields()
    {
        var store = await Active(); var before = await store.ReadAsync();
        Assert.True(await SupervisorArtifactStartup.RefreshAsync(store, "current", "/installed/app", async _ =>
        {
            await new SupervisionStore(Paths).UpdateAsync(s => s with { Host = s.Host! with { Sequence = 42 }, Restarts = 2 });
            return Pin();
        }));
        var after = await store.ReadAsync();
        Assert.Equal("new", after.ExecutableHash); Assert.Equal(before.Generation, after.Generation);
        Assert.Equal(before.Goals, after.Goals); Assert.Equal(42, after.Host!.Sequence); Assert.Equal(2, after.Restarts);
        Assert.Equal(SupervisionMode.Active, after.Mode);
    }

    [Theory]
    [InlineData("off")][InlineData("quit")][InlineData("pin")][InlineData("owner")][InlineData("hold")][InlineData("handoff")]
    public async Task Concurrent_controls_or_artifact_changes_cannot_be_overwritten(string change)
    {
        var store = await Active();
        Assert.False(await SupervisorArtifactStartup.RefreshAsync(store, "current", "/installed/app", async _ =>
        {
            await new SupervisionStore(Paths).UpdateAsync(s => change switch
            {
                "off" => s with { Mode = SupervisionMode.Off, Generation = s.Generation + 1 },
                "quit" => s with { Exit = SupervisorExit.UserQuit },
                "pin" => s with { ExecutableHash = "newer-pin" },
                "owner" => s with { Host = s.Host! with { Instance = "other" } },
                "hold" => s with { RecoveryHeld = true },
                _ => s with { ExternalOwner = "other", ExternalOwnerReleased = false },
            });
            return Pin("candidate");
        }));
        Assert.NotEqual("candidate", (await store.ReadAsync()).ExecutableHash);
    }

    [Fact] public async Task Failed_signature_and_removed_state_never_mint_a_pin()
    {
        var store = await Active();
        await Assert.ThrowsAsync<InvalidDataException>(() => SupervisorArtifactStartup.RefreshAsync(store, "current", "/installed/app",
            _ => throw new InvalidDataException("signature failed")));
        Assert.Equal("old", (await store.ReadAsync()).ExecutableHash);
        await Assert.ThrowsAsync<InvalidDataException>(() => SupervisorArtifactStartup.RefreshAsync(store, "current", "/installed/app", _ =>
        {
            File.Delete(Path.Combine(store.DirectoryPath, "state.json"));
            return Task.FromResult(Pin("candidate"));
        }));
        Assert.False(File.Exists(Path.Combine(store.DirectoryPath, "state.json")));
    }

    [Theory]
    [InlineData("disk")][InlineData("publisher")][InlineData("legacy")]
    public async Task Changed_bytes_publisher_or_legacy_unbound_state_cannot_refresh_automatically(string change)
    {
        var store = await Active();
        if (change == "legacy") await store.UpdateAsync(s => s with { SigningIdentifier = null, SigningTeam = null });
        Assert.False(await SupervisorArtifactStartup.RefreshAsync(store, "current", "/installed/app",
            _ => Task.FromResult(change == "publisher" ? Pin() with { Signing = new("other.app", "other-team") } : Pin()),
            stillMatches: _ => change != "disk"));
        Assert.Equal("old", (await store.ReadAsync()).ExecutableHash);
    }

    [Fact] public async Task Busy_existing_conversation_defers_without_a_false_failure_or_attention_notice()
    {
        var store = await Active(); var goals = new FileCodingGoalStore(Paths);
        var goal = await goals.CreateOrJoinAsync(new() { Surface = "coding", PartitionKey = CodingGoalOrchestrator.Partition,
            IdempotencyKey = "one", ConversationId = "existing", ExecutorKey = CodingGoalOrchestrator.ExecutorKey,
            ObjectiveText = "Existing work", ObjectiveSummary = "Existing work", Authority = ContinualObjectiveAuthority.UserRequested("fixture") }, DateTimeOffset.UtcNow);
        await store.UpdateAsync(s => s with { Goals = [new(goal.Id, goal.ConversationId, SupervisionPolicy.Intent(goal))] });
        var supervisor = new GoalSupervisor(store, goals, (_, _, _) => throw new SupervisedGoalDeferredException("Foreground turn busy."),
            _ => Task.CompletedTask);
        await supervisor.TickAsync();
        var current = await store.ReadAsync();
        Assert.Equal("WaitingForRunner", Assert.Single(current.GoalObservations).State);
        Assert.Null(GoalSupervisionHealth.Attention(current));
        Assert.Null(GoalSupervisionHealth.Blocker(current, goal, DateTimeOffset.UtcNow));
    }

    [Fact] public async Task New_host_gets_the_silence_budget_before_an_old_checkpoint_alerts()
    {
        var store = await Active(); var now = DateTimeOffset.UtcNow;
        await store.UpdateAsync(s => s with { CheckpointAt = now.AddDays(-2), Host = s.Host! with { StartTimeUtcTicks = now.UtcTicks } });
        var state = await store.ReadAsync();
        Assert.Null(GoalSupervisionHealth.Attention(state, now));
        Assert.Contains("checks have stopped", GoalSupervisionHealth.Attention(state, now.AddMinutes(3)));
    }

    [Fact] public async Task Artifact_hold_keeps_observing_without_running_repairs_or_goal_actions()
    {
        var store = await Active(); var goals = new FileCodingGoalStore(Paths);
        var goal = await goals.CreateOrJoinAsync(new() { Surface = "coding", PartitionKey = CodingGoalOrchestrator.Partition,
            IdempotencyKey = "one", ConversationId = "existing", ExecutorKey = CodingGoalOrchestrator.ExecutorKey,
            ObjectiveText = "Existing work", ObjectiveSummary = "Existing work", Authority = ContinualObjectiveAuthority.UserRequested("fixture") }, DateTimeOffset.UtcNow);
        await store.UpdateAsync(s => s with { Goals = [new(goal.Id, goal.ConversationId, SupervisionPolicy.Intent(goal))] });
        var actions = 0; var repairs = 0;
        var supervisor = new GoalSupervisor(store, goals, (_, _, _) => { actions++; return Task.FromResult(true); },
            _ => { repairs++; return Task.CompletedTask; });
        await supervisor.TickAsync(executionEnabled: false, hostBlocker: "Installed verification failed.");
        var observed = await store.ReadAsync();
        Assert.Single(observed.GoalObservations); Assert.NotNull(observed.CheckpointAt);
        Assert.Equal("Installed verification failed.", GoalSupervisionHealth.Blocker(observed, goal, DateTimeOffset.UtcNow));
        Assert.Equal(0, actions); Assert.Equal(0, repairs);
        await supervisor.TickAsync(); Assert.Null((await store.ReadAsync()).CheckpointBlocker);
        Assert.Equal(1, actions); Assert.Equal(1, repairs);
    }

    [Fact] public async Task Attention_is_durable_deduplicated_retryable_and_rearms_after_recovery()
    {
        var store = await Active();
        await store.UpdateAsync(s => s with { CheckpointBlocker = "Automatic continuation stopped." });
        var calls = 0;
        await Assert.ThrowsAsync<IOException>(() => new SupervisorAttention(store, (_, _) => throw new IOException("delivery failed")).CheckAsync());
        Assert.Null((await store.ReadAsync()).AttentionNotifiedKey);
        Task Notify(string message, CancellationToken ct) { calls++; return Task.CompletedTask; }
        await new SupervisorAttention(store, Notify).CheckAsync();
        await new SupervisorAttention(new(Paths), Notify).CheckAsync(); Assert.Equal(1, calls);
        await store.UpdateAsync(s => s with { CheckpointBlocker = null });
        await new SupervisorAttention(store, Notify).CheckAsync();
        await store.UpdateAsync(s => s with { CheckpointBlocker = "Automatic continuation stopped." });
        await new SupervisorAttention(store, Notify).CheckAsync(); Assert.Equal(2, calls);
    }

    [Fact] public async Task Independent_attention_loop_reports_stopped_checks_while_the_checkpoint_is_stuck()
    {
        var store = await Active();
        await store.UpdateAsync(s => s with { CheckpointAt = DateTimeOffset.UtcNow.AddMinutes(-3) });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attention = new SupervisorAttention(store, (message, _) => { notified.TrySetResult(message); return Task.CompletedTask; },
            time: new Clock(DateTimeOffset.UtcNow.AddMinutes(3)));
        await using var runtime = new SupervisorRuntime(store, f => f(), async ct =>
        { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); }, attentionCheckpoint: attention.CheckAsync);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("checks have stopped", await notified.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.NotNull((await store.ReadAsync()).Host);
    }
}
