using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCode.Hosting.Goals;
using SwarmCore.Agent.Communication;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;

namespace SwarmCode.Hosting.Tests;

public sealed class GoalTransferTests : TempDirTest
{
    private readonly SwarmCodeDataPaths _destination;
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private static CodingGoalTransferAdmission Admission => new("Both exact hosts are stopped in this isolated fixture.", "No external account dependency.", []);
    private static Task<bool> Stopped(CancellationToken _) => Task.FromResult(true);
    public GoalTransferTests() => _destination = new(Path.Combine(Tmp, "destination"));

    private ContinualObjectiveStart Start(string conversation = "root") => new()
    {
        Surface = "coding-goal", PartitionKey = CodingGoalOrchestrator.Partition,
        ConversationId = conversation, IdempotencyKey = conversation,
        ExecutorKey = CodingGoalOrchestrator.ExecutorKey, ObjectiveText = "Continue the existing long-term work",
        ObjectiveSummary = "Existing work", Authority = ContinualObjectiveAuthority.UserRequested("fixture"),
        ExecutorPayloadJson = JsonSerializer.Serialize(new CodingGoalPayload([], Tmp)),
    };
    private async Task<ContinualObjectiveSnapshot> Paused(FileCodingGoalStore store)
    {
        var row = await store.CreateOrJoinAsync(Start(), _now);
        Assert.True(await store.ControlAsync(row.Id, row.Version, CodingGoalControl.Pause, _now));
        WriteIndex(Paths, ("root", null), ("child", "root"), ("unrelated", null));
        Write(Paths, "sessions/root.json", "{\"state\":{\"codex.sessionId\":\"native-resume-id\"}}");
        Write(Paths, "sessions/root.turns.jsonl", "saved input and output\n");
        Write(Paths, "sessions/transcripts/root.jsonl", "retained provider transcript\n");
        Write(Paths, "sessions/plans/child.json", "{\"savedPlan\":true}");
        Write(Paths, "sessions/jobs/child.json", "{\"savedJobs\":true}");
        Write(Paths, "sessions/unrelated.json", "unrelated session");
        return (await store.GetAsync(row.Id))!;
    }

