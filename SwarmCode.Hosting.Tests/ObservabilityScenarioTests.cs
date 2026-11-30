using System.Text.Json;
using SwarmCore.Agent.Communication;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.Observability;
using SwarmCore.Coding.SelfImprovement;
using SwarmCode.Hosting.Goals;

namespace SwarmCode.Hosting.Tests;

/// <summary>Credential-free fixture used by both the persistent-store tests and the owned native UI probe.</summary>
public static class ObservabilityFixture
{
    public sealed record Identity(Guid GoalId, string ConversationId, string BuilderId, string ReviewerId);
    public static async Task<Identity> SeedAsync(string profile, string repository)
    {
        var paths = new SwarmCodeDataPaths(profile); Directory.CreateDirectory(repository);
        var sessions = new WorkspaceSessionCatalog(paths);
        var root = await sessions.CreateAsync(repository, "Reach the right audience", "fixture", model: "fixture-cloud");
        var builder = await sessions.CreateAsync(repository, "Website builder", "fixture", model: "fixture-local", parentSessionId: root.Id);
        var reviewer = await sessions.CreateAsync(repository, "Independent reviewer", "fixture", model: "fixture-cloud", parentSessionId: builder.Id);
        var now = DateTimeOffset.UtcNow;
        var goals = new FileCodingGoalStore(paths);
        var goal = await goals.CreateOrJoinAsync(new ContinualObjectiveStart { Surface = "coding-goal", PartitionKey = CodingGoalOrchestrator.Partition,
            IdempotencyKey = "team-observability-fixture", ConversationId = root.Id, ExecutorKey = CodingGoalOrchestrator.ExecutorKey,
            ObjectiveText = "Help the right audience discover the project through useful website work", ObjectiveSummary = "Reach the right audience",
            Authority = ContinualObjectiveAuthority.UserRequested("Synthetic UI fixture"), ExecutorPayloadJson = JsonSerializer.Serialize(new CodingGoalPayload([], repository)) }, now);
        var lease = (await goals.TryClaimAsync(goal.Id, goal.Version, "fixture", now, now.AddMinutes(10)))!;
        var results = new FileGoalResults(paths, goals); var reports = new FileGoalReports(paths, goals);
        var first = await results.RecordAsync(goal.Id, root.Id, lease.Token, new(GoalResultKind.Post, "Published a practical getting-started guide")
        { Url = "https://example.org/guides/getting-started?token=FIXTURE_PRIVATE_QUERY", State = GoalResultState.Verified, ExternalId = "guide", Summary = "A useful guide is available for new readers.", Evidence = "fixture/readback.json" });
        await results.RecordAsync(goal.Id, root.Id, lease.Token, new(GoalResultKind.Submission, "Submitted the project for directory review")
        { Url = "https://directory.example.org/review/one", State = GoalResultState.Pending, ExternalId = "directory", Summary = "Awaiting a moderator decision." });
        await results.RecordAsync(goal.Id, root.Id, lease.Token, new(GoalResultKind.Message, "A contact route could not be verified")
        { Url = "https://directory.example.org/contact", State = GoalResultState.Failed, ExternalId = "contact", Summary = "No message was sent." });
        await reports.RecordAsync(goal.Id, root.Id, lease.Token, new(DateOnly.FromDateTime(now.UtcDateTime), "A useful guide is live; directory review is pending")
        { Achieved = "The guide gives new readers a clear path to try the project. The directory submission is still awaiting review.",
            Metrics = new Dictionary<string, string> { ["Guide views (fixture)"] = "12", ["Replies (fixture)"] = "2" },
            Held = [new("Contact another publication", "A permitted contact route has not been confirmed")], ResultIds = [first.Id] });
        await goals.UpsertReceiptAsync(goal.Id, lease.Token, new(goal.Id, 1, 1, "website-check", "fixture.web.read", ContinualToolReceiptState.Completed,
            ContinualSideEffectClass.ReadOnly, "{\"url\":\"https://example.org/guides/getting-started?token=FIXTURE_PRIVATE_QUERY\"}", "Guide read back", false, now, now));
        var latest = (await goals.GetAsync(goal.Id))!;
        await goals.ControlAsync(goal.Id, latest.Version, CodingGoalControl.Pause, now.AddSeconds(1));
        latest = (await goals.GetAsync(goal.Id))!;
        var backlog = new JsonFileSelfImprovementBacklog(paths.SelfImprovementDirectory);
        await backlog.UpsertByFingerprintAsync("fixture-repair", () => new SelfImprovementItem { Id = "fixture-repair", Fingerprint = "fixture-repair", Kind = SelfImprovementKind.Defect,
            Title = "Recover a website reader after a contract change", Details = "Synthetic repair: checks passed; installation has no proof yet.", Stage = SelfImprovementStage.Merged,
            GoalRepair = GoalRepairLink.From(latest, now), FirstSeenUtc = now.UtcDateTime, LastSeenUtc = now.UtcDateTime, SessionId = builder.Id, Note = "Fixture checks passed." }, _ => null);
        var agents = new JsonFileAgentTeamStore(paths.AgentsDirectory);
        await agents.SaveAsync(new AgentRecord { Id = builder.Id, ParentId = root.Id, RootId = root.Id, Depth = 1, Title = "Website builder", Task = "Prepare a useful guide and record what it contributes to the goal.",
            Model = "fixture-local", Lane = "local-fixture", State = AgentState.Idle, Result = "Guide prepared and saved. Independent review is complete.", ResultDelivered = true,
            Handoff = new("fixture-builder", AgentHandoffState.Collected), CreatedUtc = now.UtcDateTime, UpdatedUtc = now.UtcDateTime, ToolCalls = 7, Turns = 2 }, default);
        await agents.SaveAsync(new AgentRecord { Id = reviewer.Id, ParentId = builder.Id, RootId = root.Id, Depth = 2, Title = "Independent reviewer", Task = "Check the guide's claims, links and recorded evidence.",
            Model = "fixture-cloud", Lane = "cloud-fixture", State = AgentState.Idle, Result = "Readback complete. Pending directory review is not counted as accepted.", ResultDelivered = true,
            Handoff = new("fixture-review", AgentHandoffState.Collected), CreatedUtc = now.UtcDateTime.AddSeconds(1), UpdatedUtc = now.UtcDateTime, ToolCalls = 4, Turns = 1 }, default);
        // Disable all automatic fixture execution; these files contain no provider credentials.
        await File.WriteAllTextAsync(Path.Combine(profile, "settings.json"), "{\"Coding\":{\"SelfImprovement\":{\"Enabled\":false},\"Agents\":{\"Enabled\":false}}}");
        return new(goal.Id, root.Id, builder.Id, reviewer.Id);
    }
}

