using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.Computer;
using SwarmCore.Coding.Computer;

namespace SwarmCore.Coding.Tests;

public sealed class MacComputerSessionTests
{
    internal sealed class Native : IMacDesktopDriver
    {
        public MacDesktopWindow Window { get; set; } = new("42", "Synthetic editor", 7, 123, -800, 20, 640, 480);
        public bool Focused { get; set; } = true;
        public bool Changed { get; set; }
        public int Inputs { get; private set; }
        public Action? AfterInput { get; set; }
        public Exception? InputFailure { get; set; }
        public Exception? CurrentFailure { get; set; }
        public bool CaptureFailure { get; set; }
        public Task<IReadOnlyList<MacDesktopWindow>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<MacDesktopWindow>>([Window]);
        public Task ActivateAsync(MacDesktopWindow w, CancellationToken ct) { Focused = true; return Task.CompletedTask; }
        public Task<byte[]> CaptureAsync(MacDesktopWindow w, CancellationToken ct) => CaptureFailure ? throw new IOException("synthetic capture failure") : Task.FromResult(new byte[] { 1, 2, 3 });
        public Task<bool> IsCurrentAsync(MacDesktopWindow w, bool focus, CancellationToken ct) => CurrentFailure is { } error ? throw error : Task.FromResult(!Changed && (!focus || Focused) && w == Window);
        public Task ExecuteAsync(MacDesktopWindow w, ComputerAction a, CancellationToken ct)
        { Inputs++; AfterInput?.Invoke(); ct.ThrowIfCancellationRequested(); if (InputFailure is { } error) throw error; return Task.CompletedTask; }
    }
    private static MacComputerSession Session(Native native, bool enabled = true) => new(Options.Create(new CodingComputerOptions { Enabled = enabled }), native);
    private static ComputerActionBatch Batch(ComputerObservation o, params ComputerAction[] actions) => new(o.SessionId, o.SurfaceId, o.ObservationId, actions);

    [Fact]
    public async Task Disabled_tools_never_touch_the_native_driver()
    {
        var native = new Native();
        await Assert.ThrowsAsync<ComputerOperationException>(() => Session(native, false).ObserveAsync("42"));
        Assert.Equal(0, native.Inputs);
    }

    [Fact]
    public async Task Observation_has_window_identity_dimensions_and_untrusted_pixels()
    {
        var native = new Native(); var session = Session(native);
        Assert.Equal("42", Assert.Single(await session.ListAsync()).Id);
        var o = await session.ObserveAsync("42");
        Assert.Equal((640, 480, 1d), (o.Width, o.Height, o.DeviceScaleFactor));
        Assert.Equal("untrusted-desktop-evidence", o.Trust);
        Assert.Equal("AQID", o.PngBase64);
        await Assert.ThrowsAsync<ComputerOperationException>(() => session.ObserveAsync("other"));
    }

    [Fact]
    public async Task Whole_batch_validates_before_input_and_consumes_its_observation()
    {
        var native = new Native(); var session = Session(native); var o = await session.ObserveAsync("42");
        var result = await session.ExecuteBatchAsync(Batch(o, new ComputerAction("type") { Text = "safe" }, new ComputerAction("click") { X = 640, Y = 0 }));
        Assert.False(result.Succeeded); Assert.False(result.OutcomeUncertain); Assert.True(result.NoPhysicalAction); Assert.Equal(0, native.Inputs);
        Assert.False((await session.ExecuteBatchAsync(Batch(o, new ComputerAction("type") { Text = "retry" }))).Succeeded);
    }

    [Fact]
    public async Task Foreign_and_stale_observations_cannot_send_input()
    {
        var native = new Native(); var session = Session(native); var o = await session.ObserveAsync("42");
        Assert.False((await session.ExecuteBatchAsync(Batch(o with { SessionId = "foreign" }, new ComputerAction("screenshot")))).Succeeded);
        var fresh = await session.ObserveAsync("42");
        Assert.False((await session.ExecuteBatchAsync(Batch(o, new ComputerAction("screenshot")))).Succeeded);
        Assert.True((await session.ExecuteBatchAsync(Batch(fresh, new ComputerAction("screenshot")))).Succeeded);
    }