    [Fact]
    public async Task Exclusive_transfer_preserves_receipts_session_tree_ledgers_and_native_resume_without_reexecution()
    {
        var source = new FileCodingGoalStore(Paths);
        var row = await source.CreateOrJoinAsync(Start(), _now);
        var lease = (await source.TryClaimAsync(row.Id, row.Version, "original", _now, _now.AddMinutes(5)))!;
        var body = new string('x', FileCodingGoalStore.InlineTextLimit * 2);
        var receipt = new ContinualToolReceipt(row.Id, 1, 1, "already-sent", "browser.act",
            ContinualToolReceiptState.Started, ContinualSideEffectClass.ExternalSend, "{\"original\":true}", body, false, _now);
        Assert.True(await source.UpsertReceiptAsync(row.Id, lease.Token, receipt));
        var mailbox = new FileGoalMailbox(Paths, source);
        var message = await mailbox.SendAsync(row.Id, new("owner-input", "Preserve the previous submission", GoalMessageKind.Correction,
            new("fixture", "owner-input", "owner")));
        var delivery = (await mailbox.BeginDeliveryForWorkerAsync(row.Id, "root", "original", lease.Token))!;
        await mailbox.RecordDeliveryAsync(delivery.Id, GoalDeliveryState.Uncertain, "Transport acknowledgement was not observed.");
        var result = await new FileGoalResults(Paths, source).RecordAsync(row.Id, "root", lease.Token,
            new(GoalResultKind.Submission, "Original submission") { State = GoalResultState.Pending, ExternalId = "original-submission" });
        var report = await new FileGoalReports(Paths, source).RecordAsync(row.Id, "root", lease.Token,
            new(DateOnly.FromDateTime(_now.UtcDateTime), "Existing progress") { ResultIds = [result.Id] });
        row = (await source.GetAsync(row.Id))!;
        Assert.True(await source.ControlAsync(row.Id, row.Version, CodingGoalControl.Pause, _now));
        row = (await source.GetAsync(row.Id))!;
        WriteIndex(Paths, ("root", null), ("child", "root"), ("unrelated", null));
        Write(Paths, "sessions/root.json", "{\"state\":{\"codex.sessionId\":\"native-resume-id\"}}");
        Write(Paths, "sessions/transcripts/root.jsonl", "retained provider transcript\n");
        Write(Paths, "sessions/plans/child.json", "{\"savedPlan\":true}");
        Write(Paths, "sessions/unrelated.json", "not selected");
        WriteIndex(_destination, ("existing", null));
        Write(_destination, "sessions/existing.json", "preserve the destination");
        Write(Paths, "settings.json", "private source settings are not the closure");

        var transferId = Guid.NewGuid().ToString("N");
        var coordinator = new FileCodingGoalTransfer(Paths, _destination);
        var moved = await coordinator.TransferAsync(row.Id, row.Version, transferId, Admission, Stopped);
        var destination = new FileCodingGoalStore(_destination);
        var saved = (await destination.GetAsync(row.Id))!;
        Assert.Equal(ContinualObjectiveStatus.Paused, saved.Status);
        Assert.Equal("Owned", CodingGoalTransferPolicy.Ownership(saved)!.State);
        Assert.Equal(receipt, Assert.Single(saved.Receipts));
        Assert.Equal(row.AttemptCount, saved.AttemptCount);
        Assert.Equal("native-resume-id", JsonNode.Parse(File.ReadAllText(Path.Combine(_destination.SessionsDirectory, "root.json")))!["state"]!["codex.sessionId"]!.GetValue<string>());
        Assert.Equal(3, ReadIndex(_destination).Count);
        Assert.True(File.Exists(Path.Combine(_destination.SessionsDirectory, "plans", "child.json")));
        Assert.False(File.Exists(Path.Combine(_destination.SessionsDirectory, "unrelated.json")));
        Assert.False(File.Exists(_destination.UserConfigPath));
        Assert.Equal(result, Assert.Single((await new FileGoalResults(_destination, destination).ListAsync(row.Id)).Results));
        var savedReport = Assert.Single((await new FileGoalReports(_destination, destination).ListAsync(row.Id)).Reports);
        Assert.Equal(report.Id, savedReport.Id); Assert.Equal(report.ResultIds, savedReport.ResultIds);
        var savedMessage = Assert.Single((await new FileGoalMailbox(_destination, destination).ReadAsync(row.Id)).Messages);
        Assert.Equal(message.Id, savedMessage.Id); Assert.Equal(GoalDeliveryState.Uncertain, savedMessage.State);
        var relinquished = (await source.GetAsync(row.Id))!;
        Assert.Equal(ContinualObjectiveStatus.Cancelled, relinquished.Status);
        Assert.Equal(receipt, Assert.Single(relinquished.Receipts));
        Assert.False(await source.ControlAsync(row.Id, relinquished.Version, CodingGoalControl.Resume, _now));
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.CreateOrJoinAsync(Start() with { IdempotencyKey = "another-trigger" }, _now));
        Assert.Equal(moved, await coordinator.TransferAsync(row.Id, row.Version, transferId, Admission, Stopped));
        var active = await destination.ActivateTransferredAsync(row.Id, saved.Version, transferId, _now);
        Assert.Equal(ContinualObjectiveStatus.RetryScheduled, active.Status);
        Assert.Equal(ContinualToolReceiptState.Started, Assert.Single(active.Receipts).State);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Interrupted_staging_is_inert_and_same_transfer_recovers_idempotently(int interruptedAt)
    {
        var source = new FileCodingGoalStore(Paths); var row = await Paused(source);
        var transferId = Guid.NewGuid().ToString("N"); var checks = 0;
        var transfer = new FileCodingGoalTransfer(Paths, _destination);
        await Assert.ThrowsAsync<InvalidOperationException>(() => transfer.TransferAsync(row.Id, row.Version, transferId,
            Admission, _ => Task.FromResult(++checks < interruptedAt)));
        var destination = new FileCodingGoalStore(_destination); var staged = (await destination.GetAsync(row.Id))!;
        Assert.Equal("Staged", CodingGoalTransferPolicy.Ownership(staged)!.State);
        Assert.False(await destination.ControlAsync(row.Id, staged.Version, CodingGoalControl.Resume, _now));
        Assert.False(await destination.UpdateAsync(row.Id, staged.Version, "Delayed editor", _now));
        Assert.Null(await destination.TryClaimAsync(row.Id, staged.Version, "late-worker", _now, _now.AddMinutes(1)));
        Assert.Equal(interruptedAt == 4 ? ContinualObjectiveStatus.Cancelled : ContinualObjectiveStatus.Paused,
            (await source.GetAsync(row.Id))!.Status);
        var completed = await transfer.TransferAsync(row.Id, row.Version, transferId, Admission, Stopped);
        Assert.Equal(2, completed.PreservedConversations);
        Assert.Equal(2, ReadIndex(_destination).Count);
        Assert.Equal("Owned", CodingGoalTransferPolicy.Ownership((await destination.GetAsync(row.Id))!)!.State);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("delete")]
    [InlineData("ledger")]
    [InlineData("session")]
    public async Task Competing_source_writer_or_deletion_prevents_relinquishment(string change)
    {
        var source = new FileCodingGoalStore(Paths); var row = await Paused(source); var checks = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => new FileCodingGoalTransfer(Paths, _destination)
            .TransferAsync(row.Id, row.Version, Guid.NewGuid().ToString("N"), Admission, async _ =>
            {
                if (++checks == 3)
                {
                    if (change == "edit") Assert.True(await new FileCodingGoalStore(Paths).UpdateAsync(row.Id, row.Version, "Newer owner correction", _now));
                    else if (change == "delete") await source.DeleteConversationAsync(row.ConversationId);
                    else if (change == "ledger") await new FileGoalMailbox(Paths, source).SendAsync(row.Id,
                        new("new-input", "Newer owner input", GoalMessageKind.Correction, new("fixture", "new-input", "owner")));
                    else Write(Paths, "sessions/transcripts/root.jsonl", "a newer transcript");
                }
                return true;
            }));
        var current = await source.GetAsync(row.Id);
        Assert.True(current is null || current.Status == ContinualObjectiveStatus.Paused);
        var staged = (await new FileCodingGoalStore(_destination).GetAsync(row.Id))!;
        Assert.Equal(ContinualObjectiveStatus.Paused, staged.Status);
        Assert.Equal("Staged", CodingGoalTransferPolicy.Ownership(staged)!.State);
    }

    [Fact]
    public async Task Destination_tombstone_and_conflicting_file_are_never_replaced_or_resurrected()
    {
        var source = new FileCodingGoalStore(Paths); var row = await Paused(source);
        Write(_destination, "sessions/root.json", "newer destination content");
        await Assert.ThrowsAsync<InvalidOperationException>(() => new FileCodingGoalTransfer(Paths, _destination)
            .TransferAsync(row.Id, row.Version, Guid.NewGuid().ToString("N"), Admission, Stopped));
        Assert.Equal("newer destination content", File.ReadAllText(Path.Combine(_destination.SessionsDirectory, "root.json")));
        Assert.Equal(ContinualObjectiveStatus.Paused, (await source.GetAsync(row.Id))!.Status);
        await new FileCodingGoalStore(_destination).DeleteConversationAsync("root");
        await Assert.ThrowsAsync<InvalidOperationException>(() => new FileCodingGoalTransfer(Paths, _destination)
            .TransferAsync(row.Id, row.Version, Guid.NewGuid().ToString("N"), Admission, Stopped));
        Assert.Null(await new FileCodingGoalStore(_destination).GetAsync(row.Id));
    }

    [Fact]
    public async Task Exact_email_scope_is_required_and_first_activation_rebinds_intent_without_expanding_it()
    {
        var source = new FileCodingGoalStore(Paths); var row = await source.CreateOrJoinAsync(Start(), _now);
        var lease = (await source.TryClaimAsync(row.Id, row.Version, "worker", _now, _now.AddMinutes(5)))!;
        var wait = await source.RegisterEmailWaitAsync(row.Id, lease.Token, "await-reply", "mail-app", new('a', 64),
            new(Guid.NewGuid(), "support@example.test", _now.AddMinutes(-1), _now.AddDays(1)), "Read existing response", true);
        row = (await source.GetAsync(row.Id))!;
        Assert.True(await source.ControlAsync(row.Id, row.Version, CodingGoalControl.Pause, _now));
        row = (await source.GetAsync(row.Id))!;
        WriteIndex(Paths, ("root", null)); Write(Paths, "sessions/root.json", "{}");
        var transferId = Guid.NewGuid().ToString("N"); var transfer = new FileCodingGoalTransfer(Paths, _destination);
        await Assert.ThrowsAsync<InvalidOperationException>(() => transfer.TransferAsync(row.Id, row.Version, transferId, Admission, Stopped));
        Assert.Null(await new FileCodingGoalStore(_destination).GetAsync(row.Id));
        var admitted = new CodingGoalTransferAdmission("Both executors are stopped.", "Exact existing account/profile was verified by the trusted host.",
            [new(wait.Id, wait.App, wait.ProfileIdentity, wait.Criteria.AccountId, wait.Intent)]);
        await transfer.TransferAsync(row.Id, row.Version, transferId, admitted, Stopped);
        var destination = new FileCodingGoalStore(_destination); var saved = (await destination.GetAsync(row.Id))!;
        var rebound = Assert.Single(CodingGoalPayload.Read(saved).EmailWaits);
        Assert.Equal(wait.Criteria, rebound.Criteria); Assert.Equal(wait.ProfileIdentity, rebound.ProfileIdentity);
        Assert.Equal(destination.EmailOwnerProfileIdentity, rebound.OwnerProfileIdentity);
        Assert.Equal(CodingGoalEmailWait.IntentFor(saved), rebound.Intent);
        saved = await destination.ActivateTransferredAsync(row.Id, saved.Version, transferId, _now);
        rebound = Assert.Single(CodingGoalPayload.Read(saved).EmailWaits);
        Assert.Equal(CodingGoalEmailWait.IntentFor(saved), rebound.Intent);
        Assert.Equal(wait.Criteria, rebound.Criteria); Assert.Equal("Armed", rebound.State);
        Assert.True(await destination.ControlAsync(saved.Id, saved.Version, CodingGoalControl.Pause, _now));
        var paused = (await destination.GetAsync(saved.Id))!;
        Assert.NotEqual(CodingGoalEmailWait.IntentFor(paused), Assert.Single(CodingGoalPayload.Read(paused).EmailWaits).Intent);
    }

    [Fact]
    public async Task Current_attachment_references_move_with_verified_bytes_and_original_mailbox_identity()
    {
        var source = new FileCodingGoalStore(Paths); var row = await Paused(source);
        using var input = new MemoryStream("the original user attachment"u8.ToArray());
        var attachment = await new AttachmentStore(Paths).ImportAsync("root", "brief.txt", input);
        Assert.True(await source.UpdateAsync(row.Id, row.Version, row.ObjectiveText, _now, attachments: [attachment]));
        var mailbox = new FileGoalMailbox(Paths, source);
        var references = await mailbox.PrepareAttachmentsAsync(row.Id, [attachment]);
        var message = await mailbox.SendAsync(row.Id, new("attached-brief", "Use the saved brief", GoalMessageKind.Idea,
            new("fixture", "attached-brief", "owner")) { Attachments = references });
        row = (await source.GetAsync(row.Id))!;
        await new FileCodingGoalTransfer(Paths, _destination).TransferAsync(row.Id, row.Version, Guid.NewGuid().ToString("N"), Admission, Stopped);
        var destination = new FileCodingGoalStore(_destination); var saved = (await destination.GetAsync(row.Id))!;
        var current = Assert.Single(CodingGoalPayload.Read(saved).Attachments);
        Assert.Equal(Path.Combine(_destination.RootDirectory, Path.GetRelativePath(Paths.RootDirectory, attachment.LocalPath)), current.LocalPath);
        Assert.Equal(attachment.Id, current.Id); Assert.Equal(attachment.Sha256, current.Sha256);
        Assert.Equal("the original user attachment", await File.ReadAllTextAsync(current.LocalPath));
        var savedMessage = Assert.Single((await new FileGoalMailbox(_destination, destination).ReadAsync(row.Id)).Messages);
        Assert.Equal(message.Id, savedMessage.Id);
        Assert.Equal(current.LocalPath, Assert.Single(savedMessage.Attachments!).LocalPath);
    }

    [Fact]
    public async Task Large_provider_history_transfers_through_bounded_streaming_with_exact_length_and_hash()
    {
        var source = new FileCodingGoalStore(Paths); var row = await Paused(source);
        const long length = 267L * 1024 * 1024;
        var original = Path.Combine(Paths.TranscriptsDirectory, "root.jsonl");
        using (var file = new FileStream(original, FileMode.Create, FileAccess.Write, FileShare.None)) file.SetLength(length);
        var receipt = await new FileCodingGoalTransfer(Paths, _destination).TransferAsync(row.Id, row.Version,
            Guid.NewGuid().ToString("N"), Admission, Stopped);
        var copied = Path.Combine(_destination.TranscriptsDirectory, "root.jsonl");
        Assert.Equal(length, new FileInfo(copied).Length);
        await using var first = File.OpenRead(original); await using var second = File.OpenRead(copied);
        Assert.Equal(await System.Security.Cryptography.SHA256.HashDataAsync(first), await System.Security.Cryptography.SHA256.HashDataAsync(second));
        Assert.Equal(2, receipt.PreservedConversations);
    }

    [Fact]
    public async Task Snapshot_rejects_active_or_stale_source_and_absent_quiescence_never_creates_destination_goal()
    {
        var source = new FileCodingGoalStore(Paths); var active = await source.CreateOrJoinAsync(Start(), _now);
        var id = Guid.NewGuid().ToString("N");
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.CreateTransferSnapshotAsync(active.Id, active.Version, id, _destination.RootDirectory));
        Assert.True(await source.ControlAsync(active.Id, active.Version, CodingGoalControl.Pause, _now));
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.CreateTransferSnapshotAsync(active.Id, active.Version, id, _destination.RootDirectory));
        var row = (await source.GetAsync(active.Id))!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => new FileCodingGoalTransfer(Paths, _destination)
            .TransferAsync(row.Id, row.Version, id, Admission, _ => Task.FromResult(false)));
        Assert.Null(await new FileCodingGoalStore(_destination).GetAsync(row.Id));
    }

    private static void Write(SwarmCodeDataPaths paths, string relative, string contents)
    {
        var file = Path.Combine(paths.RootDirectory, relative); Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, contents);
    }
    private static void WriteIndex(SwarmCodeDataPaths paths, params (string Id, string? Parent)[] sessions)
        => Write(paths, "sessions/index.json", JsonSerializer.Serialize(new { sessions = sessions.Select(row => new
        { id = row.Id, parentSessionId = row.Parent, repositoryRoot = "/retained/project" }), recentRepositories = new[] { "/retained/project" } }));
    private static JsonArray ReadIndex(SwarmCodeDataPaths paths) => JsonNode.Parse(File.ReadAllText(paths.SessionIndexPath))!["sessions"]!.AsArray();
}
