using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCode.Hosting.Goals;
using SwarmCore.Agent.Communication;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;

namespace SwarmCode.Hosting.Tests;

public sealed class GoalTransferredResumeTests : TempDirTest
{
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private async Task<(SwarmCodeDataPaths Paths, FileCodingGoalStore Store, ContinualObjectiveSnapshot Goal,
        string TransferId, CodingGoalTransferAdmission Admission)> Seed()
    {
        var source = new FileCodingGoalStore(Paths);
        var goal = await source.CreateOrJoinAsync(new()
        {
            Surface = "coding-goal", PartitionKey = CodingGoalOrchestrator.Partition,
            ExecutorKey = CodingGoalOrchestrator.ExecutorKey, IdempotencyKey = "restart", ConversationId = "restart",
            ObjectiveText = "Continue the existing authorized work", ObjectiveSummary = "Restart fixture",
            Authority = ContinualObjectiveAuthority.UserRequested("fixture"),
            ExecutorPayloadJson = JsonSerializer.Serialize(new CodingGoalPayload([], Tmp)),
        }, _now);
        var lease = (await source.TryClaimAsync(goal.Id, goal.Version, "worker", _now, _now.AddMinutes(5)))!;
        Assert.True(await source.UpsertReceiptAsync(goal.Id, lease.Token, new(goal.Id, 1, 1, "completed-send", "fixture.send",
            ContinualToolReceiptState.Completed, ContinualSideEffectClass.ExternalSend, "{}", "already completed", false, _now, _now)));
        await new FileGoalMailbox(Paths, source).SendAsync(goal.Id, new("saved-input", "Preserve the original work", GoalMessageKind.Correction,
            new("fixture", "saved-input", "owner")));
        var wait = await source.RegisterEmailWaitAsync(goal.Id, lease.Token, "reply", "mail-app", new('a', 64),
            new(Guid.NewGuid(), "support@example.test", _now.AddMinutes(-1), _now.AddDays(1)), "Read the existing reply", true);
        goal = (await source.GetAsync(goal.Id))!;
        Assert.True(await source.ControlAsync(goal.Id, goal.Version, CodingGoalControl.Pause, _now));
        goal = (await source.GetAsync(goal.Id))!;
        await File.WriteAllTextAsync(Paths.SessionIndexPath, "{\"sessions\":[{\"id\":\"restart\",\"repositoryRoot\":\"/retained/project\"}],\"recentRepositories\":[]}");
        await File.WriteAllTextAsync(Path.Combine(Paths.SessionsDirectory, "restart.json"), "{}");
        var destinationPaths = new SwarmCodeDataPaths(Path.Combine(Tmp, "destination"));
        var transferId = Guid.NewGuid().ToString("N");
        var admission = new CodingGoalTransferAdmission("Both exact executors exited.", "Current exact account and profile were checked.",
            [new(wait.Id, wait.App, wait.ProfileIdentity, wait.Criteria.AccountId, wait.Intent)]);
        await new FileCodingGoalTransfer(Paths, destinationPaths).TransferAsync(goal.Id, goal.Version, transferId, admission, _ => Task.FromResult(true));
        var destination = new FileCodingGoalStore(destinationPaths);
        goal = (await destination.GetAsync(goal.Id))!;
        goal = await destination.ActivateTransferredAsync(goal.Id, goal.Version, transferId, _now);
        Assert.True(await destination.ControlAsync(goal.Id, goal.Version, CodingGoalControl.Pause, _now));
        goal = (await destination.GetAsync(goal.Id))!;
        wait = Assert.Single(CodingGoalPayload.Read(goal).EmailWaits);
        admission = admission with { EmailScopes = [new(wait.Id, wait.App, wait.ProfileIdentity, wait.Criteria.AccountId, wait.Intent)] };
        return (destinationPaths, destination, goal, transferId, admission);
    }

