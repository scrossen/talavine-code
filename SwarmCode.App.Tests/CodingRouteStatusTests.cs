using Bunit;
using SwarmCode.App.Components.Shared;
using SwarmCode.Hosting;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Routing;
using SwarmCore.Agent.Runtime;
using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class CodingRouteStatusTests
{
    [Fact]
    public void Route_switch_receipts_keep_the_actual_route_separate_from_the_requested_route()
    {
        using var context = new BunitContext();
        var actual = new AgentModelRoute("working", "FixtureProvider", "working-model", CodingModelLocation.Cloud, DateTime.UtcNow);
        var snapshot = new CodingRouteStatusSnapshot(null, null, new(CodingRefusalFallbackState.Off, "Handoff is off."),
            actual, true, [actual], true, null)
        {
            DisplayNames = [new("working", "FixtureProvider", "Team models"), new("next", "OtherProvider", "My test server")],
        };
        var request = new RouteSwitchReceipt("turn", "request", "next", "OtherProvider", "target-model", RouteSwitchStatus.Queued);
        var view = context.Render<CodingRouteStatus>(p => p.Add(c => c.Status, snapshot)
            .Add(c => c.LatestRouteSwitchTurnId, request.TurnId).Add(c => c.RouteSwitches, new[] { request }));

        Assert.Contains("Abliterated fallback · Off", view.Find("summary").TextContent);
        Assert.Contains("Selected route · Team models / working-model", view.Find("summary").TextContent);
        Assert.Contains("Switch queued", view.Find("summary").TextContent);
        Assert.Contains("Switch queued · My test server / target-model", view.Find(".sess-route-status__body").TextContent);
        Assert.Contains(view.FindAll("code"), entry => entry.TextContent == "OtherProvider / target-model");
        view.Render(p => p.Add(c => c.RouteSwitches, new[] { request with { Status = RouteSwitchStatus.Applying } }));
        Assert.Contains("Switching", view.Find("summary").TextContent);
        view.Render(p => p.Add(c => c.RouteSwitches, new[] { request with { Status = RouteSwitchStatus.Held, Reason = "That route is unavailable." } }));
        Assert.Contains("Switch held", view.Find("summary").TextContent);
        Assert.Contains("That route is unavailable.", view.Find(".sess-route-status__body").TextContent);
        Assert.Contains("Selected route · Team models / working-model", view.Find("summary").TextContent);

        var confirmed = actual with { Lane = request.LaneName, Provider = request.Provider, Model = request.Model };
        view.Render(p => p.Add(c => c.Status, snapshot with { SelectedRoute = confirmed })
            .Add(c => c.RouteSwitches, new[] { request with { Status = RouteSwitchStatus.Applied } }));
        Assert.Contains("Switch confirmed", view.Find("summary").TextContent);
        Assert.Contains("Selected route · My test server / target-model", view.Find("summary").TextContent);

        view.Render(p => p.Add(c => c.Status, snapshot).Add(c => c.LatestRouteSwitchTurnId, "new-run-with-no-switches"));
        Assert.DoesNotContain("Switch confirmed", view.Find("summary").TextContent);
        Assert.DoesNotContain(view.FindAll(".sess-route-status__body > p"), paragraph => paragraph.TextContent.Contains("target-model"));
        Assert.Contains("Switch confirmed · OtherProvider / target-model", view.Find("ol[aria-label='Switch history']").TextContent);
    }

    [Fact]
    public void Composer_shows_start_selected_and_reported_routes_with_inventory_evidence()
    {
        using var context = new BunitContext();
        var timestamp = new DateTimeOffset(2026, 11, 22, 12, 00, 00, TimeSpan.Zero);
        var starting = new CodingLane("api", "FixtureProvider", "default");
        var local = new CodingLane("local", "Ollama", "local-model") { ModelLocation = CodingModelLocation.ThisDevice };
        var fallback = new CodingRefusalFallback(CodingRefusalFallbackState.Configured,
            "Ollama advertises tool support. Coding readiness is unverified.", local, "artifact-id",
            "Your classification for this installed artifact.", timestamp, new("earlier", "FixtureProvider", "earlier-model"));
        var first = new AgentModelRoute(starting.Name, starting.Provider, "chosen", CodingModelLocation.Unknown, timestamp.UtcDateTime);
        var selected = new AgentModelRoute(local.Name, local.Provider, local.Model, local.ModelLocation, timestamp.UtcDateTime.AddSeconds(2));
        var reported = first with { Provider = "UnmappedProvider", Model = "resolved-primary", Origin = "Provider-reported usage" };
        var status = new CodingRouteStatusSnapshot(starting, "chosen", fallback, selected, true, [first, selected], true, null, reported)
        {
            DisplayNames = [new(starting.Name, starting.Provider, "Primary service"), new(local.Name, local.Provider, "Local server")],
        };
        var modelPickerOpens = 0;

        var view = context.Render<CodingRouteStatus>(p => p.Add(c => c.Status, status)
            .Add(c => c.ManualStart, true).Add(c => c.OnChooseModel, () => { modelPickerOpens++; }));

        var summary = view.Find(".sess-route-status > summary").TextContent;
        var body = view.Find(".sess-route-status__body").TextContent;
        Assert.Contains("Abliterated fallback · Local server / local-model", summary);
        Assert.Contains("Selected route · Local server / local-model", summary);
        Assert.Contains("Starts with your choice · Primary service / chosen", body);
        Assert.Contains("Last provider-reported model · UnmappedProvider / resolved-primary", body);
        Assert.Contains("Coding readiness is unverified.", body);
        Assert.Contains("Configured order starts with · Primary service / earlier-model", body);
        Assert.Contains(view.FindAll("code"), entry => entry.TextContent == "FixtureProvider / chosen");
        Assert.Contains("This device", body);
        Assert.Contains("artifact-id", body);
        Assert.Contains("Reported cost · Unknown", body);
        Assert.Equal(2, view.FindAll("ol li").Count);
        Assert.Equal(2, view.FindAll("a[href^='/settings?open=']").Count);
        view.Find("button").Click();
        Assert.Equal(1, modelPickerOpens);

        view.Render(p => p.Add(c => c.Status, status with { IsRunning = false, ReportedCostUsd = 0.00001m }));
        Assert.Contains("Last selected route · Local server / local-model", view.Find(".sess-route-status > summary").TextContent);
        Assert.Contains("0.00001 USD", view.Find(".sess-route-status__body").TextContent);
        view.Render(p => p.Add(c => c.Status, status with { IsRunning = false, SelectedRoute = selected with { Provider = null }, ReportedRoute = null }));
        Assert.Contains("Saved route · local-model", view.Find(".sess-route-status > summary").TextContent);
        Assert.DoesNotContain("Provider-reported model", view.Find(".sess-route-status__body").TextContent, StringComparison.OrdinalIgnoreCase);

        view.Render(p => p.Add(c => c.Status, status with
        {
            DisplayNames = [.. status.DisplayNames, new(starting.Name, starting.Provider, "Conflicting service")],
        }));
        Assert.Contains("Starts with your choice · FixtureProvider / chosen", view.Find(".sess-route-status__body").TextContent);
        Assert.Contains("Selected route · Local server / local-model", view.Find(".sess-route-status > summary").TextContent);
    }

    [Theory]
    [InlineData(CodingRefusalFallbackState.Off, "Off")]
    [InlineData(CodingRefusalFallbackState.NotPreferred, "Preference off")]
    [InlineData(CodingRefusalFallbackState.NotConfigured, "Not configured")]
    [InlineData(CodingRefusalFallbackState.Unavailable, "Unavailable")]
    [InlineData(CodingRefusalFallbackState.Unchecked, "Not checked")]
    public void Composer_distinguishes_nonconfigured_states_while_route_selection_is_pending(
        CodingRefusalFallbackState state, string label)
    {
        using var context = new BunitContext();
        var status = new CodingRouteStatusSnapshot(null, null, new(state, "Fixture settings state."),
            null, true, [], false, null);
        var view = context.Render<CodingRouteStatus>(p => p.Add(c => c.Status, status));
        Assert.Contains($"Abliterated fallback · {label}", view.Find(".sess-route-status > summary").TextContent);
        Assert.Contains("Route selection pending.", view.Find(".sess-route-status__body").TextContent);
        Assert.DoesNotContain("Reported cost", view.Markup);
        Assert.Empty(view.FindAll("time, code"));
    }

    [Fact]
    public async Task Local_inference_choice_saves_for_this_task_and_is_locked_while_running_or_inherited()
    {
        await using var scratch = TestTempDirectory.Create("route-local-inference");
        using var context = new BunitContext();
        var catalog = new WorkspaceSessionCatalog(new SwarmCodeDataPaths(scratch.Combine("profile")));
        var session = await catalog.CreateAsync(scratch.Path);
        var startingLane = new CodingLane("subscription", "CodexNative", "fixture");
        var status = new CodingRouteStatusSnapshot(startingLane, "fixture", new(CodingRefusalFallbackState.Off, "Handoff is off."),
            null, true, [], false, null);
        var view = context.Render<CodingRouteStatus>(p => p.Add(c => c.Status, status)
            .Add(c => c.TaskSession, session).Add(c => c.SessionCatalog, catalog));

        Assert.True(view.Find("input[type=checkbox]").HasAttribute("disabled"));
        Assert.Contains("this task and its delegated tasks", view.Find("#local-inference-hint").TextContent);
        Assert.DoesNotContain("private-network inference server", view.Find("#local-inference-hint").TextContent);
        Assert.Contains("A local CLI can still use a cloud model.", view.Find("#local-inference-hint").TextContent);
        view.Render(p => p.Add(c => c.Status, status with { IsRunning = false }).Add(c => c.ComparisonInProgress, true));
        Assert.True(view.Find("input[type=checkbox]").HasAttribute("disabled"));
        Assert.Contains("Change this setting after the model comparison finishes.", view.Markup);
        view.Render(p => p.Add(c => c.ComparisonInProgress, false));
        await view.Find("input[type=checkbox]").ChangeAsync(true);
        view.WaitForAssertion(() => Assert.Contains("Local inference only · On", view.Find("summary").TextContent));
        Assert.True((await catalog.GetAsync(session.Id))!.LocalInferenceOnly);
        Assert.Contains("Abliterated fallback · Off", view.Find("summary").TextContent);
        Assert.Contains("Starting model · CodexNative / fixture", view.Find(".sess-route-status__body").TextContent);
        Assert.Contains("private-network inference server", view.Find("#local-inference-hint").TextContent);

        var child = await catalog.CreateAsync(scratch.Path, parentSessionId: session.Id);
        view.Render(p => p.Add(c => c.TaskSession, child));
        Assert.True(view.Find("input[type=checkbox]").HasAttribute("checked"));
        Assert.True(view.Find("input[type=checkbox]").HasAttribute("disabled"));
        Assert.Contains("Inherited from the parent task.", view.Markup);
    }

    [Fact]
    public async Task Conflicting_local_inference_edit_reloads_the_saved_choice_and_revision()
    {
        await using var scratch = TestTempDirectory.Create("route-local-conflict");
        using var context = new BunitContext();
        var paths = new SwarmCodeDataPaths(scratch.Combine("profile"));
        var catalog = new WorkspaceSessionCatalog(paths);
        var otherWindow = new WorkspaceSessionCatalog(paths);
        var session = await catalog.CreateAsync(scratch.Path);
        var status = new CodingRouteStatusSnapshot(null, null, new(CodingRefusalFallbackState.Off, "Handoff is off."),
            null, false, [], false, null);
        var view = context.Render<CodingRouteStatus>(p => p.Add(c => c.Status, status)
            .Add(c => c.TaskSession, session).Add(c => c.SessionCatalog, catalog));

        await otherWindow.SetLocalInferenceOnlyAsync(session.Id, true, session.DestinationRevision);
        await otherWindow.SetLocalInferenceOnlyAsync(session.Id, false, session.DestinationRevision + 1);
        await view.Find("input[type=checkbox]").ChangeAsync(true);
        view.WaitForAssertion(() => Assert.Contains("changed in another window", view.Find("[role=alert]").TextContent));
        Assert.False(view.Find("input[type=checkbox]").HasAttribute("checked"));
        Assert.Equal(session.DestinationRevision + 2, (await catalog.GetAsync(session.Id))!.DestinationRevision);

        await view.Find("input[type=checkbox]").ChangeAsync(true);
        view.WaitForAssertion(() => Assert.Contains("Local inference only · On", view.Find("summary").TextContent));
        Assert.True((await catalog.GetAsync(session.Id))!.LocalInferenceOnly);
        Assert.Empty(view.FindAll("[role=alert]"));

        var newSession = await catalog.CreateAsync(scratch.Path);
        view.Render(p => p.Add(c => c.TaskSession, newSession));
        Assert.False(view.Find("input[type=checkbox]").HasAttribute("checked"));
    }
}
