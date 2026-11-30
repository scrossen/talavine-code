using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SwarmCode.Hosting.Goals;
using SwarmCode.Hosting.Improvement;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.SelfImprovement;

namespace SwarmCode.Hosting.Tests;

public sealed class BlockerBindingTests : TempDirTest
{
    [Theory]
    [InlineData("execution-checkpoint", true)]
    [InlineData("terminal-recovery", false)]
    [InlineData("saved-report-correction", false)]
    [InlineData("changed-output", false)]
    public async Task Repair_capture_archives_only_a_matching_unaccepted_execution_checkpoint(string provenance, bool allowed)
    {
        var store = new FileCodingGoalStore(Paths); var goal = await Failure(store);
        var file = Path.Combine(Paths.RootDirectory, "goals", "objectives.json");
        var doc = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(file))!;
        var candidate = ContinualVerificationCandidatePolicy.Create(goal, goal.LastOutput!, DateTimeOffset.UtcNow)
            with { Provenance = provenance == "changed-output" ? "execution-checkpoint" : provenance };
        if (provenance == "changed-output") candidate = candidate with { OutputSha256 = new string('A', 64) };
        doc["rows"]![0]!["verificationCandidate"] = JsonSerializer.SerializeToNode(candidate, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        doc["stamp"] = Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(file, doc.ToJsonString());
        goal = (await new FileCodingGoalStore(Paths).GetAsync(goal.Id))!;
        var backlog = new InMemorySelfImprovementBacklog();
        var item = await Coordinator(backlog, store, new() { AutoApplyGoalRepairs = true }).ObserveAsync(goal);
        var saved = (await new FileCodingGoalStore(Paths).GetAsync(goal.Id))!;
        Assert.Equal(allowed ? ContinualObjectiveStatus.Uncertain : ContinualObjectiveStatus.RetryScheduled, saved.Status);
        if (allowed)
        {
            Assert.Null(saved.VerificationCandidate); Assert.Equal(candidate, CodingGoalPayload.Read(saved).RepairBlocker!.RetiredVerificationCandidate);
            Assert.Equal(candidate, item!.Blocker!.RetiredVerificationCandidate); Assert.Equal(goal.LastOutput, saved.LastOutput);
            Assert.Equal(JsonSerializer.Serialize(goal.Receipts), JsonSerializer.Serialize(saved.Receipts));
        }
        else { Assert.NotNull(saved.VerificationCandidate); Assert.Null(item); }
    }
    private sealed class NotInstalled : ISelfImprovementInstalledFixVerifier
    { public Task<string?> VerifyAsync(SelfImprovementItem item, CancellationToken ct = default) => Task.FromResult<string?>(null); }
    private async Task<ContinualObjectiveSnapshot> Failure(FileCodingGoalStore store, bool capability = false, string? failure = null, bool failed = false, bool noReceipts = false)
    {
        var now = DateTimeOffset.UtcNow;
        var goal = await store.CreateOrJoinAsync(new() { Surface = "coding", PartitionKey = CodingGoalOrchestrator.Partition,
            IdempotencyKey = Guid.NewGuid().ToString("N"), ConversationId = Guid.NewGuid().ToString("N"), ExecutorKey = CodingGoalOrchestrator.ExecutorKey,
            ObjectiveText = "Verify synthetic contract", ObjectiveSummary = "Fixture", Authority = ContinualObjectiveAuthority.UserRequested("fixture"),
            ExecutorPayloadJson = JsonSerializer.Serialize(new CodingGoalPayload([], Tmp)) }, now);
        var lease = (await store.TryClaimAsync(goal.Id, goal.Version, "fixture", now, now.AddMinutes(1)))!;
        for (var i = 0; i < (noReceipts ? 0 : capability ? 1 : 3); i++)
        {
            var tool = capability ? "harness.decline" : "contract.validate";
            var input = capability ? "{\"reason\":\"No tool implements this missing capability\"}" : "{}";
            var output = capability ? "declined" : i == 2 ? "tool recovery exhausted" : "invalid contract";
            Assert.True(await store.UpsertReceiptAsync(goal.Id, lease.Token, new(goal.Id, 1, i + 1, "call" + i, tool,
                ContinualToolReceiptState.Completed, ContinualSideEffectClass.ReadOnly, input, output, !capability, now, now)));
        }
        Assert.True(await store.ApplyTransitionAsync(goal.Id, lease.Token, new(failed ? ContinualObjectiveStatus.Failed : ContinualObjectiveStatus.RetryScheduled,
            now, now, failed ? null : now.AddSeconds(1), "Saved output", failure ?? "Contract still fails", null, "Retry", 0)));
        return (await store.GetAsync(goal.Id))!;
    }
    private static GoalSelfImprovementCoordinator Coordinator(ISelfImprovementBacklog backlog, ICodingGoalStore store, SelfImprovementOptions options)
        => new(new(backlog, () => options), store, new NotInstalled());