public sealed class ObservabilityScenarioTests : TempDirTest
{
    [Theory]
    [InlineData(ContinualObjectiveStatus.WaitingForInput, true)]
    [InlineData(ContinualObjectiveStatus.RetryScheduled, false)]
    [InlineData(ContinualObjectiveStatus.Completed, false)]
    public async Task Progress_attention_follows_saved_status_not_a_retained_tool_failure(ContinualObjectiveStatus status, bool needsInput)
    {
        var goals = new FileCodingGoalStore(Paths); var now = DateTimeOffset.UtcNow;
        var goal = await goals.CreateOrJoinAsync(new() { Surface = "coding", PartitionKey = CodingGoalOrchestrator.Partition,
            IdempotencyKey = "progress-status", ConversationId = "progress-status", ExecutorKey = "coding",
            ObjectiveText = "Prepare a client message", ObjectiveSummary = "Client message",
            Authority = ContinualObjectiveAuthority.UserRequested("fixture"),
            ExecutorPayloadJson = JsonSerializer.Serialize(new CodingGoalPayload([], Tmp)) }, now);
        var lease = (await goals.TryClaimAsync(goal.Id, goal.Version, "fixture", now, now.AddMinutes(1)))!;
        const string failure = "{\"ExitCode\":1,\"Stderr\":\"Earlier tool error\"}";
        Assert.True(await goals.ApplyTransitionAsync(goal.Id, lease.Token, new(status, now, now, null,
            "Revised message saved", failure, null, "Review the exact message", 0)));
        var reader = new GoalProgressReader(goals, new FileGoalResults(Paths, goals), new FileGoalReports(Paths, goals), new FileGoalLedger(goals));
        var progress = (await reader.ReadAsync(goal.Id))!;
        Assert.Equal(failure, progress.LastFailure);
        Assert.Equal(needsInput, progress.AttentionSummary is not null);
        if (needsInput) Assert.Contains("read its question and reply", progress.AttentionSummary);
    }

