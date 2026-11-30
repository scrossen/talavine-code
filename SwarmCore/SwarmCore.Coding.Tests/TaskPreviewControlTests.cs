using SwarmCore.Abstractions.Computer;
using SwarmCore.Agent.Catalog;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Projects;
using Xunit;

namespace SwarmCore.Coding.Tests;

public sealed class TaskPreviewControlTests
{
    [Fact]
    public async Task A_cancelled_handoff_waiter_cannot_reopen_agent_admission_or_replay_old_input()
    {
        var run = new TaskPreviewRun(new("profile", "one", "binding", "root", "physical"),
            Guid.NewGuid(), 1, DateTime.UnixEpoch, "http://127.0.0.1", "target");
        var ownership = new TaskPreviewInputOwnership(run);
        var epoch = ownership.State.Epoch;
        var frame = new ComputerObservation("s", "t", "observed", run.Origin, DateTimeOffset.UtcNow, 100, 100, 1);
        using (var read = ownership.Begin(TaskPreviewOwner.Agent, epoch)) read.Complete(frame);
        using var action = ownership.Begin(TaskPreviewOwner.Agent, epoch, frame.ObservationId);
        using var caller = new CancellationTokenSource();
        var taking = ownership.TransferAsync(TaskPreviewOwner.Agent, epoch, caller.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => taking);
        Assert.Throws<InvalidOperationException>(action.Check);
        Assert.Throws<InvalidOperationException>(() => ownership.Begin(TaskPreviewOwner.Agent, epoch, "observed"));
        Assert.Equal(TaskPreviewOwner.TakingControl, ownership.State.Owner);
        action.Complete(null, new(false, 1, true, "unconfirmed"));
        var held = ownership.State;
        Assert.Equal(TaskPreviewOwner.Human, held.Owner);
        Assert.True(held.LastAction?.OutcomeUncertain);
        var waiting = ownership.WaitForAgentAsync(default);
        Assert.False(waiting.IsCompleted);
        var returned = await ownership.TransferAsync(TaskPreviewOwner.Human, held.Epoch, default);
        Assert.Equal(returned.Epoch, await waiting);
        Assert.Throws<InvalidOperationException>(() => ownership.Begin(TaskPreviewOwner.Agent, returned.Epoch, "observed"));
    }

    [Fact]
    public void Existing_browser_deny_rules_cover_task_bound_preview_tools()
    {
        var policy = new CodingPermissionPolicy { Allow = ["preview.*"], Deny = ["browser.*"] };
        Assert.Equal(CodingPermissionVerdict.Deny, policy.Decide("preview.act", ToolSideEffect.ExternalSend).Verdict);
        Assert.Equal(CodingPermissionVerdict.Deny, policy.Decide("preview.observe", ToolSideEffect.ReadOnly).Verdict);
        var ask = new CodingPermissionPolicy { Mode = CodingPermissionMode.Ask };
        Assert.Equal(CodingPermissionVerdict.Ask, ask.Decide("preview.act", ToolSideEffect.ExternalSend).Verdict);
    }
}
