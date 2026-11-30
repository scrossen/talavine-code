using SwarmCore.Agent.Communication;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.Observability;
using SwarmCore.Coding.SelfImprovement;

namespace SwarmCore.Coding.Tests;

public sealed class ObservabilityTests
{
    private static AgentRecord Agent(string id, string parent = "root", AgentState state = AgentState.Running) => new()
    { Id = id, ParentId = parent, RootId = "root", Title = id, Task = "Check a fixture", State = state, CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow };
    [Fact] public void Map_retains_context_and_does_not_lose_cycles_or_orphans()
    {
        var records = new[] { Agent("lead", state: AgentState.Idle), Agent("worker", "lead"), Agent("a", "b"), Agent("b", "a"), Agent("orphan", "missing") };
        var map = TeamMapView.Build(records);
        var nodes = map.Groups.SelectMany(g => g.Nodes).ToArray();
        Assert.Equal(5, nodes.Length); Assert.Equal(5, nodes.Select(n => n.Agent.Id).Distinct().Count());
        Assert.True(nodes.Single(n => n.Agent.Id == "lead").ContextOnly);
        Assert.Equal("lead", nodes.Single(n => n.Agent.Id == "worker").ParentAgentId);
    }
    [Fact] public void Saved_running_and_finished_turns_do_not_claim_live_work_or_goal_completion()
    {
        Assert.Equal("Status unknown", TeamMapView.Status(Agent("stale")));
        Assert.Equal("Turn finished", TeamMapView.Status(Agent("finished", state: AgentState.Idle)));
        Assert.Equal("quiet", TeamMapView.Tone(Agent("stale")));
    }
    [Fact] public void Large_team_is_bounded_without_discarding_total()
    {
        var map = TeamMapView.Build(Enumerable.Range(0, 1200).Select(i => Agent("a" + i)), maximum: 100);
        Assert.Equal(1200, map.Total); Assert.Equal(1100, map.Hidden); Assert.Equal(100, map.Groups.SelectMany(g => g.Nodes).Count());
        Assert.Equal("a1199", Assert.Single(TeamMapView.Build(Enumerable.Range(0, 1200).Select(i => Agent("a" + i)), query: "a1199").Groups.SelectMany(g => g.Nodes)).Agent.Id);
    }
    [Theory]
    [InlineData("https://example.org/post?token=secret#code", "https://example.org/post")]
    [InlineData("https://user:password@example.org/post", null)]
    [InlineData("http://127.0.0.1/private", null)]
    [InlineData("http://192.168.1.1/private", null)]
    [InlineData("https://box.internal/private", null)]
    [InlineData("javascript:alert(1)", null)]
    public void Website_targets_are_sanitized_not_only_labels(string input, string? expected) => Assert.Equal(expected, GoalProgressView.SafeUrl(input));
    [Fact] public void Contribution_requires_exact_result_identity_and_goal_scope()
    {
        var id = Guid.NewGuid(); var other = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        GoalResult Result(string key, Guid goal) => new(key, goal, 1, 1, now, now, GoalResultKind.Post, GoalResultState.Pending, "Post", "https://example.org/post?token=secret", null, "Awaiting moderation", "agent", "external-" + key, null);
        GoalReport Report(Guid goal, string[] ids) => new("report", goal, 1, 2, now, DateOnly.FromDateTime(now.Date), "Report", "Reached a relevant audience", new Dictionary<string, string>(), [], [], ids, "agent", null);
        var groups = GoalProgressView.Group(id, [Result("one", id), Result("two", id), Result("foreign", other)], [Report(other, ["two"]), Report(id, ["external-one"])]);
        Assert.Single(groups); Assert.Equal(2, groups[0].Outcomes.Count);
        Assert.NotNull(groups[0].Outcomes.Single(r => r.Id == "one").Contribution);
        Assert.Null(groups[0].Outcomes.Single(r => r.Id == "two").Contribution);
        Assert.All(groups[0].Outcomes, r => Assert.DoesNotContain("secret", r.Url!));
        Assert.All(groups[0].Outcomes, r => Assert.Equal("Pending", r.State));
    }
    [Fact] public void Merged_repair_is_not_installed_and_running_goal_is_not_repair_resume_proof()
    {
        var item = new SelfImprovementItem { Id = "fix", Kind = SelfImprovementKind.Defect, Fingerprint = "fix", Title = "Fixture repair", Details = "test", Stage = SelfImprovementStage.Merged };
        var view = RepairProgressView.From(item);
        Assert.Equal("Installation status unknown", view.Steps[3].Label);
        Assert.Equal(4, view.Steps.Count);
        Assert.Contains("not loaded", view.Note);
    }
    [Fact] public void Raw_prose_links_do_not_leak_query_or_userinfo()
    {
        var text = GoalProgressView.Text("See https://example.org/post?token=TOPSECRET and https://me:PASSWORD@example.org/private");
        Assert.DoesNotContain("TOPSECRET", text); Assert.DoesNotContain("PASSWORD", text);
    }
    [Fact] public void Native_binary_and_arbitrary_proxy_are_not_cloud_locality_evidence()
    {
        Assert.All(SwarmCore.Coding.Routing.CodingLaneDiscovery.NativeLanes(_ => true), l => Assert.Equal(SwarmCore.Coding.Routing.CodingModelLocation.Unknown, l.ModelLocation));
        Assert.Equal(SwarmCore.Coding.Routing.CodingModelLocation.Unknown, SwarmCore.Coding.Routing.CodingModelLocations.ReviewedEndpoint("OpenAI", "http://127.0.0.1:1234/v1"));
        Assert.Equal(SwarmCore.Coding.Routing.CodingModelLocation.Unknown, SwarmCore.Coding.Routing.CodingModelLocations.ReviewedEndpoint("unknown", "https://example.org"));
        Assert.Equal(SwarmCore.Coding.Routing.CodingModelLocation.Cloud, SwarmCore.Coding.Routing.CodingModelLocations.ReviewedEndpoint("OpenAI", new SwarmCore.LlmRouting.Configuration.OpenAIProviderOptions().Endpoint));
    }
    [Fact] public void Locality_requires_ondevice_metadata_and_the_actual_endpoint()
    {
        var model = new SwarmCore.LlmRouting.LocalRuntime.OllamaInstalledModel("fixture", "digest", 1, ["tools"], true);
        Assert.Equal(SwarmCore.Coding.Routing.CodingModelLocation.ThisDevice, Assert.Single(SwarmCore.Coding.Routing.OllamaCodingLanes.Merge([], "http://localhost:11434", [model], [], false)).ModelLocation);
        Assert.Equal(SwarmCore.Coding.Routing.CodingModelLocation.RemoteServer, Assert.Single(SwarmCore.Coding.Routing.OllamaCodingLanes.Merge([], "https://model.example.org", [model], [], false)).ModelLocation);
        Assert.Empty(SwarmCore.Coding.Routing.OllamaCodingLanes.Merge([], "http://localhost:11434", [model with { IsOnDevice = false }], [], false));
    }
    [Fact] public void Fresh_observations_drop_future_routes_and_stale_observations_drop_all_routes()
    {
        var now = DateTime.UtcNow;
        var observation = new AgentRuntimeObservation(1, now, AgentPresence.Present, AgentActivity.Working, AgentResumability.Live)
        { ModelRoutes = [new("local", "Fixture", "first", SwarmCore.Coding.Routing.CodingModelLocation.ThisDevice, now), new("cloud", "Fixture", "future", SwarmCore.Coding.Routing.CodingModelLocation.Cloud, now.AddMinutes(1))] };
        Assert.Equal("first", Assert.Single(AgentRuntimeStatus.From(observation, now, TimeSpan.FromSeconds(45)).ModelRoutes).Model);
        Assert.Empty(AgentRuntimeStatus.From(observation, now.AddMinutes(1), TimeSpan.FromSeconds(45)).ModelRoutes);
    }
    [Fact] public void Undelivered_terminal_reports_stay_on_the_active_map()
    {
        var agent = Agent("waiting", state: AgentState.Idle) with { Handoff = new("r", AgentHandoffState.Pending) };
        Assert.Single(TeamMapView.Build([agent]).Groups);
    }