    [Fact]
    public async Task Real_saved_goal_results_reports_receipts_and_repairs_read_back_without_mutation_after_restart()
    {
        var identity = await ObservabilityFixture.SeedAsync(Paths.RootDirectory, Path.Combine(Tmp, "project"));
        var goals = new FileCodingGoalStore(Paths); var results = new FileGoalResults(Paths, goals); var reports = new FileGoalReports(Paths, goals);
        var before = await goals.GetAsync(identity.GoalId); var version = before!.Version;
        var reader = new GoalProgressReader(goals, results, reports, new FileGoalLedger(goals), new JsonFileSelfImprovementBacklog(Paths.SelfImprovementDirectory));
        var progress = (await reader.ReadAsync(identity.GoalId))!;
        Assert.Equal(3, progress.ResultsLoaded); Assert.Equal(2, progress.Sites.Count); Assert.Single(progress.Reports); Assert.Single(progress.Repairs);
        Assert.DoesNotContain("FIXTURE_PRIVATE_QUERY", JsonSerializer.Serialize(progress));
        Assert.Contains(progress.Sites.SelectMany(s => s.Outcomes), r => r.Contribution is not null);
        Assert.Equal("Awaiting installation", progress.Repairs[0].Steps[3].Label);
        Assert.Single(progress.Activity); Assert.Equal("Observed", progress.Activity[0].Kind);
        var after = (await new FileCodingGoalStore(Paths).GetAsync(identity.GoalId))!;
        Assert.Equal(version, after.Version); Assert.Equal(before.Receipts, after.Receipts); Assert.Equal(ContinualObjectiveStatus.Paused, after.Status);
        Assert.Null(await reader.ReadAsync(Guid.NewGuid()));
    }
    [Fact]
    public async Task Timeline_reads_the_actual_saved_installed_continuation_and_rejects_other_bindings()
    {
        var store = new FileCodingGoalStore(Paths); var now = DateTimeOffset.UtcNow;
        var goal = await store.CreateOrJoinAsync(new() { Surface = "coding", PartitionKey = CodingGoalOrchestrator.Partition, IdempotencyKey = "timeline",
            ConversationId = "timeline-session", ExecutorKey = "coding", ObjectiveText = "Finish fixture", ObjectiveSummary = "Fixture",
            Authority = ContinualObjectiveAuthority.UserRequested("fixture"), ExecutorPayloadJson = JsonSerializer.Serialize(new CodingGoalPayload([], Tmp)) }, now);
        var lease = (await store.TryClaimAsync(goal.Id, goal.Version, "fixture", now, now.AddMinutes(1)))!;
        Assert.True(await store.ApplyTransitionAsync(goal.Id, lease.Token, new(ContinualObjectiveStatus.Uncertain, now, now, null, "Saved", "Fixture contract failure", null, "Inspect fixture", 0)));
        goal = (await store.GetAsync(goal.Id))!; var binding = GoalRepairLink.From(goal, now);
        var item = new SelfImprovementItem { Id = "timeline-repair", Fingerprint = "timeline-repair", Title = "Fixture repair", Details = "Fixture", Kind = SelfImprovementKind.Defect,
            Stage = SelfImprovementStage.Merged, GoalRepair = binding };
        Assert.True(await store.TryResumeAfterRepairAsync(binding, item.Id, "Host fixture installed-proof contract", now));
        var resumed = (await new FileCodingGoalStore(Paths).GetAsync(goal.Id))!;
        Assert.All(RepairProgressView.From(item, resumed).Steps, s => Assert.Equal("complete", s.State));
        Assert.Contains("Installation verified", RepairProgressView.From(item, resumed).Steps.Select(s => s.Label));
        var continuation = CodingGoalPayload.Read(resumed).RepairContinuation!;
        foreach (var bad in new[] { continuation with { ItemId = "other" }, continuation with { IntentDigest = "other" }, continuation with { ScheduledVersion = resumed.Version + 1 } })
        {
            var changed = resumed with { ExecutorPayloadJson = JsonSerializer.Serialize(CodingGoalPayload.Read(resumed) with { RepairContinuation = bad }) };
            Assert.NotEqual("complete", RepairProgressView.From(item, changed).Steps[^1].State);
        }
        Assert.NotEqual("complete", RepairProgressView.From(item with { GoalRepair = binding with { GoalId = Guid.NewGuid() } }, resumed).Steps[^1].State);
    }

}