    [Theory]
    [InlineData("focus")]
    [InlineData("bounds")]
    [InlineData("process")]
    public async Task Changed_target_refuses_input(string change)
    {
        var native = new Native(); var session = Session(native); var o = await session.ObserveAsync("42");
        if (change == "focus") native.Focused = false;
        else if (change == "bounds") native.Window = native.Window with { X = 30 };
        else native.Window = native.Window with { ProcessStartTicks = 999 };
        var result = await session.ExecuteBatchAsync(Batch(o, new ComputerAction("keypress") { Keys = ["CMD", "A"] }));
        Assert.False(result.Succeeded); Assert.False(result.OutcomeUncertain); Assert.True(result.NoPhysicalAction); Assert.Equal(0, native.Inputs);
    }

    [Fact]
    public async Task Focus_loss_between_actions_reports_completed_input_and_is_never_replayed()
    {
        var native = new Native(); var session = Session(native); var o = await session.ObserveAsync("42");
        native.AfterInput = () => native.Focused = false;
        var result = await session.ExecuteBatchAsync(Batch(o, new ComputerAction("type") { Text = "first" }, new ComputerAction("type") { Text = "second" }));
        // Action 1 had returned before the guard refused action 2: nothing was in flight, so the envelope is certain about
        // exactly one completed input and claims neither success nor zero dispatch.
        Assert.False(result.Succeeded); Assert.False(result.OutcomeUncertain); Assert.False(result.NoPhysicalAction); Assert.Equal(1, result.CompletedActions);
        Assert.Equal("window-focus-or-bounds-changed; observe again", result.Error);
        Assert.False((await session.ExecuteBatchAsync(Batch(o, new ComputerAction("screenshot")))).Succeeded);
        Assert.Equal(1, native.Inputs);
    }

    [Fact]
    public async Task Driver_refusal_before_any_input_is_certain_and_claims_no_physical_action()
    {
        var native = new Native(); var session = Session(native); var o = await session.ObserveAsync("42");
        const string refusal = "Another window covers the input location; observe again.";
        native.InputFailure = new ComputerInputRefusedException(refusal);
        var result = await session.ExecuteBatchAsync(Batch(o, new ComputerAction("click") { X = 120, Y = 80 }));
        Assert.False(result.Succeeded); Assert.Equal(0, result.CompletedActions);
        Assert.False(result.OutcomeUncertain); Assert.True(result.NoPhysicalAction); Assert.Equal(refusal, result.Error);
        Assert.Equal("desktop", result.Mode); Assert.Equal(o.ObservationId, result.BeforeObservationId);
        Assert.Null(result.PartialAction);
        // The driver was entered once and asserted it posted nothing; the observation is consumed all the same.
        Assert.Equal(1, native.Inputs);
        Assert.False((await session.ExecuteBatchAsync(Batch(o, new ComputerAction("screenshot")))).Succeeded);
    }

    [Fact]
    public async Task Driver_interruption_part_way_through_an_action_reports_its_exact_progress_and_is_certain()
    {
        var native = new Native(); var session = Session(native); var o = await session.ObserveAsync("42");
        // The live parked shape: a 121-character type whose per-rune guard failed after 57 characters had been posted. The
        // driver knows the exact count, so the envelope carries it instead of an uncertain outcome.
        const string guard = "Window focus or bounds changed; observe again.";
        var progress = new ComputerActionProgress("type", 57, 121, "characters");
        native.InputFailure = new ComputerInputInterruptedException(guard, progress);
        var result = await session.ExecuteBatchAsync(Batch(o, new ComputerAction("type") { Text = new string('x', 121) }));
        Assert.False(result.Succeeded); Assert.Equal(0, result.CompletedActions);
        Assert.False(result.OutcomeUncertain); Assert.False(result.NoPhysicalAction);
        Assert.Equal(new ComputerActionProgress("type", 57, 121, "characters"), result.PartialAction);
        Assert.Equal(guard, result.Error); Assert.Equal("desktop", result.Mode); Assert.Equal(o.ObservationId, result.BeforeObservationId);
        Assert.Null(result.Observation);
        // Input was sent, so the observation is consumed and the same action is never admitted again from it.
        Assert.Equal(1, native.Inputs);
        Assert.False((await session.ExecuteBatchAsync(Batch(o, new ComputerAction("screenshot")))).Succeeded);
    }

