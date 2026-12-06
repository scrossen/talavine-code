using Bunit;
using SwarmCode.App.Tests.Components;

namespace SwarmCode.App.Tests;

public sealed class SessionWelcomeTests : BunitContext
{
    [Fact]
    public async Task Goal_example_fills_a_draft_without_starting_work()
    {
        var drafts = new List<string>();
        var component = Render<SessionWelcome>(parameters => parameters
            .Add(p => p.HasProject, true)
            .Add(p => p.OnChoose, (string draft) => drafts.Add(draft)));

        Assert.Contains("Pause, resume, or cancel", component.Markup);
        var button = component.FindAll("button").Single(b => b.QuerySelector("code")?.TextContent == "/goal objective");
        await button.ClickAsync(new());

        Assert.Equal(["/goal "], drafts);
    }

    [Fact]
    public async Task Empty_no_project_welcome_exposes_open_and_new_project_actions()
    {
        var opened = 0;
        var component = Render<SessionWelcome>(parameters => parameters
            .Add(p => p.HasProject, false)
            .Add(p => p.OnOpenProject, () => { opened++; }));

        var openButton = component.FindAll("button").Single(b => b.TextContent.Trim() == "Open project…");
        await openButton.ClickAsync(new());
        Assert.Equal(1, opened);

        var newProjectLink = component.FindAll("a").Single(a => a.TextContent.Trim() == "New project…");
        Assert.Equal("/new-project", newProjectLink.GetAttribute("href"));

        component.Render(parameters => parameters
            .Add(p => p.HasProject, true)
            .Add(p => p.OnOpenProject, () => { opened++; }));
        Assert.Empty(component.FindAll(".sess-hello__actions"));
    }
}
