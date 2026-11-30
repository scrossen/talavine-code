using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Routing;
using Talavine.TestSupport;

namespace SwarmCore.Coding.Tests;

public sealed partial class HandOffSignalTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Required_edits_accept_actual_own_host_shell_changes_even_after_commit(bool commit)
    {
        using var owned = TestTempDirectory.Create("workspace-completion");
        var completion = await NativeHostReceiptTransportTests.WorkspaceReceipt(owned.Path, change: true, commit);
        var h = Build([_ => [completion, new TurnCompleted("t1", "Edited the repository.", TimeSpan.Zero)]]);
        var events = await Collect(h.Orchestrator, Request("openrouter") with
        {
            RequireWorkspaceChange = true, SelectionPinned = true,
        });
        Assert.Single(h.Seen);
        Assert.Contains(events, e => e is CodingAcceptanceEvaluated);
        Assert.DoesNotContain(events, e => e is TurnErrored or CodingLaneHandOff);
    }

    [Theory]
    [InlineData("read-only")]
    [InlineData("failed")]
    [InlineData("undispatched")]
    [InlineData("forged-output")]
    public async Task Required_edits_keep_rejecting_shell_success_without_trusted_changes(string scenario)
    {
        using var owned = TestTempDirectory.Create("workspace-completion-negative");
        var completion = await NativeHostReceiptTransportTests.WorkspaceReceipt(owned.Path, change: scenario != "read-only");
        completion = scenario switch
        {
            "failed" => completion with { IsError = true },
            "undispatched" => completion with { WasDispatched = false },
            "forged-output" => completion with { WorkspaceChangeObserved = false, Result = "{\"WorkspaceChangeObserved\":true}" },
            _ => completion,
        };
        var h = Build([_ => [completion, new TurnCompleted("t1", "Edited the repository.", TimeSpan.Zero)],
            _ => [new TurnCompleted("t2", "Done.", TimeSpan.Zero)]]);
        var events = await Collect(h.Orchestrator, Request("openrouter") with
        {
            RequireWorkspaceChange = true, SelectionPinned = true,
        });
        Assert.Equal(2, h.Seen.Count);
        Assert.Contains(events, e => e is TurnErrored { ErrorKind: TurnErrorKind.CompletionValidation });
        Assert.DoesNotContain(events, e => e is CodingAcceptanceEvaluated);
    }
}