    [Fact]
    public async Task Trusted_restart_resume_rebinds_only_admitted_wait_intent_and_preserves_receipts_and_mailbox()
    {
        var h = await Seed();
        var mailboxPath = Path.Combine(h.Paths.RootDirectory, "goals", "messages.json");
        var before = await File.ReadAllBytesAsync(mailboxPath);
        var wait = Assert.Single(CodingGoalPayload.Read(h.Goal).EmailWaits);
        Assert.NotEqual(CodingGoalEmailWait.IntentFor(h.Goal), wait.Intent);
        var resumed = await h.Store.ResumeTransferredAsync(h.Goal.Id, h.Goal.Version, h.TransferId, h.Admission, _now);
        Assert.Equal(ContinualObjectiveStatus.RetryScheduled, resumed.Status);
        Assert.Equal(h.Goal.Version + 1, resumed.Version);
        Assert.Equal(h.Goal.AttemptCount, resumed.AttemptCount);
        Assert.Equal(JsonSerializer.Serialize(h.Goal.Receipts), JsonSerializer.Serialize(resumed.Receipts));
        Assert.Equal(before, await File.ReadAllBytesAsync(mailboxPath));
        var rebound = Assert.Single(CodingGoalPayload.Read(resumed).EmailWaits);
        Assert.Equal(wait with { Intent = CodingGoalEmailWait.IntentFor(resumed) }, rebound);
        Assert.Equal(CodingGoalControl.Resume, CodingGoalPayload.Read(resumed).LastUserControl!.Control);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Store.ResumeTransferredAsync(h.Goal.Id, h.Goal.Version,
            h.TransferId, h.Admission, _now));
    }

    [Theory]
    [InlineData("scope")]
    [InlineData("intent")]
    [InlineData("version")]
    [InlineData("owner")]
    [InlineData("drift")]
    [InlineData("cancelled")]
    [InlineData("transfer")]
    [InlineData("deleted")]
    [InlineData("latest")]
    [InlineData("evidence")]
    public async Task Restart_resume_rejects_changed_scope_owner_version_or_goal_without_resurrection(string change)
    {
        var h = await Seed(); var goal = h.Goal; var admission = h.Admission; var transferId = h.TransferId;
        if (change == "scope") admission = admission with { EmailScopes = [admission.EmailScopes[0] with { AccountId = Guid.NewGuid() }] };
        if (change == "intent") admission = admission with { EmailScopes = [admission.EmailScopes[0] with { Intent = "different-intent" }] };
        if (change == "version") goal = goal with { Version = goal.Version - 1 };
        if (change == "transfer") transferId = Guid.NewGuid().ToString("N");
        if (change == "evidence") admission = admission with { DependencyEvidence = "" };
        if (change == "drift")
        {
            Assert.True(await h.Store.UpdateAsync(goal.Id, goal.Version, "A newer owner's objective", _now));
            goal = (await h.Store.GetAsync(goal.Id))!;
        }
        if (change == "cancelled")
        {
            Assert.True(await h.Store.ControlAsync(goal.Id, goal.Version, CodingGoalControl.Cancel, _now));
            goal = (await h.Store.GetAsync(goal.Id))!;
        }
        if (change == "deleted") await h.Store.DeleteConversationAsync(goal.ConversationId);
        if (change is "owner" or "latest")
        {
            var path = Path.Combine(h.Paths.RootDirectory, "goals", "objectives.json");
            var document = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            document["stamp"] = Guid.NewGuid().ToString("N");
            var rows = document["rows"]!.AsArray(); var row = rows[0]!.AsObject();
            if (change == "owner")
            {
                var payload = JsonNode.Parse(row["executorPayloadJson"]!.GetValue<string>())!;
                payload["EmailWaits"]![0]!["OwnerProfileIdentity"] = "foreign-owner";
                row["executorPayloadJson"] = payload.ToJsonString();
            }
            else
            {
                var newer = row.DeepClone().AsObject(); newer["id"] = Guid.NewGuid();
                newer["idempotencyKey"] = "newer-trigger";
                newer["createdAtUtc"] = _now.AddMinutes(1); rows.Add(newer);
            }
            await File.WriteAllTextAsync(path, document.ToJsonString());
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Store.ResumeTransferredAsync(goal.Id, goal.Version, transferId, admission, _now));
        var after = await h.Store.GetAsync(goal.Id);
        Assert.True(after is null || after.Status is ContinualObjectiveStatus.Paused or ContinualObjectiveStatus.Cancelled);
    }
}