    [Fact]
    public async Task Driver_interruption_after_a_completed_action_keeps_the_completed_count_and_the_partial_progress()
    {
        var native = new Native(); var session = Session(native); var o = await session.ObserveAsync("42");
        const string guard = "Another window covers the input location; observe again.";
        native.AfterInput = () => { if (native.Inputs > 1) native.InputFailure = new ComputerInputInterruptedException(guard, new("click", 1, 3, "events")); };
        var result = await session.ExecuteBatchAsync(Batch(o, new ComputerAction("type") { Text = "first" }, new ComputerAction("click") { X = 120, Y = 80 }));
        // The type completed; the click's pointer move was posted and the hit guard before its press failed.
        Assert.False(result.Succeeded); Assert.Equal(1, result.CompletedActions);
        Assert.False(result.OutcomeUncertain); Assert.False(result.NoPhysicalAction);
        Assert.Equal(new ComputerActionProgress("click", 1, 3, "events"), result.PartialAction);
        Assert.Equal(guard, result.Error);
        Assert.Equal(2, native.Inputs);
    }

    [Fact]
    public async Task Driver_interruption_serializes_its_partial_action_and_other_failures_omit_it()
    {
        var native = new Native(); var session = Session(native); var o = await session.ObserveAsync("42");
        native.InputFailure = new ComputerInputInterruptedException("guard", new("keypress", 1, 2, "keys"));
        var interrupted = await session.ExecuteBatchAsync(Batch(o, new ComputerAction("keypress") { Keys = ["CMD", "A"] }));
        var options = SwarmCore.Agent.ToolUseEngine.ToolUseAgentEngine.CreateToolJsonOptions();
        var text = System.Text.Json.JsonSerializer.Serialize(interrupted, options);
        var envelope = System.Text.Json.Nodes.JsonNode.Parse(text)!.AsObject();
        // The bridge text carries exactly the known members plus PartialAction; NoPhysicalAction stays out of it.
        Assert.Equal(["Succeeded", "CompletedActions", "Error", "Mode", "BeforeObservationId", "OutcomeUncertain", "PartialAction"],
            envelope.Select(member => member.Key).ToArray());
        Assert.Equal("""{"Type":"keypress","Posted":1,"Total":2,"Unit":"keys"}""", envelope["PartialAction"]!.ToJsonString());
        Assert.Equal(new ComputerActionProgress("keypress", 1, 2, "keys"),
            System.Text.Json.JsonSerializer.Deserialize<ComputerActionResult>(text, options)!.PartialAction);
        // A plain throw serializes without the member, exactly as a null BeforeObservationId would be omitted.
        var fresh = await session.ObserveAsync("42");
        native.InputFailure = new ComputerOperationException("plain");
        var plain = await session.ExecuteBatchAsync(Batch(fresh, new ComputerAction("keypress") { Keys = ["CMD", "A"] }));
        Assert.True(plain.OutcomeUncertain); Assert.Null(plain.PartialAction);
        Assert.DoesNotContain("PartialAction", System.Text.Json.JsonSerializer.Serialize(plain, options));
    }

