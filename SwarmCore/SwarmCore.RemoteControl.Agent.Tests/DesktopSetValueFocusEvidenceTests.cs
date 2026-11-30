using System.Text.Json.Nodes;

namespace SwarmCore.RemoteControl.Agent.Tests;

public sealed class DesktopSetValueFocusEvidenceTests
{
    [Theory]
    [InlineData(FailureCategories.Unsupported)]
    [InlineData(FailureCategories.Permission)]
    public async Task Focus_failure_after_pattern_and_click_retains_uncertain_dispatch(string category)
    {
        var desktop = new ShopDesktop { IgnoreSetValue = true, FocusReadException = new DesktopAutomationException("Fixture focus unavailable.", category) };
        desktop.AddWindow(400, "editor", "Fixture", foreground: true);
        desktop.Add(400, "edit", "Draft", "old");
        var session = new RemoteControlSession(desktop, new RemoteControlSessionOptions { CaptureDirectory = AppContext.BaseDirectory });
        var tools = new DesktopControlTools(session);

        var result = await tools.ActAsync(new(Control: "Draft", Action: "set", Window: "400", Value: "replacement"));

        Assert.False(result.Ok);
        Assert.Equal(category, result.FailureCategory);
        Assert.True(result.Dispatched);
        Assert.True(result.OutcomeUncertain);
        Assert.False(result.NoPhysicalAction);
        Assert.Empty(desktop.Typed);
        Assert.Single(desktop.Clicks);
        Assert.Contains("value-pattern", result.Data!["completedStages"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Contains("target-click", result.Data["completedStages"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Fact]
    public async Task Unavailable_identity_before_any_native_stage_proves_only_this_invocation_did_not_dispatch()
    {
        var desktop = new ShopDesktop();
        desktop.AddWindow(400, "editor", "Fixture", foreground: true);
        desktop.Add(400, "edit", "Draft", "old");
        desktop.Trees[400][0] = desktop.Trees[400][0] with { SupportedActions = [], InstanceId = null };
        var result = await new DesktopControlTools(new RemoteControlSession(desktop,
            new RemoteControlSessionOptions { CaptureDirectory = AppContext.BaseDirectory }))
            .ActAsync(new(Control: "Draft", Action: "set", Window: "400", Value: "replacement"));
        Assert.False(result.Ok);
        Assert.Equal(FailureCategories.OsRefused, result.FailureCategory);
        Assert.NotNull(result.Data!["dispatched"]);
        Assert.False(result.Dispatched);
        Assert.False(result.OutcomeUncertain);
        Assert.True(result.NoPhysicalAction);
        Assert.Empty(desktop.Actions);
        Assert.Empty(desktop.Clicks);
        Assert.Empty(desktop.Typed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Saved_current_result_explicit_stage_evidence_overrides_category_guess(bool dispatched)
    {
        var reply = new JsonObject
        {
            ["ok"] = false, ["text"] = "Fixture failure", ["failureCategory"] = FailureCategories.Unsupported,
            ["data"] = new JsonObject { ["dispatched"] = dispatched, ["attemptedStages"] = new JsonArray("target-click") },
        };
        var result = DesktopControlTools.ResultFromReply(DesktopControlTools.ActTool, new(), reply);
        Assert.Equal(dispatched, result.Dispatched);
        Assert.Equal(dispatched, result.OutcomeUncertain);
    }

    [Fact]
    public void Old_results_without_explicit_stage_evidence_keep_their_existing_interpretation()
    {
        var reply = new JsonObject { ["ok"] = false, ["text"] = "Old result", ["failureCategory"] = FailureCategories.Unsupported };
        Assert.False(DesktopControlTools.ResultFromReply(DesktopControlTools.ActTool, new(), reply).Dispatched);
    }
}
