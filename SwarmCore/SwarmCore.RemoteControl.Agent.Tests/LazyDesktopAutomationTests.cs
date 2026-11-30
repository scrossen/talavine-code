using Microsoft.Extensions.DependencyInjection;
using SwarmCore.RemoteControl.Platform;

namespace SwarmCore.RemoteControl.Agent.Tests;

/// <summary>The production lazy adapter and desktop-tool composition, with no OS adapter or physical input.</summary>
public sealed class LazyDesktopAutomationTests : IDisposable
{
    private readonly List<NativeDesktopReadOwner> _owners = [];
    private IDesktopAutomation Create(Func<string?>? unavailableReason = null, Func<IDesktopAutomation>? create = null)
    {
        var owner = new NativeDesktopReadOwner(create!);
        _owners.Add(owner);
        return DesktopAutomationFactory.CreateLazy(unavailableReason, readOwner: owner);
    }
    public void Dispose() { foreach (var owner in _owners) owner.Dispose(); }

    private static ServiceProvider Compose(IDesktopAutomation adapter)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDesktopAutomation>(_ => adapter);
        services.AddDesktopControl(_ => AppContext.BaseDirectory);
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(ControlAction.SetValue, "exact Unicode draft — preserved", true)]
    [InlineData(ControlAction.SetValue, "", false)]
    [InlineData(ControlAction.Focus, null, true)]
    public void Bound_action_forwards_exact_arguments_and_same_result_without_unbound_substitution(ControlAction action, string? value, bool succeeded)
    {
        var inner = new InstanceDesktop(); var creates = 0;
        var lazy = Create(create: () => { creates++; return inner; });
        using var services = Compose(lazy);
        var adapter = services.GetRequiredService<IDesktopAutomation>();
        Assert.Same(lazy, adapter); Assert.Equal(0, creates);
        var expected = inner.Result = new(succeeded, "synthetic-bound-result", "exact message", inner.Control);

        var observed = Assert.Single(adapter.GetControls(400, new()));
        var result = adapter.PerformActionOnInstance(400, observed.RuntimeKey, observed.InstanceId!, action, value);

        Assert.Same(expected, result); Assert.Equal(1, creates);
        Assert.Equal((400L, inner.Control.RuntimeKey, inner.Control.InstanceId!, action, value), Assert.Single(inner.BoundCalls));
        Assert.Equal(0, inner.UnboundCalls);
    }

    [Fact]
    public void Observed_identity_is_forwarded_unchanged_and_replacement_refusal_is_not_rebound_or_retried()
    {
        var inner = new InstanceDesktop();
        using var services = Compose(Create(create: () => inner));
        var adapter = services.GetRequiredService<IDesktopAutomation>();
        var observed = Assert.Single(adapter.GetControls(400, new()));
        var nativeInstance = inner.Control.InstanceId;
        inner.ReplaceInstance();

        var error = Assert.Throws<DesktopAutomationException>(() => adapter.PerformActionOnInstance(400,
            observed.RuntimeKey, observed.InstanceId!, ControlAction.SetValue, "new value"));

        Assert.Same(inner.StaleRefusal, error); Assert.Equal(FailureCategories.ControlGone, error.Category);
        Assert.Equal(nativeInstance, Assert.Single(inner.BoundCalls).Instance);
        Assert.NotEqual(nativeInstance, observed.InstanceId);
        Assert.Equal("old", inner.Control.Value); Assert.Equal(0, inner.UnboundCalls);
    }

    [Theory]
    [InlineData(FailureCategories.Unsupported)]
    [InlineData(FailureCategories.Permission)]
    [InlineData(FailureCategories.AppBusy)]
    public void Adapter_exception_reaches_caller_unchanged_without_fallback(string category)
    {
        var inner = new InstanceDesktop { Failure = new DesktopAutomationException("Exact adapter refusal", category) };
        using var services = Compose(Create(create: () => inner));
        var adapter = services.GetRequiredService<IDesktopAutomation>();
        var observed = Assert.Single(adapter.GetControls(400, new()));
        var error = Assert.Throws<DesktopAutomationException>(() => adapter
            .PerformActionOnInstance(400, observed.RuntimeKey, observed.InstanceId!, ControlAction.SetValue, "value"));
        Assert.Same(inner.Failure, error); Assert.Single(inner.BoundCalls); Assert.Equal(0, inner.UnboundCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Descendant_check_forwards_exact_window_and_keys_and_preserves_both_results(bool expected)
    {
        var inner = new InstanceDesktop { Descendant = expected };
        using var services = Compose(Create(create: () => inner));
        var result = services.GetRequiredService<IDesktopAutomation>().IsControlDescendant(400, "opaque-ancestor", "opaque-child");
        Assert.Equal(expected, result);
        Assert.Equal((400L, "opaque-ancestor", "opaque-child"), Assert.Single(inner.DescendantCalls));
        Assert.Equal(0, inner.UnboundCalls);
    }

    [Fact]
    public void Descendant_exception_is_not_converted_into_a_geometry_guess()
    {
        var inner = new InstanceDesktop { Failure = new DesktopAutomationException("Ancestry unavailable", FailureCategories.ControlGone) };
        using var services = Compose(Create(create: () => inner));
        Assert.Same(inner.Failure, Assert.Throws<DesktopAutomationException>(() => services.GetRequiredService<IDesktopAutomation>()
            .IsControlDescendant(400, "ancestor", "child")));
        Assert.Single(inner.DescendantCalls);
    }

    [Fact]
    public void Legacy_adapter_defaults_still_fail_closed_through_the_wrapper()
    {
        var inner = new LegacyDesktop();
        using var services = Compose(Create(create: () => inner));
        var adapter = services.GetRequiredService<IDesktopAutomation>();
        var observed = Assert.Single(adapter.GetControls(400, new()));
        var error = Assert.Throws<DesktopAutomationException>(() => adapter.PerformActionOnInstance(400,
            observed.RuntimeKey, observed.InstanceId!, ControlAction.SetValue, "value"));
        Assert.Equal(FailureCategories.Unsupported, error.Category);
        Assert.Equal("This adapter cannot admit an action against an observed native control instance.", error.Message);
        Assert.False(adapter.IsControlDescendant(400, "ancestor", "child"));
        Assert.Equal(0, inner.UnboundCalls); Assert.Equal("old", inner.Control.Value);
    }

    [Fact]
    public void New_forwarded_operations_preserve_lazy_gate_and_leave_retirement_with_the_outer_owner()
    {
        var inner = new InstanceDesktop { Descendant = true }; var creates = 0; string? blocked = "Computer access is disabled";
        var lazy = Create(() => blocked, () => { creates++; return inner; });
        Assert.Equal(FailureCategories.Permission, Assert.Throws<DesktopAutomationException>(() => lazy.IsControlDescendant(400, "a", "b")).Category);
        Assert.Equal(0, creates); blocked = null;
        Assert.True(lazy.IsControlDescendant(400, "a", "b"));
        var observed = Assert.Single(lazy.GetControls(400, new()));
        lazy.PerformActionOnInstance(400, observed.RuntimeKey, observed.InstanceId!, ControlAction.Focus);
        Assert.Equal(1, creates);
        var disposable = Assert.IsAssignableFrom<IDisposable>(lazy); disposable.Dispose(); disposable.Dispose();
        Assert.Equal(0, inner.Disposals); // A provider lease cannot retire the externally owned adapter.
        _owners.Single().Dispose();
        Assert.True(SpinWait.SpinUntil(() => inner.Disposals == 1, TimeSpan.FromSeconds(2)));
        Assert.Throws<ObjectDisposedException>(() => lazy.IsControlDescendant(400, "a", "b"));
        Assert.Throws<ObjectDisposedException>(() => lazy.PerformActionOnInstance(400, inner.Control.RuntimeKey, inner.Control.InstanceId!, ControlAction.Focus));
        Assert.Equal(1, creates); Assert.Equal(0, inner.UnboundCalls);
    }

    [Fact]
    public void Disposing_uncreated_wrapper_never_initializes_adapter_for_a_later_bound_action()
    {
        var creates = 0;
        var lazy = Create(create: () => { creates++; return new InstanceDesktop(); });
        ((IDisposable)lazy).Dispose();
        Assert.Throws<ObjectDisposedException>(() => lazy.PerformActionOnInstance(400, "key", "instance", ControlAction.Focus));
        Assert.Equal(0, creates);
    }

    [Fact]
    public async Task Production_tool_composition_reaches_bound_adapter_and_verifies_value_readback()
    {
        var inner = new InstanceDesktop();
        using var services = Compose(Create(create: () => inner));
        var result = await services.GetRequiredService<DesktopControlTools>()
            .ActAsync(new(Control: "Draft", Action: "set", Window: "400", Value: "synthetic new draft"));
        Assert.True(result.Ok, result.Text); Assert.True(result.Dispatched); Assert.False(result.OutcomeUncertain);
        Assert.Equal("verified", result.Outcome); Assert.Equal("synthetic new draft", inner.Control.Value);
        Assert.Equal(inner.Control.InstanceId, Assert.Single(inner.BoundCalls).Instance); Assert.Equal(0, inner.UnboundCalls);
    }

    [Fact]
    public async Task Production_tool_keeps_attempted_stage_uncertain_when_bound_adapter_rejects_replaced_control()
    {
        var inner = new InstanceDesktop { ReplaceAtAdmission = true };
        using var services = Compose(Create(create: () => inner));
        var result = await services.GetRequiredService<DesktopControlTools>()
            .ActAsync(new(Control: "Draft", Action: "set", Window: "400", Value: "synthetic replacement"));
        Assert.False(result.Ok); Assert.Equal(FailureCategories.ControlGone, result.FailureCategory);
        Assert.True(result.Dispatched); Assert.True(result.OutcomeUncertain); Assert.False(result.NoPhysicalAction);
        Assert.Equal(new[] { "value-pattern" }, result.Data!["attemptedStages"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Empty(result.Data["completedStages"]!.AsArray());
        Assert.Single(inner.BoundCalls); Assert.Equal(0, inner.UnboundCalls); Assert.Equal("old", inner.Control.Value);
    }

    // Deliberately implements only the original interface members so new default denials remain real.
    private class LegacyDesktop : IDesktopAutomation, IDisposable
    {
        protected readonly ShopDesktop Desktop = new();
        public LegacyDesktop() { Desktop.AddWindow(400, "synthetic-editor", "Fixture", foreground: true); Desktop.Add(400, "edit", "Draft", "old"); }
        public ControlInfo Control => Desktop.Find(400, "Draft")!;
        public int UnboundCalls, Disposals;
        public void Dispose() => Disposals++;
        public IReadOnlyList<DisplayInfo> GetDisplays() => Desktop.GetDisplays();
        public IReadOnlyList<WindowInfo> GetWindows() => Desktop.GetWindows();
        public WindowInfo? GetWindow(long handle) => Desktop.GetWindow(handle);
        public IReadOnlyList<ControlInfo> GetControls(long handle, ControlQuery query) => Desktop.GetControls(handle, query);
        public ControlInfo? RefreshControl(long handle, string key) => Desktop.RefreshControl(handle, key);
        public ControlInfo? GetControlAt(ScreenPoint point) => Desktop.GetControlAt(point);
        public ControlInfo? GetFocusedControl() => Desktop.GetFocusedControl();
        public TimeSpan? GetUserIdleTime() => TimeSpan.FromMinutes(1);
        public ScreenPoint GetMousePosition() => new(0, 0);
        public ControlActionResult PerformAction(long handle, string key, ControlAction action, string? value = null)
        { UnboundCalls++; throw new InvalidOperationException("Unbound action must not substitute for bound admission."); }
        public bool FocusWindow(long handle) => throw new InvalidOperationException("Unexpected physical fallback");
        public Screenshot CaptureDisplay(int index) => throw new InvalidOperationException("No capture in this fixture");
        public Screenshot CaptureAllDisplays() => throw new InvalidOperationException("No capture in this fixture");
        public Screenshot CaptureWindow(long handle) => throw new InvalidOperationException("No capture in this fixture");
        public Screenshot CaptureRegion(ScreenRect region) => throw new InvalidOperationException("No capture in this fixture");
        public void MoveMouse(ScreenPoint point) => throw new InvalidOperationException("Unexpected physical fallback");
        public void Click(ScreenPoint point, MouseButton button = MouseButton.Left, int clicks = 1, string? modifiers = null) => throw new InvalidOperationException("Unexpected physical fallback");
        public void Drag(ScreenPoint from, ScreenPoint to, MouseButton button = MouseButton.Left) => throw new InvalidOperationException("Unexpected physical fallback");
        public void Scroll(ScreenPoint point, int dx, int dy) => throw new InvalidOperationException("Unexpected physical fallback");
        public void TypeText(string text) => throw new InvalidOperationException("Unexpected physical fallback");
        public void PressKeys(string chord) => throw new InvalidOperationException("Unexpected physical fallback");
    }

    // Reimplements the interface so these concrete capabilities override its default denials.
    private sealed class InstanceDesktop : LegacyDesktop, IDesktopAutomation
    {
        public readonly List<(long Window, string Key, string Instance, ControlAction Action, string? Value)> BoundCalls = [];
        public readonly List<(long Window, string Ancestor, string Descendant)> DescendantCalls = [];
        public readonly DesktopAutomationException StaleRefusal = new("Synthetic native instance changed at admission", FailureCategories.ControlGone);
        public ControlActionResult? Result;
        public DesktopAutomationException? Failure;
        public bool Descendant, ReplaceAtAdmission;
        public void ReplaceInstance() => Desktop.Trees[400][0] = Control with { InstanceId = Guid.NewGuid().ToString("N") };
        public ControlActionResult PerformActionOnInstance(long window, string key, string instance, ControlAction action, string? value = null)
        {
            BoundCalls.Add((window, key, instance, action, value));
            if (Failure is not null) throw Failure;
            if (ReplaceAtAdmission) ReplaceInstance();
            if (window != 400 || key != Control.RuntimeKey || instance != Control.InstanceId) throw StaleRefusal;
            if (Result is not null) return Result;
            if (action == ControlAction.SetValue) Desktop.SetValue(window, "Draft", value);
            return new(true, "synthetic-bound-pattern");
        }
        public bool IsControlDescendant(long window, string ancestor, string descendant)
        {
            DescendantCalls.Add((window, ancestor, descendant));
            if (Failure is not null) throw Failure;
            return Descendant;
        }
    }
}