    [Fact]
    public async Task Driver_refusal_after_a_completed_input_action_is_certain_but_never_claims_zero_dispatch()
    {
        var native = new Native(); var session = Session(native); var o = await session.ObserveAsync("42");
        const string refusal = "Window focus or bounds changed; observe again.";
        native.AfterInput = () => { if (native.Inputs > 1) native.InputFailure = new ComputerInputRefusedException(refusal); };
        var result = await session.ExecuteBatchAsync(Batch(o, new ComputerAction("type") { Text = "first" }, new ComputerAction("click") { X = 120, Y = 80 }));
        Assert.False(result.Succeeded); Assert.Equal(1, result.CompletedActions);
        Assert.False(result.OutcomeUncertain); Assert.False(result.NoPhysicalAction); Assert.Equal(refusal, result.Error);
        Assert.Null(result.PartialAction);
        Assert.Equal(2, native.Inputs);
    }

    [Fact]
    public async Task Driver_refusal_after_a_wait_and_screenshot_prefix_counts_the_prefix_and_claims_no_physical_action()
    {
        var native = new Native(); var session = Session(native); var o = await session.ObserveAsync("42");
        const string refusal = "Another window covers the input location; observe again.";
        native.AfterInput = () => { if (native.Inputs > 2) native.InputFailure = new ComputerInputRefusedException(refusal); };
        var result = await session.ExecuteBatchAsync(Batch(o, new ComputerAction("wait") { WaitMilliseconds = 1 }, new ComputerAction("screenshot"), new ComputerAction("click") { X = 120, Y = 80 }));
        // wait and screenshot send no input, so the refused click leaves the batch with no physical effect at all.
        Assert.False(result.Succeeded); Assert.Equal(2, result.CompletedActions);
        Assert.False(result.OutcomeUncertain); Assert.True(result.NoPhysicalAction); Assert.Equal(refusal, result.Error);
        Assert.Equal(3, native.Inputs);
    }

    [Fact]
    public async Task Plain_driver_throw_after_a_completed_input_action_is_uncertain_and_keeps_the_completed_count()
    {
        var native = new Native(); var session = Session(native); var o = await session.ObserveAsync("42");
        const string guard = "synthetic hit guard after pointer move";
        native.AfterInput = () => { if (native.Inputs > 1) native.InputFailure = new ComputerOperationException(guard); };
        var result = await session.ExecuteBatchAsync(Batch(o, new ComputerAction("type") { Text = "first" }, new ComputerAction("click") { X = 120, Y = 80 }));
        // The driver did not assert that it posted nothing for action 2, so that action stays uncertain; action 1 still counts.
        Assert.False(result.Succeeded); Assert.Equal(1, result.CompletedActions);
        Assert.True(result.OutcomeUncertain); Assert.False(result.NoPhysicalAction); Assert.Equal(guard, result.Error);
        Assert.Null(result.PartialAction);
        Assert.Equal(2, native.Inputs);
    }

