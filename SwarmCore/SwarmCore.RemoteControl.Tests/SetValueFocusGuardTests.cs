namespace SwarmCore.RemoteControl.Tests;

public sealed class SetValueFocusGuardTests
{
    private const long Window = 201;
    private const long OtherWindow = 202;
    private readonly FakeDesktopAutomation desktop = new();
    private readonly RemoteControlSession session;
    private DateTimeOffset now = DateTimeOffset.UnixEpoch;

    public SetValueFocusGuardTests()
    {
        desktop.AddWindow(Window, "editor", "Owned fixture", foreground: true, controls:
            FakeDesktopAutomation.Control("target", "edit", "Draft", new ScreenRect(10, 10, 200, 30), "old"));
        desktop.AddWindow(OtherWindow, "other", "Other fixture", controls:
            FakeDesktopAutomation.Control("other", "edit", "Elsewhere", new ScreenRect(400, 10, 200, 30), "unchanged"));
        // This suite never captures or writes files.
        session = new(desktop, new RemoteControlSessionOptions { CaptureDirectory = AppContext.BaseDirectory })
        {
            Now = () => now,
            Sleep = delay => now += delay,
        };
    }

    private CommandResult Set(string value = "new") => session.Execute(new RemoteCommand(CommandKind.SetValue)
    {
        Window = new WindowSelector(Handle: Window), Control = new ControlSelector(NameText: "Draft"), Value = value,
    });

