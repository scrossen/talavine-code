using SwarmCore.Coding.Supervision;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.SelfImprovement;

namespace SwarmCore.Coding.Tests;

public sealed class SupervisionPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);
    private static SupervisionState Live() => new() { Mode = SupervisionMode.Active, Exit = SupervisorExit.Running,
        Executable = "/fixture/app", Goals = [new(Guid.NewGuid(), "fixture", "digest")],
        Host = new("fixture", 1, 1, "/fixture/app", Now, Now, 1) };
    [Fact] public void Responsive_waiting_work_never_restarts()
    {
        Assert.Equal(WatchdogAction.Observe, SupervisionPolicy.Evaluate(Live(), Now.AddSeconds(90), true, false, true).Action);
        var human = Live() with { Host = Live().Host! with { UiAt = Now.AddHours(-1), WaitingForHuman = true } };
        Assert.Equal(WatchdogAction.Observe, SupervisionPolicy.Evaluate(human, Now, true, false, true).Action);
    }
    [Fact] public void Hung_dispatcher_or_dead_exact_process_requests_bounded_restart()
    {
        var hung = Live() with { Host = Live().Host! with { UiAt = Now.AddMinutes(-3) } };
        Assert.Equal(WatchdogAction.Restart, SupervisionPolicy.Evaluate(hung, Now, true, false, true).Action);
        Assert.Equal(WatchdogAction.Restart, SupervisionPolicy.Evaluate(Live(), Now, false, false, true).Action);
        Assert.Equal(WatchdogAction.Hold, SupervisionPolicy.Evaluate(Live() with { Restarts = 3 }, Now, false, false, true).Action);
    }
    [Fact] public void Quit_pause_install_artifact_clock_and_backoff_fence_restarts()
    {
        Assert.Equal(WatchdogAction.Hold, SupervisionPolicy.Evaluate(Live() with { Exit = SupervisorExit.UserQuit }, Now, false, false, true).Action);
        Assert.Equal(WatchdogAction.Observe, SupervisionPolicy.Evaluate(Live() with { Mode = SupervisionMode.Shadow }, Now, false, false, true).Action);
        Assert.Equal(WatchdogAction.Hold, SupervisionPolicy.Evaluate(Live(), Now, false, true, true).Action);
        Assert.Equal(WatchdogAction.Hold, SupervisionPolicy.Evaluate(Live(), Now, false, false, false).Action);
        Assert.Equal(WatchdogAction.Hold, SupervisionPolicy.Evaluate(Live(), Now.AddMinutes(-1), false, false, true).Action);
        Assert.Equal(WatchdogAction.Observe, SupervisionPolicy.Evaluate(Live() with { NextRestartAt = Now.AddMinutes(1) }, Now, false, false, true).Action);
        Assert.Equal(WatchdogAction.Hold, SupervisionPolicy.Evaluate(Live() with { Host = Live().Host! with { Executable = "/other" } }, Now, false, false, true).Action);
    }
    [Theory]
    [InlineData(ContinualObjectiveStatus.Paused)] [InlineData(ContinualObjectiveStatus.Cancelled)]
    [InlineData(ContinualObjectiveStatus.Uncertain)] [InlineData(ContinualObjectiveStatus.WaitingForInput)]
    [InlineData(ContinualObjectiveStatus.Completed)] [InlineData(ContinualObjectiveStatus.Failed)]
    public void Held_or_terminal_goals_are_never_resumed(ContinualObjectiveStatus status)
    {
        var g = Goal() with { Status = status }; Assert.False(SupervisionPolicy.CanContinue(Bind(g), g, Now));
    }
    [Fact] public void Continuation_requires_same_intent_scope_due_time_and_expired_lease()
    {
        var g = Goal(); var binding = Bind(g); Assert.True(SupervisionPolicy.CanContinue(binding, g, Now));
        Assert.False(SupervisionPolicy.CanContinue(binding, g with { ObjectiveText = "Different" }, Now));
        Assert.False(SupervisionPolicy.CanContinue(binding, g with { LeaseExpiresAtUtc = Now.AddSeconds(1) }, Now));
        Assert.False(SupervisionPolicy.CanContinue(binding, g with { NextAttemptAtUtc = Now.AddSeconds(1) }, Now));
        Assert.False(SupervisionPolicy.CanContinue(binding with { Id = Guid.NewGuid() }, g, Now));
    }
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
    [Fact] public void Continuation_follows_owning_due_contract_including_long_attention_retries()
    {
        var owner = new ContinualObjectiveStateMachine(new Clock(), new());
        foreach (var status in Enum.GetValues<ContinualObjectiveStatus>())
        {
            var goal = Goal() with { Status = status, NextAttemptAtUtc = Now.AddSeconds(-1) };
            Assert.Equal(owner.IsDue(goal), SupervisionPolicy.CanContinue(Bind(goal), goal, Now));
        }
        var attention = Goal() with { Status = ContinualObjectiveStatus.AttentionRequired, NextAttemptAtUtc = Now.AddHours(1) };
        Assert.False(SupervisionPolicy.CanContinue(Bind(attention), attention, Now));
        Assert.True(SupervisionPolicy.CanContinue(Bind(attention), attention, Now.AddHours(1)));
        Assert.False(SupervisionPolicy.CanContinue(Bind(attention), attention with { Status = ContinualObjectiveStatus.Paused }, Now.AddHours(1)));
        var interrupted = Goal() with { Status = ContinualObjectiveStatus.InProgress, LeaseExpiresAtUtc = Now.AddSeconds(-1), NextAttemptAtUtc = Now.AddHours(1) };
        Assert.True(owner.IsDue(interrupted)); Assert.True(SupervisionPolicy.CanContinue(Bind(interrupted), interrupted, Now));
    }
    [Fact] public void Restart_budget_requires_consecutive_host_and_dispatcher_health()
    {
        var state = Live() with { Restarts = 2, HealthySince = Now.AddHours(-1) };
        var stale = state.Host! with { UiAt = Now.AddMinutes(-5) };
        state = SupervisionPolicy.RecordPulse(state, stale, false);
        state = SupervisionPolicy.RecordPulse(state, stale with { PulseAt = Now.AddSeconds(5), UiAt = Now.AddSeconds(5) }, false);
        Assert.Equal(2, state.Restarts);
        for (var i = 2; i <= 123; i++) state = SupervisionPolicy.RecordPulse(state,
            state.Host! with { PulseAt = Now.AddSeconds(i * 5), UiAt = Now.AddSeconds(i * 5) }, false);
        Assert.Equal(0, state.Restarts);
        state = Live() with { Restarts = 2, HealthySince = Now.AddHours(-1) };
        state = SupervisionPolicy.RecordPulse(state, state.Host! with { PulseAt = Now.AddHours(1), UiAt = Now.AddHours(1) }, false);
        Assert.Equal(2, state.Restarts); // a single fresh pulse after a frozen process is not sustained health
    }
    [Fact] public void Runtime_email_dependency_changes_do_not_change_adopted_intent()
    {
        var g = Goal() with { ExecutorPayloadJson = System.Text.Json.JsonSerializer.Serialize(new CodingGoalPayload([], "/fixture")) };
        var payload = CodingGoalPayload.Read(g) with { EmailWakePending = true, EmailWaitParked = true };
        Assert.Equal(SupervisionPolicy.Intent(g), SupervisionPolicy.Intent(g with { ExecutorPayloadJson = System.Text.Json.JsonSerializer.Serialize(payload) }));
        Assert.NotEqual(SupervisionPolicy.Intent(g), SupervisionPolicy.Intent(g with { Model = "a different model" }));
    }
    private static SupervisedGoal Bind(ContinualObjectiveSnapshot g) => new(g.Id, g.ConversationId, SupervisionPolicy.Intent(g));
    private static ContinualObjectiveSnapshot Goal() => new() { Id = Guid.NewGuid(), Surface = "coding", PartitionKey = CodingGoalOrchestrator.Partition,
        IdempotencyKey = "fixture", ConversationId = "fixture", ExecutorKey = CodingGoalOrchestrator.ExecutorKey,
        ObjectiveText = "Finish existing work", ObjectiveSummary = "Fixture", Authority = ContinualObjectiveAuthority.UserRequested("fixture"), Status = ContinualObjectiveStatus.RetryScheduled };
}
