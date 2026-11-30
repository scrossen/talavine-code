using Bunit;
using SwarmCode.App.Components.Shared;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Observability;

namespace SwarmCode.App.Tests;

public sealed class ObservabilityUiTests : BunitContext
{
    [Fact]
    public void Map_selects_the_real_agent_and_exposes_saved_detail_without_a_new_turn()
    {
        AgentRecord Agent(string id, string parent) => new() { Id = id, ParentId = parent, RootId = "root", Title = id, Task = "Inspect site", Result = "Saved fixture answer", State = AgentState.Idle };
        var map = TeamMapView.Build([Agent("Builder", "root"), Agent("Reviewer", "Builder")], true);
        string? selected = null;
        var cut = Render<TeamMap>(p => p.Add(x => x.View, map).Add(x => x.SelectedId, "Builder").Add(x => x.Select, id => selected = id));
        Assert.Contains("Saved fixture answer", cut.Markup);
        var buttons = cut.FindAll("button.sc-team-node"); Assert.Equal(2, buttons.Count);
        buttons[1].Click(); Assert.Equal("Reviewer", selected);
        Assert.Single(cut.FindAll("ul[aria-label=\"Agents started by Builder\"] button.sc-team-node"));
        Assert.Contains("turns finished", cut.Markup);
        Assert.NotNull(cut.Find("details summary"));
        Assert.Equal("true", buttons[0].GetAttribute("aria-pressed"));
        Assert.DoesNotContain("Stop agent", cut.Markup);
    }
    [Fact]
    public async Task Old_goal_load_cannot_replace_a_new_goal_or_reappear_after_disposal()
    {
        var one = Guid.NewGuid(); var two = Guid.NewGuid(); var reader = new DelayedReader();
        var cut = Render<GoalProgressPanel>(p => p.Add(x => x.GoalId, one).Add(x => x.Reader, reader));
        await WaitUntil(() => reader.Requests.ContainsKey(one));
        cut.Render(p => p.Add(x => x.GoalId, two).Add(x => x.Reader, reader));
        await WaitUntil(() => reader.Requests.ContainsKey(two));
        reader.Requests[two].SetResult(Data(two, "Second goal"));
        cut.WaitForAssertion(() => Assert.Contains("Second goal", cut.Markup));
        reader.Requests[one].SetResult(Data(one, "Old private goal"));
        await Task.Delay(30);
        Assert.DoesNotContain("Old private goal", cut.Markup);
        cut.Dispose();
    }
    [Fact]
    public void Goal_overview_does_not_present_activity_counts_as_achievement()
    {
        var id = Guid.NewGuid(); var cut = Render<GoalProgressPanel>(p => p.Add(x => x.GoalId, id).Add(x => x.Reader, new ImmediateReader(Data(id, "Grow a fixture"))));
        cut.WaitForAssertion(() => Assert.Contains("Grow a fixture", cut.Markup));
        Assert.Contains("not a completion percentage", cut.Markup);
        Assert.Contains("No recorded outcomes yet", cut.Markup);
        Assert.Contains("not proof that a page was visited", cut.Markup);
    }

    [Fact]
    public void Failed_read_keeps_a_retry_control_and_recovers_in_place()
    {
        var id = Guid.NewGuid(); var reader = new FailOnceReader(Data(id, "Recovered goal"));
        var cut = Render<GoalProgressPanel>(p => p.Add(x => x.GoalId, id).Add(x => x.Reader, reader));
        cut.WaitForAssertion(() => Assert.Contains("could not be loaded", cut.Markup));
        cut.Find("button").Click();
        cut.WaitForAssertion(() => Assert.Contains("Recovered goal", cut.Markup));
    }
    [Fact]
    public void Map_and_inspector_redact_sensitive_urls_in_titles_and_show_route_switches()
    {
        var now = DateTime.UtcNow;
        var agent = new AgentRecord { Id = "a", ParentId = "root", RootId = "root", Title = "Inspect https://example.org/?token=TITLE_SECRET", Task = "Review fixture", State = AgentState.Running,
          RuntimeStatus = new(AgentPresence.Present, AgentActivity.Working, AgentResumability.Live, 0, null, now, "fixture")
          { ModelRoutes = [new("local", "FixtureLocal", "fixture-small", SwarmCore.Coding.Routing.CodingModelLocation.ThisDevice, now), new("remote", "FixtureCloud", "fixture-large", SwarmCore.Coding.Routing.CodingModelLocation.Cloud, now)] } };
        var cut = Render<TeamMap>(p => p.Add(x => x.View, TeamMapView.Build([agent])).Add(x => x.SelectedId, "a").Add(x => x.Titles, new Dictionary<string, string> { ["root"] = "https://example.org/?key=ROOT_SECRET" }));
        Assert.DoesNotContain("TITLE_SECRET", cut.Markup); Assert.DoesNotContain("ROOT_SECRET", cut.Markup);
        Assert.Contains("fixture-small", cut.Markup); Assert.Contains("fixture-large", cut.Markup); Assert.Contains("On this device", cut.Markup); Assert.Contains("Cloud model", cut.Markup);
    }
    private sealed class FailOnceReader(GoalProgressData data) : ICodingGoalProgressReader
    {
        private int count;
        public Task<GoalProgressData?> ReadAsync(Guid id, int r = 0, int a = 0, CancellationToken ct = default)
            => Interlocked.Increment(ref count) == 1 ? Task.FromException<GoalProgressData?>(new IOException("Fixture unavailable")) : Task.FromResult<GoalProgressData?>(data);
    }

    [Fact]
    public void Root_goal_without_child_agents_shows_selected_model_metadata()
    {
        var id = Guid.NewGuid(); var data = Data(id, "Independent task") with { StartingModel = "initial-model", ModelRoutes = [new("local", "Fixture", "actual-small", SwarmCore.Coding.Routing.CodingModelLocation.ThisDevice, DateTime.UtcNow)] };
        var cut = Render<GoalProgressPanel>(p => p.Add(x => x.GoalId, id).Add(x => x.Reader, new ImmediateReader(data)));
        cut.WaitForAssertion(() => Assert.Contains("actual-small", cut.Markup));
        Assert.Contains("initial-model", cut.Markup); Assert.Contains("On this device", cut.Markup);
    }
    private static async Task WaitUntil(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!condition()) await Task.Delay(10, deadline.Token);
    }
    private static GoalProgressData Data(Guid id, string objective) => new(id, "fixture-session", objective, "Paused", 1, [], 0, 0, 0, false, [], 0, 0, 0, false, [], [], null);
    private sealed class ImmediateReader(GoalProgressData data) : ICodingGoalProgressReader
    { public Task<GoalProgressData?> ReadAsync(Guid id, int r = 0, int a = 0, CancellationToken ct = default) => Task.FromResult<GoalProgressData?>(data); }
    private sealed class DelayedReader : ICodingGoalProgressReader
    {
        public readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, TaskCompletionSource<GoalProgressData?>> Requests = new();
        public Task<GoalProgressData?> ReadAsync(Guid id, int r = 0, int a = 0, CancellationToken ct = default)
        { var result = new TaskCompletionSource<GoalProgressData?>(TaskCreationOptions.RunContinuationsAsynchronously); Requests[id] = result; return result.Task; }
    }
}