    [Fact] public void Model_and_provider_overrides_invalidate_locality_in_every_record_copy()
    {
        var lane = new SwarmCore.Coding.Routing.CodingLane("local", "Fixture", "small") { ModelLocation = SwarmCore.Coding.Routing.CodingModelLocation.ThisDevice };
        Assert.Equal(SwarmCore.Coding.Routing.CodingModelLocation.ThisDevice, (lane with { Model = "small" }).ModelLocation);
        Assert.Equal(SwarmCore.Coding.Routing.CodingModelLocation.Unknown, (lane with { Model = "cloud-alias" }).ModelLocation);
        Assert.Equal(SwarmCore.Coding.Routing.CodingModelLocation.Unknown, (lane with { Provider = "Different" }).ModelLocation);
    }

    [Fact] public void Timeline_requires_exact_continuation_and_shows_failure_and_historical_context()
    {
        var goal = new ContinualObjectiveSnapshot { Id = Guid.NewGuid(), Surface = "coding-goal", PartitionKey = "fixture", IdempotencyKey = "fixture", ConversationId = "fixture",
          ExecutorKey = "fixture", ObjectiveText = "Original", ObjectiveSummary = "Original", Authority = ContinualObjectiveAuthority.UserRequested("fixture"), Version = 4 };
        var binding = GoalRepairLink.From(goal, DateTimeOffset.UtcNow);
        var item = new SelfImprovementItem { Id = "fix", Fingerprint = "fix", Kind = SelfImprovementKind.Defect, Title = "Repair", Details = "Fixture", Stage = SelfImprovementStage.Merged, GoalRepair = binding };
        var continued = goal with { ExecutorPayloadJson = System.Text.Json.JsonSerializer.Serialize(new CodingGoalPayload([], null) { RepairContinuation = new("fix", 4, binding.IntentDigest) }) };
        // Intent changed from a legacy null payload to structured payload; do not let it accidentally prove a resume.
        Assert.DoesNotContain(RepairProgressView.From(item, continued).Steps, s => s.Label == "Continuation scheduled" && s.State == "complete");
        var failure = item with { ActivationFailure = new("attempt", "commit", 1, "build", DateTime.UtcNow, "Failed fixture build") };
        Assert.Equal("attention", RepairProgressView.From(failure, goal).Steps[3].State);
        Assert.Contains("Historical", RepairProgressView.From(item, goal with { ObjectiveText = "New work" }).Note);
        Assert.All(RepairProgressView.From(item with { Stage = SelfImprovementStage.Dismissed }, goal).Steps, s => Assert.Equal("stopped", s.State));
        Assert.Equal("unknown", RepairProgressView.From(item).Steps[3].State);
    }

}
