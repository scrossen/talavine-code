using System.Diagnostics;

namespace SwarmCore.RemoteControl.Tests;

public sealed class NativeDesktopReadOwnerTests
{
    private static void Retired(NativeDesktopReadOwner owner) => Assert.True(
        SpinWait.SpinUntil(() => !owner.Status.Pending, TimeSpan.FromSeconds(3)), "Original read/retirement did not finish.");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedOriginalReadIsRetainedAndLateResultCannotAuthorizeInput(bool failLate)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var native = new TestDesktop { WindowRead = () => { entered.Set(); release.Wait(); if (failLate) throw new IOException("private native error"); return TestDesktop.Window; } };
        var creations = 0;
        using var owner = new NativeDesktopReadOwner(() => { Interlocked.Increment(ref creations); return native; }, TimeSpan.FromMilliseconds(80));
        var lease = owner.CreateLease();
        try
        {
            var read = Task.Run(() => Assert.Throws<DesktopAutomationException>(() => lease.GetWindow(1)));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            var error = await read.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(FailureCategories.Timeout, error.Category);
            var id = owner.Status.OperationId;
            Assert.NotNull(id);
            Assert.True(owner.Status.Pending);
            for (var i = 0; i < 20; i++)
            {
                var replacement = owner.CreateLease();
                Assert.Throws<DesktopAutomationException>(() => replacement.PressKeys("enter"));
                ((IDisposable)replacement).Dispose();
                Assert.Equal(id, owner.Status.OperationId);
            }
            Assert.Equal(1, creations);
            Assert.Equal(0, native.Inputs);
            Assert.Equal(0, native.Disposals);
        }
        finally { release.Set(); }
        Retired(owner);
        Assert.Equal(1, native.Disposals);
        Assert.True(owner.Status.NeedsFreshObservation);
        Assert.Equal(failLate ? "late-failure" : "late-completion", owner.Status.TerminalKind);
        Assert.DoesNotContain("private", owner.Status.ToString());
        Assert.Throws<DesktopAutomationException>(() => lease.TypeText("no"));
    }

    [Fact]
    public async Task ExpiredQueuedReadNeverCreatesOrCallsNativeAdapter()
    {
        using var queued = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var created = 0;
        using var owner = new NativeDesktopReadOwner(() => { Interlocked.Increment(ref created); return new TestDesktop(); });
        owner.BeforeReadStart = () => { queued.Set(); release.Wait(); };
        var lease = owner.CreateLease();
        var read = Task.Run(() =>
        {
            using var scope = ((INativeDesktopReadScope)lease).BeginReadScope(TimeSpan.FromSeconds(2), cancellation.Token);
            Assert.Throws<OperationCanceledException>(() => lease.GetWindow(1));
        });
        try
        {
            Assert.True(queued.Wait(TimeSpan.FromSeconds(2)));
            cancellation.Cancel();
            await read.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, created);
            Assert.True(owner.Status.Pending);
        }
        finally { release.Set(); }
        Retired(owner);
        Assert.Equal(0, created);
        Assert.Equal("expired-before-start", owner.Status.TerminalKind);
    }

    [Fact]
    public void CancellationBeforeAdmissionCreatesNoWork()
    {
        var created = 0;
        using var owner = new NativeDesktopReadOwner(() => { created++; return new TestDesktop(); });
        var lease = owner.CreateLease();
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        using var scope = ((INativeDesktopReadScope)lease).BeginReadScope(TimeSpan.FromSeconds(1), cancellation.Token);
        Assert.Throws<OperationCanceledException>(() => lease.GetWindow(1));
        Assert.False(owner.Status.Pending);
        Assert.Equal(0, created);
    }

    [Fact]
    public async Task DisposalReturnsWhileReadAndItsOriginalCleanupRemainOwned()
    {
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        using var cleanup = new ManualResetEventSlim(); using var finishCleanup = new ManualResetEventSlim();
        var native = new TestDesktop { WindowRead = () => { entered.Set(); release.Wait(); return TestDesktop.Window; },
            OnDispose = () => { cleanup.Set(); finishCleanup.Wait(); } };
        var owner = new NativeDesktopReadOwner(() => native, TimeSpan.FromSeconds(5));
        var lease = owner.CreateLease();
        var read = Task.Run(() => Assert.ThrowsAny<Exception>(() => lease.GetWindow(1)));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            var watch = Stopwatch.StartNew(); owner.Dispose(); ((IDisposable)lease).Dispose();
            Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(500));
            await read.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(owner.Completion.IsCompleted);
            Assert.Equal(0, native.Disposals);
            release.Set();
            Assert.True(cleanup.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(owner.Status.Pending);
            Assert.False(owner.Completion.IsCompleted);
            Assert.Equal(native.ReadThread, native.DisposeThread);
        }
        finally { release.Set(); finishCleanup.Set(); owner.Dispose(); }
        await owner.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, native.Disposals);
        owner.Dispose();
    }

    [Fact]
    public async Task FailedRetirementRetainsQuarantineAndDisposeIsRepeatable()
    {
        using var release = new ManualResetEventSlim();
        var native = new TestDesktop { WindowRead = () => { release.Wait(); return TestDesktop.Window; }, OnDispose = () => throw new IOException("cleanup secret") };
        var owner = new NativeDesktopReadOwner(() => native, TimeSpan.FromMilliseconds(50));
        var lease = owner.CreateLease();
        var read = Task.Run(() => Assert.Throws<DesktopAutomationException>(() => lease.GetWindow(1)));
        await read.WaitAsync(TimeSpan.FromSeconds(2)); release.Set();
        Assert.True(SpinWait.SpinUntil(() => owner.Status.TerminalKind == "retirement-failed", 2000));
        owner.Dispose(); owner.Dispose();
        Assert.True(owner.Status.Pending);
        Assert.False(owner.Completion.IsCompleted);
        Assert.Throws<ObjectDisposedException>(() => lease.PressKeys("enter"));
        Assert.DoesNotContain("secret", owner.Status.ToString());
    }

    [Fact]
    public async Task NewInnerCannotReuseInstanceIdentityAndOnlyExplicitDeliveredObservationRearms()
    {
        using var release = new ManualResetEventSlim();
        var first = new TestDesktop(); var second = new TestDesktop();
        var created = 0;
        using var owner = new NativeDesktopReadOwner(() => ++created == 1 ? first : second, TimeSpan.FromMilliseconds(60));
        var lease = owner.CreateLease();
        var old = lease.GetControls(1, new())[0];
        first.WindowRead = () => { release.Wait(); return TestDesktop.Window; };
        await Task.Run(() => Assert.Throws<DesktopAutomationException>(() => lease.GetWindow(1))).WaitAsync(TimeSpan.FromSeconds(2));
        release.Set(); Retired(owner);
        var automatic = lease.GetControls(1, new())[0];
        Assert.NotEqual(old.InstanceId, automatic.InstanceId); // Both inner adapters deliberately reuse native:1.
        Assert.Throws<DesktopAutomationException>(() => lease.PerformActionOnInstance(1, "edit", automatic.InstanceId!, ControlAction.SetValue, "no"));
        using (var observation = ((INativeDesktopReadScope)lease).BeginReadScope(TimeSpan.FromSeconds(1), observation: true))
        {
            lease.GetControls(1, new());
            ((INativeDesktopReadScope)lease).CompleteObservation();
        }
        Assert.Throws<DesktopAutomationException>(() => lease.PerformActionOnInstance(1, "edit", old.InstanceId!, ControlAction.SetValue, "no"));
        Assert.True(lease.PerformActionOnInstance(1, "edit", automatic.InstanceId!, ControlAction.SetValue, "yes").Succeeded);
        Assert.Equal(1, second.Inputs);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("dispose")]
    [InlineData("deadline")]
    public async Task ObservationCommitCannotRearmAfterItsLeaseOrScopeExpires(string expiry)
    {
        using var release = new ManualResetEventSlim();
        var first = new TestDesktop { WindowRead = () => { release.Wait(); return TestDesktop.Window; } };
        var second = new TestDesktop(); var created = 0;
        using var owner = new NativeDesktopReadOwner(() => ++created == 1 ? first : second, TimeSpan.FromMilliseconds(60));
        var lease = owner.CreateLease();
        try
        {
            await Task.Run(() => Assert.Throws<DesktopAutomationException>(() => lease.GetWindow(1))).WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally { release.Set(); }
        Retired(owner);
        using var cancellation = new CancellationTokenSource();
        using (var scope = ((INativeDesktopReadScope)lease).BeginReadScope(
            expiry == "deadline" ? TimeSpan.FromMilliseconds(40) : TimeSpan.FromSeconds(2), cancellation.Token, observation: true))
        {
            lease.GetControls(1, new());
            if (expiry == "cancel") cancellation.Cancel();
            else if (expiry == "dispose") ((IDisposable)lease).Dispose();
            else Thread.Sleep(60);
            ((INativeDesktopReadScope)lease).CompleteObservation();
        }
        Assert.True(owner.Status.NeedsFreshObservation);
        var current = owner.CreateLease();
        Assert.Throws<DesktopAutomationException>(() => current.PressKeys("enter"));
        using (var scope = ((INativeDesktopReadScope)current).BeginReadScope(TimeSpan.FromSeconds(1), observation: true))
        {
            current.GetControls(1, new());
            ((INativeDesktopReadScope)current).CompleteObservation();
        }
        Assert.False(owner.Status.NeedsFreshObservation);
        current.PressKeys("enter"); Assert.Equal(1, second.Inputs);
    }

    [Fact]
    public void CancelAfterConsumedReadRefusesNewMutation()
    {
        var native = new TestDesktop();
        using var owner = new NativeDesktopReadOwner(() => native);
        var lease = owner.CreateLease(); using var cancellation = new CancellationTokenSource();
        using var scope = ((INativeDesktopReadScope)lease).BeginReadScope(TimeSpan.FromSeconds(1), cancellation.Token);
        Assert.NotNull(lease.GetWindow(1)); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => lease.PressKeys("enter"));
        Assert.Equal(0, native.Inputs);
    }

    [Fact]
    public void NestedReadScopeCannotHideOuterCancellation()
    {
        using var owner = new NativeDesktopReadOwner(() => new TestDesktop());
        var lease = owner.CreateLease();
        using var outer = new CancellationTokenSource(); using var inner = new CancellationTokenSource();
        using var a = ((INativeDesktopReadScope)lease).BeginReadScope(TimeSpan.FromSeconds(1), outer.Token);
        using var b = ((INativeDesktopReadScope)lease).BeginReadScope(TimeSpan.FromSeconds(1), inner.Token);
        outer.Cancel();
        Assert.Throws<OperationCanceledException>(() => lease.GetWindow(1));
        Assert.False(owner.Status.Pending);
    }

    [Fact]
    public async Task DisposedLeaseExpiresItsOriginalReadWithoutDisposingOuterOwner()
    {
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var native = new TestDesktop { WindowRead = () => { entered.Set(); release.Wait(); return TestDesktop.Window; } };
        using var owner = new NativeDesktopReadOwner(() => native, TimeSpan.FromSeconds(5));
        var lease = owner.CreateLease();
        var read = Task.Run(() => Assert.Throws<OperationCanceledException>(() => lease.GetWindow(1)));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        ((IDisposable)lease).Dispose();
        await read.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(owner.Status.Pending); Assert.Equal(0, native.Disposals);
        var replacement = owner.CreateLease();
        Assert.Throws<DesktopAutomationException>(() => replacement.PressKeys("enter"));
        release.Set(); Retired(owner);
        Assert.Equal(1, native.Disposals); Assert.True(owner.Status.NeedsFreshObservation);
    }

    [Fact]
    public void ReadsAreCopiedAndFocusSnapshotContainsNoEditableValue()
    {
        var native = new TestDesktop();
        using var owner = new NativeDesktopReadOwner(() => native);
        var lease = owner.CreateLease();
        var controls = lease.GetControls(1, new());
        native.Actions.Clear();
        Assert.Single(controls[0].SupportedActions);
        var focused = lease.GetFocusedControl()!;
        Assert.Null(focused.Value); Assert.Empty(focused.Name); Assert.Null(focused.HelpText);
        Assert.DoesNotContain("private", owner.Status.ToString());
    }

    [Fact]
    public async Task LateSetValueReadCannotWriteSessionStateOrProgressAfterReturn()
    {
        using var release = new ManualResetEventSlim();
        var native = new TestDesktop();
        using var owner = new NativeDesktopReadOwner(() => native, TimeSpan.FromSeconds(3));
        var lease = owner.CreateLease(); var session = new RemoteControlSession(lease, new() { CaptureDirectory = Path.GetTempPath() });
        Assert.True(session.Execute("controls in chrome").Succeeded);
        native.BeforeRefresh = () => release.Wait();
        session.SettleTimeout = TimeSpan.FromMilliseconds(60);
        var result = await Task.Run(() => session.Execute("set the Name field in chrome to x")).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(result.Succeeded); var stats = session.LastExecutionStats; var text = result.Text;
        release.Set(); Retired(owner);
        Assert.Equal(stats, session.LastExecutionStats); Assert.Equal(text, result.Text); Assert.Equal(0, native.Inputs);
    }

    [Fact]
    public async Task FailedStaleInspectCannotRearmQuarantineAndSetValueCannotPretendToObserve()
    {
        using var release = new ManualResetEventSlim();
        var first = new TestDesktop(); var second = new TestDesktop(); var count = 0;
        using var owner = new NativeDesktopReadOwner(() => ++count == 1 ? first : second, TimeSpan.FromMilliseconds(80));
        var lease = owner.CreateLease(); var session = new RemoteControlSession(lease, new() { CaptureDirectory = Path.GetTempPath() });
        var listing = Assert.IsType<ControlListing>(session.Execute("controls in chrome").Data);
        var oldAlias = listing.Controls[0].Alias;
        first.WindowRead = () => { release.Wait(); return TestDesktop.Window; };
        await Task.Run(() => Assert.Throws<DesktopAutomationException>(() => lease.GetWindow(1))).WaitAsync(TimeSpan.FromSeconds(2));
        release.Set(); Retired(owner);
        Assert.False(session.Execute("inspect " + oldAlias).Succeeded);
        Assert.True(owner.Status.NeedsFreshObservation);
        Assert.False(session.Execute("set the Name field in chrome to x").Succeeded);
        Assert.True(owner.Status.NeedsFreshObservation); Assert.Equal(0, second.Inputs);
        Assert.True(session.Execute("controls in chrome").Succeeded);
        Assert.False(owner.Status.NeedsFreshObservation);
    }

    [Fact]
    public async Task ReadbackTimeoutPreservesAlreadyAdmittedMutationAndNeverFallsBack()
    {
        using var release = new ManualResetEventSlim();
        var native = new TestDesktop();
        using var owner = new NativeDesktopReadOwner(() => native, TimeSpan.FromSeconds(3));
        var lease = owner.CreateLease(); var session = new RemoteControlSession(lease, new() { CaptureDirectory = Path.GetTempPath() });
        Assert.True(session.Execute("controls in chrome").Succeeded);
        native.BeforeRefresh = () => { if (native.Inputs > 0) release.Wait(); };
        session.SettleTimeout = TimeSpan.FromMilliseconds(80);
        var result = await Task.Run(() => session.Execute("set the Name field in chrome to x")).WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            Assert.False(result.Succeeded);
            var failure = Assert.IsType<CommandFailure>(result.Data);
            Assert.True(failure.Dispatched, result.Text); Assert.NotEmpty(failure.CompletedStages);
            Assert.Equal(1, native.Inputs); Assert.True(owner.Status.Pending);
        }
        finally { release.Set(); }
        Retired(owner); Assert.Equal(1, native.Inputs);
    }

    [Fact]
    public void WrappedProductionSessionPreservesBoundValuePatternHappyPath()
    {
        var native = new TestDesktop();
        using var owner = new NativeDesktopReadOwner(() => native);
        var session = new RemoteControlSession(owner.CreateLease(), new() { CaptureDirectory = Path.GetTempPath() });
        Assert.True(session.Execute("controls in chrome").Succeeded);
        var result = session.Execute("set the Name field in chrome to x");
        Assert.True(result.Succeeded, result.Text);
        var receipt = Assert.IsType<ActionReceipt>(result.Data);
        Assert.Equal("verified", receipt.Outcome); Assert.Equal(1, native.Inputs); Assert.Equal("x", native.CurrentValue);
    }

    private sealed class TestDesktop : IDesktopAutomation, IDisposable
    {
        public static readonly WindowInfo Window = new(1, "Editor", "chrome", 1, new(0, 0, 800, 600), false, true, 1);
        public List<ControlAction> Actions { get; } = [ControlAction.SetValue];
        public Func<WindowInfo?>? WindowRead;
        public Action? OnDispose;
        public Action? BeforeRefresh;
        public string CurrentValue = "private editable value";
        public int Inputs, Disposals, ReadThread, DisposeThread;
        private ControlInfo Control => new("edit", "edit", "Name", null, null, CurrentValue, true, false, true,
            new(10, 10, 120, 30), 1, Actions) { InstanceId = "native:1", HelpText = "private help" };
        public IReadOnlyList<DisplayInfo> GetDisplays() => [];
        public IReadOnlyList<WindowInfo> GetWindows() => [Window];
        public WindowInfo? GetWindow(long handle) { ReadThread = Environment.CurrentManagedThreadId; return WindowRead is null ? Window : WindowRead(); }
        public bool FocusWindow(long handle) { Inputs++; return true; }
        public Screenshot CaptureDisplay(int displayIndex) => new([], 1, 1, new(0, 0, 1, 1), "test");
        public Screenshot CaptureAllDisplays() => CaptureDisplay(1);
        public Screenshot CaptureWindow(long handle) { Inputs++; return CaptureDisplay(1); }
        public Screenshot CaptureRegion(ScreenRect region) => CaptureDisplay(1);
        public IReadOnlyList<ControlInfo> GetControls(long windowHandle, ControlQuery query) => [Control];
        public ControlInfo? RefreshControl(long windowHandle, string runtimeKey) { BeforeRefresh?.Invoke(); return Control; }
        public ControlInfo? GetControlAt(ScreenPoint point) => Control;
        public ControlInfo? GetFocusedControl() => Control;
        public bool IsControlDescendant(long windowHandle, string ancestorRuntimeKey, string descendantRuntimeKey) => false;
        public ControlActionResult PerformAction(long windowHandle, string runtimeKey, ControlAction action, string? value = null)
        { Inputs++; if (action == ControlAction.SetValue) CurrentValue = value ?? ""; return new(true, "test"); }
        public ControlActionResult PerformActionOnInstance(long windowHandle, string runtimeKey, string instanceId, ControlAction action, string? value = null)
        {
            Assert.Equal("native:1", instanceId); return PerformAction(windowHandle, runtimeKey, action, value);
        }
        public TimeSpan? GetUserIdleTime() => null;
        public ScreenPoint GetMousePosition() => new();
        public void MoveMouse(ScreenPoint point) => Inputs++;
        public void Click(ScreenPoint point, MouseButton button = MouseButton.Left, int clicks = 1, string? modifiers = null) => Inputs++;
        public void Drag(ScreenPoint from, ScreenPoint to, MouseButton button = MouseButton.Left) => Inputs++;
        public void Scroll(ScreenPoint point, int deltaX, int deltaY) => Inputs++;
        public void TypeText(string text) => Inputs++;
        public void PressKeys(string chord) => Inputs++;
        public void Dispose() { DisposeThread = Environment.CurrentManagedThreadId; OnDispose?.Invoke(); Interlocked.Increment(ref Disposals); }
    }
}
