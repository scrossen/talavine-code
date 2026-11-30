using System.Text.Json;
using SwarmCode.Hosting.Goals;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.Supervision;

namespace SwarmCode.Hosting.Tests;

public sealed class GoalHostLifetimeTests : TempDirTest
{
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private CodingGoalHostExit DeadHost() => new(Guid.NewGuid().ToString("N"), CodingGoalTransferPolicy.ProfileDigest(Paths.RootDirectory),
        new(int.MaxValue - 19, DateTime.UtcNow.AddHours(-1), Path.GetFullPath(Environment.ProcessPath!)), _now);

    private async Task<(FileCodingGoalStore Store, ContinualObjectiveSnapshot Goal)> Seed(bool email = false)
    {
        var store = new FileCodingGoalStore(Paths);
        var goal = await store.CreateOrJoinAsync(new()
        {
            PartitionKey = CodingGoalOrchestrator.Partition, ExecutorKey = CodingGoalOrchestrator.ExecutorKey,
            Surface = "coding-goal", IdempotencyKey = "host-lifetime", ConversationId = "host-lifetime",
            ObjectiveText = "Continue the original work", ObjectiveSummary = "Host lifetime fixture",
            Authority = ContinualObjectiveAuthority.UserRequested("fixture"),
            ExecutorPayloadJson = JsonSerializer.Serialize(new CodingGoalPayload([], Tmp)),
        }, _now);
        var claim = (await store.TryClaimAsync(goal.Id, goal.Version, "owner", _now, _now.AddMinutes(5)))!;
        Assert.True(await store.UpsertReceiptAsync(goal.Id, claim.Token, new(goal.Id, 1, 1, "original-send", "fixture.send",
            ContinualToolReceiptState.Completed, ContinualSideEffectClass.ExternalSend, "{}", "Already sent", false, _now, _now)));
        Assert.True(await store.UpsertReceiptAsync(goal.Id, claim.Token, new(goal.Id, 1, 2, "uncertain-send", "fixture.send",
            ContinualToolReceiptState.Started, ContinualSideEffectClass.ExternalSend, "{}", null, false, _now, null)));
        if (email)
            await store.RegisterEmailWaitAsync(goal.Id, claim.Token, "original-reply", "mail-app", new('a', 64),
                new(Guid.NewGuid(), "support@example.test", _now.AddMinutes(-1), _now.AddDays(1)), "Read this original reply", true);
        return (store, (await store.GetAsync(goal.Id))!);
    }