    [Fact]
    public async Task Cancellation_consumes_the_observation()
    {
        var native = new Native(); var session = Session(native); var o = await session.ObserveAsync("42");
        using var cancel = new CancellationTokenSource();
        native.AfterInput = cancel.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.ExecuteBatchAsync(Batch(o, new ComputerAction("keypress") { Keys = ["CMD", "A"] }), cancel.Token));
        Assert.False((await session.ExecuteBatchAsync(Batch(o, new ComputerAction("screenshot")))).Succeeded);
    }

    [Fact]
    public async Task Success_refreshes_pixels_and_invalidates_the_old_observation()
    {
        var native = new Native(); var session = Session(native); var o = await session.ObserveAsync("42");
        var result = await session.ExecuteBatchAsync(Batch(o, new ComputerAction("keypress") { Keys = ["CMD", "A"] }, new ComputerAction("type") { Text = "emoji 😀" }));
        Assert.True(result.Succeeded); Assert.Equal(2, result.CompletedActions);
        Assert.NotEqual(o.ObservationId, result.Observation!.ObservationId);
        Assert.False((await session.ExecuteBatchAsync(Batch(o, new ComputerAction("screenshot")))).Succeeded);
    }

    [Fact]
    public void Mac_shortcuts_and_geometry_validate_before_dispatch()
    {
        MacComputerSession.ValidateAction(new ComputerAction("keypress") { Keys = ["COMMAND", "SHIFT", "A"] }, 100, 100);
        MacComputerSession.ValidateAction(new ComputerAction("click") { X = 99, Y = 99 }, 100, 100);
        Assert.Throws<ArgumentException>(() => MacComputerSession.ValidateAction(new ComputerAction("keypress") { Keys = ["UNSUPPORTED"] }, 100, 100));
        Assert.Throws<ArgumentException>(() => MacComputerSession.ValidateAction(new ComputerAction("keypress"), 100, 100));
        Assert.Throws<ArgumentException>(() => MacComputerSession.ValidateAction(new ComputerAction("click") { X = double.NaN, Y = 0 }, 100, 100));
    }
    [Theory]
    [InlineData("driver-hit-guard")]
    [InlineData("capture-after-input")]
    [InlineData("current-check-exception")]
    [InlineData("wait-then-focus-guard")]
    public async Task Driver_entry_partial_input_capture_and_unknown_exceptions_never_claim_zero_dispatch(string scenario)
    {
        var native = new Native(); var session = Session(native); var observation = await session.ObserveAsync("42");
        if (scenario == "driver-hit-guard") native.InputFailure = new ComputerOperationException("synthetic hit guard after pointer move");
        if (scenario == "capture-after-input") native.CaptureFailure = true;
        if (scenario == "current-check-exception") native.CurrentFailure = new IOException("synthetic unknown driver check failure");
        if (scenario == "wait-then-focus-guard") native.AfterInput = () => native.Focused = false;
        var actions = scenario == "wait-then-focus-guard"
            ? new ComputerAction[] { new("wait"), new("keypress") { Keys = ["RETURN"] } }
            : [new ComputerAction("keypress") { Keys = ["RETURN"] }];
        var result = await session.ExecuteBatchAsync(Batch(observation, actions));
        Assert.False(result.Succeeded); Assert.False(result.NoPhysicalAction);
        Assert.Equal(scenario == "current-check-exception" ? 0 : 1, native.Inputs);
        // The keypress completed before the capture failed; the wait completed before the guard refused the keypress.
        Assert.Equal(scenario is "driver-hit-guard" or "current-check-exception" ? 0 : 1, result.CompletedActions);
        // Only a plain driver throw while an input action is in flight is uncertain (the driver may have posted events). A
        // check that fails before the driver call, a guard after a wait, and a capture failure after the action returned are
        // all certain about what completed.
        Assert.Equal(scenario == "driver-hit-guard", result.OutcomeUncertain);
        // Failure consumed the observation; it cannot admit the same action again.
        native.CurrentFailure = null;
        Assert.True((await session.ExecuteBatchAsync(Batch(observation, new ComputerAction("screenshot")))).NoPhysicalAction);
    }

    [Fact]
    public async Task Pure_unavailable_guards_prove_zero_dispatch_but_cancellation_stays_an_exception()
    {
        var batch = new ComputerActionBatch("missing", "missing", "missing", [new("screenshot")]);
        Assert.True((await Session(new Native(), false).ExecuteBatchAsync(batch)).NoPhysicalAction);
        var noDriver = new MacComputerSession(Options.Create(new CodingComputerOptions { Enabled = true }));
        Assert.True((await noDriver.ExecuteBatchAsync(batch)).NoPhysicalAction);
        var windows = new WindowsComputerSession(Options.Create(new CodingComputerOptions { Enabled = false }));
        Assert.True((await windows.ExecuteBatchAsync(batch)).NoPhysicalAction);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => noDriver.ExecuteBatchAsync(batch, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => windows.ExecuteBatchAsync(batch, cancelled.Token));
        if (!OperatingSystem.IsWindows())
        {
            var unavailableWindows = new WindowsComputerSession(Options.Create(new CodingComputerOptions { Enabled = true }));
            Assert.True((await unavailableWindows.ExecuteBatchAsync(batch)).NoPhysicalAction);
        }
    }

}