    [Fact]
    public void Nonfocusing_click_never_sends_keyboard_input()
    {
        desktop.ClickTakesFocus = false;
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Empty(desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
        Assert.Single(desktop.Clicks);
        var failure = Assert.IsType<CommandFailure>(result.Data);
        Assert.True(failure.Dispatched);
        Assert.Equal(["window-focus", "pointer-move", "target-click"], failure.CompletedStages);
    }

    [Fact]
    public void Focused_other_control_never_receives_the_replacement()
    {
        desktop.AfterClick = () => desktop.FocusedKey = "other";
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Empty(desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
        Assert.Equal("unchanged", desktop.Get(OtherWindow, "other").Value);
        var failure = Assert.IsType<CommandFailure>(result.Data);
        Assert.True(failure.Dispatched);
        Assert.DoesNotContain("select-all", failure.AttemptedStages);
    }

    [Fact]
    public void Foreground_window_loss_stops_before_select_all()
    {
        desktop.AfterClick = () => desktop.FocusWindow(OtherWindow);
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Empty(desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Focus_loss_after_select_all_stops_before_text_or_delete(bool clear)
    {
        desktop.AfterKeys = _ => desktop.FocusedKey = "other";
        var result = Set(clear ? "" : "new");
        Assert.False(result.Succeeded);
        Assert.Equal(["primary+a"], desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
        Assert.Equal("unchanged", desktop.Get(OtherWindow, "other").Value);
        var failure = Assert.IsType<CommandFailure>(result.Data);
        Assert.True(failure.Dispatched);
        Assert.Contains("select-all", failure.CompletedStages);
        Assert.DoesNotContain("type-text", failure.AttemptedStages);
        Assert.DoesNotContain("delete", failure.AttemptedStages);
    }

    [Fact]
    public void Missing_focused_control_is_bounded_and_never_types()
    {
        desktop.FocusReader = () => null;
        var before = now;
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Empty(desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
        Assert.InRange(now - before, TimeSpan.Zero, TimeSpan.FromMilliseconds(1040));
    }

    [Fact]
    public void Refused_window_focus_never_types()
    {
        desktop.RefuseFocus = true;
        desktop.FocusWindow(OtherWindow);
        desktop.Windows[0] = desktop.Windows[0] with { IsForeground = false };
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Empty(desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
    }

    [Fact]
    public void Exact_focus_keeps_keyboard_fallback_working()
    {
        var result = Set();
        Assert.True(result.Succeeded, result.Text);
        Assert.Equal(["primary+a"], desktop.KeyChords);
        Assert.Equal(["new"], desktop.TypedText);
        Assert.Equal("new", desktop.Get(Window, "target").Value);
    }

    [Fact]
    public void Focus_api_success_without_foreground_readback_never_clicks_or_types()
    {
        desktop.FocusWindow(OtherWindow);
        desktop.ReportFocusWithoutActivation = true;
        var before = now;
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Empty(desktop.Clicks);
        Assert.Empty(desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
        Assert.InRange(now - before, TimeSpan.Zero, TimeSpan.FromMilliseconds(1040));
        Assert.Equal(["window-focus"], Assert.IsType<CommandFailure>(result.Data).CompletedStages);
    }

    [Theory]
    [InlineData("pid")]
    [InlineData("bounds")]
    public void Window_replacement_or_motion_after_click_never_authorizes_keyboard(string change)
    {
        desktop.AfterClick = () => desktop.Windows[0] = change == "pid"
            ? desktop.Windows[0] with { ProcessId = 999 }
            : desktop.Windows[0] with { Bounds = new ScreenRect(20, 20, 800, 600) };
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Empty(desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
        Assert.Single(desktop.Clicks);
    }

    [Theory]
    [InlineData(FailureCategories.Unsupported)]
    [InlineData(FailureCategories.Permission)]
    public void Focus_lookup_failure_preserves_already_attempted_effects(string category)
    {
        desktop.FocusReader = () => throw new DesktopAutomationException("Focus lookup failed.", category);
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Equal(category, result.FailureCategory);
        Assert.Empty(desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
        var failure = Assert.IsType<CommandFailure>(result.Data);
        Assert.True(failure.Dispatched);
        Assert.Single(desktop.Clicks);
        Assert.Contains(failure.Notes, n => n.Contains("DesktopAutomationException", StringComparison.Ordinal));
    }

    [Fact]
    public void Focus_pattern_refusal_does_not_fall_through_to_keyboard()
    {
        desktop.UpdateControl(Window, "target", c => c with { IsOffscreen = true, SupportedActions = [ControlAction.Focus] });
        desktop.NextActionException = new DesktopAutomationException("Focus refused.", FailureCategories.OsRefused);
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Empty(desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
        Assert.Empty(desktop.Clicks);
        var failure = Assert.IsType<CommandFailure>(result.Data);
        Assert.Contains("control-focus", failure.AttemptedStages);
        Assert.DoesNotContain("control-focus", failure.CompletedStages);
    }

    [Fact]
    public void No_click_or_focus_capability_stops_remaining_input()
    {
        desktop.UpdateControl(Window, "target", c => c with { IsOffscreen = true });
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Equal(FailureCategories.Unsupported, result.FailureCategory);
        Assert.Empty(desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
        Assert.True(Assert.IsType<CommandFailure>(result.Data).Dispatched); // window focus was already attempted
    }

    [Fact]
    public void Same_path_label_and_bounds_replacement_does_not_inherit_the_original_binding()
    {
        desktop.AfterClick = () => desktop.UpdateControl(Window, "target", c => c with { InstanceId = "replacement-instance" });
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Empty(desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
        Assert.Equal("old", desktop.Get(Window, "target").Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Listed_name_or_alias_rejects_a_same_path_replacement_before_any_effect(bool alias)
    {
        desktop.UpdateControl(Window, "target", c => c with { SupportedActions = [ControlAction.SetValue] });
        var listing = Assert.IsType<ControlListing>(session.Execute(new RemoteCommand(CommandKind.ListControls)
        { Window = new WindowSelector(Handle: Window) }).Data);
        var originalAlias = listing.Controls.Single().Alias;
        desktop.UpdateControl(Window, "target", c => c with { InstanceId = "replacement-before-request" });
        var result = session.Execute(new RemoteCommand(CommandKind.SetValue)
        {
            Window = new WindowSelector(Handle: Window),
            Control = alias ? new ControlSelector(Alias: originalAlias) : new ControlSelector(NameText: "Draft"), Value = "new",
        });
        Assert.False(result.Succeeded);
        Assert.Equal(FailureCategories.ControlGone, result.FailureCategory);
        Assert.False(Assert.IsType<CommandFailure>(result.Data).Dispatched);
        Assert.Empty(desktop.Actions);
        Assert.Empty(desktop.FocusRequests);
        Assert.Empty(desktop.Clicks);
        Assert.Empty(desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
        var fresh = Assert.IsType<ControlListing>(session.Execute(new RemoteCommand(CommandKind.ListControls)
        { Window = new WindowSelector(Handle: Window) }).Data);
        Assert.NotEqual(originalAlias, fresh.Controls.Single().Alias);
    }

    [Fact]
    public void Replacement_between_resolution_and_first_refresh_cannot_become_the_baseline()
    {
        desktop.UpdateControl(Window, "target", c => c with { SupportedActions = [ControlAction.SetValue] });
        desktop.BeforeRefresh = () =>
        {
            desktop.BeforeRefresh = null;
            desktop.UpdateControl(Window, "target", c => c with { InstanceId = "replacement-at-first-read" });
        };
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Equal(FailureCategories.ControlGone, result.FailureCategory);
        Assert.False(Assert.IsType<CommandFailure>(result.Data).Dispatched);
        Assert.Empty(desktop.Actions);
        Assert.Empty(desktop.FocusRequests);
        Assert.Empty(desktop.Clicks);
        Assert.Empty(desktop.KeyChords);
    }

    [Theory]
    [InlineData(ControlAction.SetValue)]
    [InlineData(ControlAction.Focus)]
    public void Replacement_inside_native_action_lookup_cannot_receive_the_original_action(ControlAction action)
    {
        desktop.UpdateControl(Window, "target", c => c with
        { SupportedActions = [action], IsOffscreen = action == ControlAction.Focus });
        desktop.BeforeBoundAction = () => desktop.UpdateControl(Window, "target", c => c with { InstanceId = "rebound-in-native-lookup" });
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Equal(FailureCategories.ControlGone, result.FailureCategory);
        Assert.Empty(desktop.Actions); // native instance admission rejected before its actual AX action
        Assert.Empty(desktop.Clicks);
        Assert.Empty(desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
        Assert.Equal("old", desktop.Get(Window, "target").Value);
        var failure = Assert.IsType<CommandFailure>(result.Data);
        Assert.True(failure.Dispatched); // this layer attempted the adapter; it does not erase earlier native stages
        var stage = action == ControlAction.SetValue ? "value-pattern" : "control-focus";
        Assert.Contains(stage, failure.AttemptedStages);
        Assert.DoesNotContain(stage, failure.CompletedStages);
    }

    [Theory]
    [InlineData("new")]
    [InlineData("reformatted")]
    public void Replacement_readback_after_AX_never_verifies_the_original_effect_or_replays(string replacementValue)
    {
        desktop.UpdateControl(Window, "target", c => c with { SupportedActions = [ControlAction.SetValue] });
        desktop.AfterBoundAction = () => desktop.UpdateControl(Window, "target", c => c with
        { InstanceId = "replacement-after-AX", Value = replacementValue });
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Equal(FailureCategories.ControlGone, result.FailureCategory);
        Assert.Single(desktop.Actions);
        Assert.Empty(desktop.Clicks);
        Assert.Empty(desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
        var failure = Assert.IsType<CommandFailure>(result.Data);
        Assert.True(failure.Dispatched);
        Assert.Equal(["value-pattern"], failure.CompletedStages);
    }

    [Theory]
    [InlineData("new")]
    [InlineData("reformatted")]
    public void Replacement_readback_after_keyboard_never_verifies_the_original_effect_or_replays(string replacementValue)
    {
        desktop.AfterType = () => desktop.UpdateControl(Window, "target", c => c with
        { InstanceId = "replacement-after-keyboard", Value = replacementValue });
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Equal(FailureCategories.ControlGone, result.FailureCategory);
        Assert.Single(desktop.Clicks);
        Assert.Equal(["primary+a"], desktop.KeyChords);
        Assert.Equal(["new"], desktop.TypedText);
        var failure = Assert.IsType<CommandFailure>(result.Data);
        Assert.True(failure.Dispatched);
        Assert.Contains("type-text", failure.CompletedStages);
        Assert.Equal("type-text", failure.AttemptedStages.Last());
    }

    [Fact]
    public void Unknown_native_instance_identity_refuses_keyboard_fallback()
    {
        desktop.UpdateControl(Window, "target", c => c with { InstanceId = null });
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Empty(desktop.Clicks);
        Assert.Empty(desktop.KeyChords);
        Assert.False(Assert.IsType<CommandFailure>(result.Data).Dispatched);
    }

    [Fact]
    public void Focus_loss_during_the_final_pre_select_all_read_prevents_keys()
    {
        desktop.BeforeFocusRead = () => { if (desktop.FocusReads >= 2) desktop.FocusedKey = "other"; };
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Empty(desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Descendant_focus_requires_native_ancestry_proof(bool proven)
    {
        desktop.UpdateControl(Window, "target", c => c with { ControlType = "combobox" });
        var child = FakeDesktopAutomation.Control("target.child", "edit", "Draft", new ScreenRect(10, 10, 200, 30), "old")
            with { ParentRuntimeKey = "target" };
        desktop.ControlTrees[Window].Add(child);
        desktop.NativeAncestrySupported = proven;
        desktop.AfterType = () => desktop.UpdateControl(Window, "target", c => c with { Value = desktop.Get(Window, "target.child").Value });
        // Bind by the original control alias, not the identically labelled child.
        var listing = Assert.IsType<ControlListing>(session.Execute(new RemoteCommand(CommandKind.ListControls)
        { Window = new WindowSelector(Handle: Window) }).Data);
        var alias = listing.Controls.Single(c => c.Control.RuntimeKey == "target").Alias;
        var result = session.Execute(new RemoteCommand(CommandKind.SetValue)
        {
            Window = new WindowSelector(Handle: Window), Control = new ControlSelector(Alias: alias), Value = "new",
        });
        Assert.Equal(proven, result.Succeeded);
        if (proven)
        {
            Assert.Equal(["primary+a"], desktop.KeyChords);
            Assert.Equal(["new"], desktop.TypedText);
            Assert.Equal("new", desktop.Get(Window, "target.child").Value);
        }
        else { Assert.Empty(desktop.KeyChords); Assert.Empty(desktop.TypedText); }
    }

    [Fact]
    public void Reported_value_pattern_success_and_failed_focus_keep_both_stages()
    {
        desktop.UpdateControl(Window, "target", c => c with { SupportedActions = [ControlAction.SetValue] });
        desktop.SetValueIgnored.Add("target");
        desktop.ClickTakesFocus = false;
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Empty(desktop.TypedText);
        var failure = Assert.IsType<CommandFailure>(result.Data);
        Assert.True(failure.Dispatched);
        Assert.Contains("value-pattern", failure.CompletedStages);
        Assert.Contains("target-click", failure.CompletedStages);
        Assert.Contains(failure.Notes, n => n.Contains("reported success without the expected readback", StringComparison.Ordinal));
        Assert.DoesNotContain(failure.Notes, n => n.Contains("old", StringComparison.Ordinal) || n.Contains("new", StringComparison.Ordinal));
    }

    [Fact]
    public void Focus_read_timeout_keeps_original_failure_and_does_not_type()
    {
        desktop.FocusReader = () => throw new TimeoutException("Original focus timeout.");
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Contains("Original focus timeout", result.Text);
        Assert.Empty(desktop.KeyChords);
        Assert.Contains(Assert.IsType<CommandFailure>(result.Data).Notes, n => n.Contains("TimeoutException", StringComparison.Ordinal));
    }

    [Fact]
    public void A_focus_read_returning_after_the_deadline_cannot_authorize_keyboard_input()
    {
        desktop.BeforeFocusRead = () => now += TimeSpan.FromSeconds(2);
        var result = Set();
        Assert.False(result.Succeeded);
        Assert.Empty(desktop.KeyChords);
        Assert.Empty(desktop.TypedText);
        Assert.Contains(Assert.IsType<CommandFailure>(result.Data).Notes, n => n.Contains("deadline", StringComparison.Ordinal));
    }
}