    [Fact]
    public async Task HostExitResumesSameIdentityAndPreservesCompletedAndUncertainReceiptsWithoutUserResume()
    {
        var (store, before) = await Seed();
        var intent = SupervisionPolicy.Intent(before); var emailIntent = CodingGoalEmailWait.IntentFor(before);
        var host = DeadHost();
        Assert.True(await store.TrySuspendForHostExitAsync(before.Id, before.Version, "owner", host, _now));
        var suspended = (await store.GetAsync(before.Id))!;
        Assert.Equal(ContinualObjectiveStatus.Paused, suspended.Status);
        Assert.Equal(intent, SupervisionPolicy.Intent(suspended));
        Assert.Equal(emailIntent, CodingGoalEmailWait.IntentFor(suspended));
        Assert.Null(CodingGoalPayload.Read(suspended).LastUserControl);
        Assert.True(await store.TryResumeAfterHostExitAsync(before.Id, suspended.Version, host.Id, [], _now));
        var after = (await store.GetAsync(before.Id))!;
        Assert.Equal(ContinualObjectiveStatus.RetryScheduled, after.Status);
        Assert.Equal(before.Id, after.Id); Assert.Equal(before.ConversationId, after.ConversationId);
        Assert.Equal(before.ObjectiveText, after.ObjectiveText);
        Assert.Equal(JsonSerializer.Serialize(before.Receipts), JsonSerializer.Serialize(after.Receipts));
        Assert.Null(CodingGoalPayload.Read(after).HostSuspension);
        Assert.Null(CodingGoalPayload.Read(after).LastUserControl);
        Assert.Equal(2, after.Receipts.Count);
        Assert.Equal(ContinualToolReceiptState.Started, after.Receipts.Single(r => r.ToolCallId == "uncertain-send").State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Host_exit_retains_exact_verification_checkpoint_without_new_business_attempt_or_user_resume(bool priorExplicitResume)
    {
        var (store, initial) = await Seed();
        if (priorExplicitResume)
        {
            Assert.True(await store.ControlAsync(initial.Id, initial.Version, CodingGoalControl.Pause, _now));
            var paused = (await store.GetAsync(initial.Id))!;
            Assert.True(await store.ControlAsync(paused.Id, paused.Version, CodingGoalControl.Resume, _now));
            var ready = (await store.GetAsync(initial.Id))!;
            Assert.NotNull(await store.TryClaimAsync(ready.Id, ready.Version, "owner", _now, _now.AddMinutes(5)));
        }
        var active = (await store.GetAsync(initial.Id))!;
        const string output = "The exact saved candidate awaiting independent verification.";
        Assert.True(await store.SaveVerificationCandidateAsync(active.Id, active.LeaseToken!, output, _now));
        active = (await store.GetAsync(active.Id))!;
        Assert.True(await store.ApplyTransitionAsync(active.Id, active.LeaseToken!,
            new(ContinualObjectiveStatus.VerificationPending, _now, _now, _now.AddMinutes(1), output,
                "Auditor unavailable", null, null, 0)
            { ExpectedVerificationCandidate = ContinualVerificationCandidatePolicy.Expect(active) }));
        var before = (await store.GetAsync(active.Id))!;
        var candidate = JsonSerializer.Serialize(before.VerificationCandidate);
        var control = CodingGoalPayload.Read(before).LastUserControl;
        var host = DeadHost();

        Assert.True(await store.TrySuspendForHostExitAsync(before.Id, before.Version, "owner", host, _now));
        var suspended = (await store.GetAsync(before.Id))!;
        Assert.Equal(candidate, JsonSerializer.Serialize(suspended.VerificationCandidate));
        Assert.True(await store.TryResumeAfterHostExitAsync(before.Id, suspended.Version, host.Id, [], _now));
        var restored = (await store.GetAsync(before.Id))!;

        Assert.Equal(ContinualObjectiveStatus.VerificationPending, restored.Status);
        Assert.True(restored.VerificationCandidatePending);
        Assert.Equal(before.AttemptCount, restored.AttemptCount);
        Assert.Equal(candidate, JsonSerializer.Serialize(restored.VerificationCandidate));
        Assert.Equal(control, CodingGoalPayload.Read(restored).LastUserControl);
        Assert.Equal(output, restored.LastOutput);
        Assert.True(ContinualVerificationCandidatePolicy.Matches(restored, output));
        Assert.Equal(JsonSerializer.Serialize(before.Receipts), JsonSerializer.Serialize(restored.Receipts));
    }

    [Theory]
    [InlineData("EmailWakePending")]
    [InlineData("UnknownRuntimeField")]
    public async Task Host_restore_cannot_replace_a_current_operational_or_unknown_payload_field(string field)
    {
        var (store, before) = await Seed(); var host = DeadHost();
        Assert.True(await store.TrySuspendForHostExitAsync(before.Id, before.Version, "owner", host, _now));
        // Corrupt/future-writer fixture: even an unchanged version cannot turn the capture into an unchecked snapshot replacement.
        var path = Path.Combine(Paths.RootDirectory, "goals", "objectives.json");
        var document = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        var row = document["rows"]![0]!;
        var payload = System.Text.Json.Nodes.JsonNode.Parse(row["executorPayloadJson"]!.GetValue<string>())!.AsObject();
        payload[field] = true;
        row["executorPayloadJson"] = payload.ToJsonString();
        document.Remove("stamp");
        await File.WriteAllTextAsync(path, document.ToJsonString());
        var modified = (await store.GetAsync(before.Id))!;

        Assert.False(await store.TryResumeAfterHostExitAsync(modified.Id, modified.Version, host.Id, [], _now));
        var held = (await store.GetAsync(before.Id))!;
        Assert.Equal(modified.Version, held.Version);
        Assert.Equal(modified.ExecutorPayloadJson, held.ExecutorPayloadJson);
        Assert.NotNull(CodingGoalPayload.Read(held).HostSuspension);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("update")]
    [InlineData("cancel")]
    [InlineData("delete")]
    [InlineData("stale")]
    [InlineData("alive")]
    [InlineData("wrong-host")]
    public async Task ChangedControlsAndLiveFormerProcessCannotBeAutomaticallyResumed(string mutation)
    {
        var (store, before) = await Seed();
        var host = mutation == "alive" ? DeadHost() with { Process = ExactProcessIdentityInspector.CaptureCurrent()! } : DeadHost();
        Assert.True(await store.TrySuspendForHostExitAsync(before.Id, before.Version, "owner", host, _now));
        var row = (await store.GetAsync(before.Id))!;
        if (mutation == "pause") Assert.True(await store.ControlAsync(row.Id, row.Version, CodingGoalControl.Pause, _now));
        if (mutation == "cancel") Assert.True(await store.ControlAsync(row.Id, row.Version, CodingGoalControl.Cancel, _now));
        if (mutation == "update") Assert.True(await store.UpdateAsync(row.Id, row.Version, "A new instruction", _now));
        if (mutation == "delete") await store.DeleteConversationAsync(row.ConversationId);
        var current = await store.GetAsync(row.Id);
        var version = mutation == "stale" ? row.Version - 1 : current?.Version ?? row.Version;
        Assert.False(await store.TryResumeAfterHostExitAsync(row.Id, version,
            mutation == "wrong-host" ? Guid.NewGuid().ToString("N") : host.Id, [], _now));
        Assert.True(await store.GetAsync(row.Id) is not { Status: ContinualObjectiveStatus.RetryScheduled });
        if (mutation is "pause" or "update" or "cancel") Assert.Null(CodingGoalPayload.Read(current!).HostSuspension);
    }

    [Fact]
    public async Task FreshExactEmailScopeIsRequiredAndOriginalWaitIntentIsRetained()
    {
        var (store, before) = await Seed(email: true);
        var originalWait = Assert.Single(CodingGoalPayload.Read(before).EmailWaits);
        var host = DeadHost();
        Assert.True(await store.TrySuspendForHostExitAsync(before.Id, before.Version, "owner", host, _now));
        var row = (await store.GetAsync(before.Id))!;
        Assert.False(await store.TryResumeAfterHostExitAsync(row.Id, row.Version, host.Id, [], _now));
        var scope = new CodingGoalEmailTransferScope(originalWait.Id, originalWait.App, originalWait.ProfileIdentity,
            originalWait.Criteria.AccountId, originalWait.Intent);
        Assert.False(await store.TryResumeAfterHostExitAsync(row.Id, row.Version, host.Id, [scope with { AccountId = Guid.NewGuid() }], _now));
        Assert.True(await store.TryResumeAfterHostExitAsync(row.Id, row.Version, host.Id, [scope], _now));
        Assert.Equal(originalWait, Assert.Single(CodingGoalPayload.Read((await store.GetAsync(row.Id))!).EmailWaits));
    }

    [Fact]
    public async Task ForeignHostProfileAndCompetingClaimCannotCreateSuspension()
    {
        var (store, before) = await Seed();
        Assert.False(await store.TrySuspendForHostExitAsync(before.Id, before.Version, "another-owner", DeadHost(), _now));
        Assert.False(await store.TrySuspendForHostExitAsync(before.Id, before.Version, "owner", DeadHost() with { ProfileIdentity = new('f', 64) }, _now));
        Assert.Equal(before.Version, (await store.GetAsync(before.Id))!.Version);
    }
}
