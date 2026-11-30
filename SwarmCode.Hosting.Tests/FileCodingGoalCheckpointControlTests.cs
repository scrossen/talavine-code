using System.Text.Json.Nodes;
using SwarmCode.Hosting.Goals;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;

namespace SwarmCode.Hosting.Tests;

public sealed class FileCodingGoalCheckpointControlTests : TempDirTest
{
    private static readonly DateTimeOffset Now = new(2026, 10, 21, 12, 0, 0, TimeSpan.Zero);
    private sealed class FixedTime : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
    private FileCodingGoalStore Store() => new(Paths, new FixedTime());

    [Theory]
    [InlineData(CodingGoalControl.Pause)]
    [InlineData(CodingGoalControl.Resume)]
    [InlineData(CodingGoalControl.Cancel)]
    public async Task Explicit_control_retires_only_ordinary_checkpoint_preserving_saved_result_and_receipts(CodingGoalControl control)
    {
        var (store, pending) = await Seed();
        Assert.True(await Store().ControlAsync(pending.Id, pending.Version, control, Now));
        var controlled = (await store.GetAsync(pending.Id))!;
        Assert.Null(controlled.VerificationCandidate);
        Assert.False(controlled.VerificationCandidatePending);
        Assert.Equal(pending.LastOutput, controlled.LastOutput);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(pending.Receipts),
            System.Text.Json.JsonSerializer.Serialize(controlled.Receipts));
        Assert.Equal(control, CodingGoalPayload.Read(controlled).LastUserControl!.Control);
    }

    [Theory]
    [InlineData("mission")]
    [InlineData("saved-report-correction")]
    [InlineData("terminal-recovery")]
    [InlineData("correction-fields")]
    [InlineData("other-executor")]
    public async Task Explicit_control_preserves_protected_or_other_executor_candidate(string kind)
    {
        var (store, pending) = await Seed(kind == "mission", kind == "other-executor");
        if (kind is "saved-report-correction" or "terminal-recovery" or "correction-fields")
        {
            // Isolated legacy/host provenance fixture, never a verification decision.
            var path = Path.Combine(Paths.RootDirectory, "goals", "objectives.json");
            var document = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            var candidate = document["rows"]![0]!["verificationCandidate"]!;
            if (kind == "correction-fields") candidate["correctionId"] = Guid.NewGuid();
            else candidate["provenance"] = kind;
            document.Remove("stamp");
            await File.WriteAllTextAsync(path, document.ToJsonString());
            pending = (await store.GetAsync(pending.Id))!;
            Assert.True(kind == "correction-fields" ? pending.VerificationCandidate!.CorrectionId is not null
                : pending.VerificationCandidate!.Provenance == kind);
        }
        Assert.True(await Store().ControlAsync(pending.Id, pending.Version, CodingGoalControl.Pause, Now));
        var controlled = (await store.GetAsync(pending.Id))!;
        Assert.Equal(pending.VerificationCandidate, controlled.VerificationCandidate);
        Assert.True(controlled.VerificationCandidatePending);
        Assert.Equal(pending.LastOutput, controlled.LastOutput);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(pending.Receipts),
            System.Text.Json.JsonSerializer.Serialize(controlled.Receipts));
    }

    [Fact]
    public async Task Stale_control_cannot_retire_newer_checkpoint_and_deleted_goal_cannot_be_recreated()
    {
        var (store, pending) = await Seed();
        var worker = (await store.TryClaimAsync(pending.Id, pending.Version, "audit", Now, Now.AddMinutes(1)))!;
        Assert.False(await Store().ControlAsync(pending.Id, pending.Version, CodingGoalControl.Pause, Now));
        var active = (await store.GetAsync(pending.Id))!;
        Assert.Equal(pending.VerificationCandidate, active.VerificationCandidate);
        Assert.True(active.VerificationCandidatePending);
        Assert.True(await Store().ControlAsync(active.Id, active.Version, CodingGoalControl.Pause, Now));
        Assert.False(await store.HeartbeatAsync(active.Id, worker.Token, Now, Now.AddMinutes(2)));
        var paused = (await store.GetAsync(active.Id))!;
        await Store().DeleteConversationAsync(paused.ConversationId);
        Assert.False(await store.ControlAsync(paused.Id, paused.Version, CodingGoalControl.Resume, Now));
        Assert.Null(await Store().GetAsync(paused.Id));
    }

    private async Task<(FileCodingGoalStore, ContinualObjectiveSnapshot)> Seed(bool mission = false, bool otherExecutor = false)
    {
        var store = Store();
        var goal = await store.CreateOrJoinAsync(new()
        {
            Surface = "coding-goal", PartitionKey = CodingGoalOrchestrator.Partition, IdempotencyKey = "manual:1",
            ConversationId = "checkpoint-control", ExecutorKey = otherExecutor ? "other.executor.v1" : CodingGoalOrchestrator.ExecutorKey,
            ObjectiveText = "Retain the built application and read focused proof", ObjectiveSummary = "Verify saved result",
            Authority = ContinualObjectiveAuthority.UserRequested("test"),
            Mission = mission ? new() { OwnerId = "host", SuccessCriteria = ["Verified"], EvidenceRequirements = [] } : null,
        }, Now);
        var lease = (await store.TryClaimAsync(goal.Id, goal.Version, "worker", Now, Now.AddMinutes(1)))!;
        Assert.True(await store.UpsertReceiptAsync(goal.Id, lease.Token, new(goal.Id, 1, 1, "read", "file.read",
            ContinualToolReceiptState.Completed, ContinualSideEffectClass.ReadOnly, "{}", "Complete focused proof", false, Now, Now)));
        Assert.True(await store.SaveVerificationCandidateAsync(goal.Id, lease.Token, "Saved application result", Now));
        Assert.True(await store.ApplyTransitionAsync(goal.Id, lease.Token, new(ContinualObjectiveStatus.VerificationPending,
            Now, Now, Now, "Saved application result", "Auditor unavailable", null, "Retry audit only", 0)));
        var pending = (await store.GetAsync(goal.Id))!;
        Assert.True(pending.VerificationCandidatePending);
        Assert.True(ContinualVerificationCandidatePolicy.Matches(pending, pending.LastOutput!));
        return (store, pending);
    }
}