    [Fact]
    public async Task Concurrent_capture_is_goal_scoped_atomic_and_does_not_copy_raw_receipts()
    {
        var store = new FileCodingGoalStore(Paths); var a = await Failure(store); var b = await Failure(store);
        var backlog = new JsonFileSelfImprovementBacklog(Paths.SelfImprovementDirectory);
        var options = new SelfImprovementOptions { AutoApplyGoalRepairs = true };
        var coordinator = Coordinator(backlog, store, options);
        var reportedWithBinding = false;
        var reporter = new SelfImprovementReporter(backlog, () => options);
        reporter.Reported += (item, _) => { Assert.NotNull(item.GoalRepair); reportedWithBinding = true; };
        coordinator = new(reporter, store, new NotInstalled());
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => coordinator.ObserveAsync(a)));
        await coordinator.ObserveAsync(b);
        var items = await backlog.ListAsync(); Assert.Equal(2, items.Count); Assert.True(reportedWithBinding);
        Assert.Equal(2, items.Select(i => i.GoalRepair!.GoalId).Distinct().Count());
        Assert.All(items, i => { Assert.NotNull(i.Blocker); Assert.DoesNotContain("invalid contract", i.Details); });
    }
    [Fact]
    public async Task Full_backlog_retains_a_truthful_pending_capture_and_restart_retries_it()
    {
        var store = new FileCodingGoalStore(Paths); var goal = await Failure(store);
        var backlog = new JsonFileSelfImprovementBacklog(Paths.SelfImprovementDirectory);
        var options = new SelfImprovementOptions { AutoApplyGoalRepairs = true, MaxQueued = 0 };
        Assert.Null(await Coordinator(backlog, store, options).ObserveAsync(goal));
        goal = (await store.GetAsync(goal.Id))!;
        Assert.Equal(ContinualObjectiveStatus.Uncertain, goal.Status); Assert.NotNull(CodingGoalPayload.Read(goal).RepairBlocker);
        Assert.Contains("capture", goal.ContinuationFeedback); Assert.Empty(await backlog.ListAsync());
        options.MaxQueued = 10;
        var item = await Coordinator(new JsonFileSelfImprovementBacklog(Paths.SelfImprovementDirectory), new FileCodingGoalStore(Paths), options).ObserveAsync(goal);
        Assert.Equal(goal.Id, item!.GoalRepair!.GoalId); Assert.Single(await backlog.ListAsync());
    }
    [Theory]
    [InlineData("edit")]
    [InlineData("pause")]
    [InlineData("delete")]
    public async Task New_controls_and_deletion_supersede_saved_blockers_without_rebasing_old_receipts(string change)
    {
        var store = new FileCodingGoalStore(Paths); var goal = await Failure(store);
        var backlog = new InMemorySelfImprovementBacklog(); var options = new SelfImprovementOptions { AutoApplyGoalRepairs = true };
        var coordinator = Coordinator(backlog, store, options);
        var item = (await coordinator.ObserveAsync(goal))!; goal = (await store.GetAsync(goal.Id))!;
        if (change == "delete") { await store.DeleteConversationAsync(goal.ConversationId); Assert.Null(await coordinator.ObserveAsync(goal)); return; }
        if (change == "edit") Assert.True(await store.UpdateAsync(goal.Id, goal.Version, "A new objective", DateTimeOffset.UtcNow));
        else Assert.True(await store.ControlAsync(goal.Id, goal.Version, CodingGoalControl.Pause, DateTimeOffset.UtcNow));
        var stopped = (await store.GetAsync(goal.Id))!;
        Assert.Null(CodingGoalPayload.Read(stopped).RepairBlocker);
        Assert.True(await store.ControlAsync(stopped.Id, stopped.Version, CodingGoalControl.Resume, DateTimeOffset.UtcNow));
        var resumed = (await store.GetAsync(goal.Id))!;
        Assert.Null(await coordinator.ObserveAsync(resumed));
        Assert.Equal(ContinualObjectiveStatus.RetryScheduled, (await store.GetAsync(goal.Id))!.Status);
        Assert.Equal(item.GoalRepair, Assert.Single(await backlog.ListAsync()).GoalRepair);
    }
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Capability_capture_preserves_feature_and_defect_switches(bool features, bool defects)
    {
        var store = new FileCodingGoalStore(Paths); var goal = await Failure(store, capability: true);
        var backlog = new InMemorySelfImprovementBacklog();
        var item = await Coordinator(backlog, store, new() { AutoApplyGoalRepairs = true, CaptureFeatureRequests = features, CaptureDefects = defects }).ObserveAsync(goal);
        if (features) Assert.Equal(SelfImprovementKind.FeatureRequest, item!.Kind);
        else { Assert.Null(item); Assert.Equal(goal.Version, (await store.GetAsync(goal.Id))!.Version); }
    }
    [Fact]
    public async Task Exception_wrapping_does_not_turn_an_authority_hold_into_a_code_repair()
    {
        var store = new FileCodingGoalStore(Paths);
        var goal = await Failure(store, failure: "InvalidOperationException: permission denied", noReceipts: true);
        var backlog = new InMemorySelfImprovementBacklog();
        Assert.Null(await Coordinator(backlog, store, new() { AutoApplyGoalRepairs = true }).ObserveAsync(goal));
        Assert.Empty(await backlog.ListAsync()); Assert.Equal(goal.Version, (await store.GetAsync(goal.Id))!.Version);
    }

    [Fact]
    public async Task A_new_goal_supersedes_a_failed_repair_under_the_inventory_lock()
    {
        var store = new FileCodingGoalStore(Paths); var old = await Failure(store, failed: true);
        var backlog = new InMemorySelfImprovementBacklog();
        var item = (await Coordinator(backlog, store, new() { AutoApplyGoalRepairs = true }).ObserveAsync(old))!;
        var newer = await store.CreateOrJoinAsync(new() { Surface = "coding", PartitionKey = old.PartitionKey,
            IdempotencyKey = Guid.NewGuid().ToString("N"), ConversationId = old.ConversationId, ExecutorKey = old.ExecutorKey,
            ObjectiveText = "A different new goal", ObjectiveSummary = "New", Authority = old.Authority,
            ExecutorPayloadJson = old.ExecutorPayloadJson }, DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.False(await store.TryResumeAfterRepairAsync(item.GoalRepair!, item.Id, "Verified installed fixture", DateTimeOffset.UtcNow));
        Assert.Equal(ContinualObjectiveStatus.Failed, (await store.GetAsync(old.Id))!.Status);
        Assert.Equal(newer.Id, (await store.GetLatestForConversationAsync(old.PartitionKey, old.ConversationId))!.Id);
    }

    [Fact]
    public async Task Uncertain_handoff_is_never_repaired_or_resent_and_exhausted_refusal_is_deduped()
    {
        var backlog = new InMemorySelfImprovementBacklog(); var services = new ServiceCollection();
        services.AddSingleton(new SelfImprovementReporter(backlog, () => new())); await using var provider = services.BuildServiceProvider();
        var record = new AgentRecord { Id = "child", ParentId = "parent", RootId = "parent", Title = "Fixture", Task = "Fixture", State = AgentState.Idle,
            Handoff = new("receipt", AgentHandoffState.Uncertain, 3) };
        await SelfImprovementCapture.HandoffBlockedAsync(provider, record); Assert.Empty(await backlog.ListAsync());
        record = record with { Handoff = record.Handoff with { State = AgentHandoffState.NeedsAttention } };
        await SelfImprovementCapture.HandoffBlockedAsync(provider, record); await SelfImprovementCapture.HandoffBlockedAsync(provider, record);
        var item = Assert.Single(await backlog.ListAsync()); Assert.Equal(1, item.Occurrences); Assert.Null(item.GoalRepair);
        Assert.Equal(AgentHandoffState.NeedsAttention, record.Handoff.State);
    }
}
