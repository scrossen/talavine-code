namespace SwarmCore.RemoteControl.Agent.Tests;

public class DesktopAuthorizationTestTests
{
    private sealed class Host(Probe probe, string? unavailable = null) : IDesktopAuthorizationTestHost
    {
        public int Opens;
        public Task<string?> UnavailableReasonAsync(CancellationToken ct) => Task.FromResult(unavailable);
        public Task<IDesktopAuthorizationProbe> OpenAsync(CancellationToken ct) { Opens++; return Task.FromResult<IDesktopAuthorizationProbe>(probe); }
    }
    private sealed class Probe : IDesktopAuthorizationProbe
    {
        public readonly TaskCompletionSource<AuthorizationProbeCompletion> Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<AuthorizationProbeCompletion> Completion => Finished.Task;
        public AuthorizationPromptObservation Observation { get; set; }
        public bool ConfirmationAttempted => Clicks != 0;
        public bool WaitForConfirmation;
        public bool Visible = true, Delivered = true, Confirmed = true, Accepted = true, Disposed;
        public int Reads, Writes, Clicks;
        public Action? OnWrite;
        public Task<bool> ObservePromptAsync(CancellationToken ct) { Reads++; return Task.FromResult(Visible); }
        public Task<DesktopToolResult> EnterPasswordAsync(CancellationToken ct)
        {
            Writes++; OnWrite?.Invoke();
            return Task.FromResult(new DesktopToolResult(Delivered, "private dispatch receipt") { Dispatched = Delivered });
        }
        public async Task<bool> ConfirmAsync(CancellationToken ct)
        {
            if (WaitForConfirmation)
            {
                Observation = AuthorizationPromptObservation.WaitingForConfirmation;
                await Task.Delay(Timeout.Infinite, ct);
            }
            Clicks++; Finished.TrySetResult(new(Accepted, Accepted ? 0 : 1)); return Confirmed;
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
    [Fact]
    public async Task Pass_requires_observation_delivery_confirmation_and_independent_completion()
    {
        var p = new Probe(); var result = await new DesktopAuthorizationTest(new Host(p)).RunAsync();
        Assert.Equal(AuthorizationTestOutcome.Passed, result.Outcome);
        Assert.True(result.PromptObserved && result.PasswordDispatched && result.ConfirmationAttempted);
        Assert.True(result.AdministratorCheckVerified);
        Assert.Equal(1, p.Reads); Assert.Equal(1, p.Writes); Assert.Equal(1, p.Clicks); Assert.True(p.Disposed);
    }
    [Fact]
    public async Task Cached_success_is_inconclusive_and_never_types()
    {
        var p = new Probe(); p.Finished.SetResult(new(true, 0));
        var result = await new DesktopAuthorizationTest(new Host(p)).RunAsync();
        Assert.Equal(AuthorizationTestOutcome.Inconclusive, result.Outcome); Assert.Equal(0, p.Writes); Assert.Equal(0, p.Clicks); Assert.True(p.Disposed);
        Assert.True(result.AdministratorCheckVerified);
        Assert.False(result.PasswordDispatched || result.ConfirmationAttempted);
    }
    [Fact]
    public async Task Failed_request_before_prompt_is_failure_not_cached_authorization()
    {
        var p = new Probe(); p.Finished.SetResult(new(false, 1, -50));
        var result = await new DesktopAuthorizationTest(new Host(p)).RunAsync();
        Assert.Equal(AuthorizationTestOutcome.Failed, result.Outcome);
        Assert.Equal(0, p.Writes); Assert.Equal(0, p.Clicks); Assert.True(p.Disposed);
        Assert.Equal(1, result.ProcessExitCode); Assert.Equal(-50, result.SystemErrorCode);
        Assert.False(result.AdministratorCheckVerified);
    }
    [Theory]
    [InlineData(-128)]
    [InlineData(-60006)]
    public async Task System_cancel_before_prompt_is_distinct_from_cached_authorization(int error)
    {
        var p = new Probe(); p.Finished.SetResult(new(false, 0, error));
        var result = await new DesktopAuthorizationTest(new Host(p)).RunAsync();
        Assert.Equal(AuthorizationTestOutcome.Cancelled, result.Outcome);
        Assert.Equal(error, result.SystemErrorCode); Assert.Equal(0, p.Writes); Assert.True(p.Disposed);
    }
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task Partial_success_never_passes_or_retries(bool delivered, bool confirmed, bool accepted)
    {
        var p = new Probe { Delivered = delivered, Confirmed = confirmed, Accepted = accepted };
        var result = await new DesktopAuthorizationTest(new Host(p)).RunAsync();
        Assert.Equal(AuthorizationTestOutcome.Failed, result.Outcome); Assert.Equal(1, p.Writes);
        Assert.Equal(delivered ? 1 : 0, p.Clicks); Assert.True(p.Disposed);
    }
    [Fact]
    public async Task Missing_credential_or_permission_does_not_open_prompt()
    {
        var host = new Host(new Probe(), "Configure a credential first.");
        Assert.Equal(AuthorizationTestOutcome.Unavailable, (await new DesktopAuthorizationTest(host).RunAsync()).Outcome);
        Assert.Equal(0, host.Opens);
    }
    [Fact]
    public async Task Cancellation_after_password_does_not_click_and_disposes_prompt()
    {
        using var stop = new CancellationTokenSource(); var p = new Probe { OnWrite = stop.Cancel };
        var result = await new DesktopAuthorizationTest(new Host(p)).RunAsync(ct: stop.Token);
        Assert.Equal(AuthorizationTestOutcome.Cancelled, result.Outcome); Assert.True(result.PasswordDispatched);
        Assert.Equal(0, p.Clicks); Assert.True(p.Disposed);
    }
    [Fact]
    public async Task Timeout_disposes_without_sending_input()
    {
        var p = new Probe { Visible = false, Observation = AuthorizationPromptObservation.MarkerMissing };
        var result = await new DesktopAuthorizationTest(new Host(p), TimeSpan.FromMilliseconds(20)).RunAsync();
        Assert.Equal(AuthorizationTestOutcome.TimedOut, result.Outcome); Assert.Equal(0, p.Writes); Assert.True(p.Disposed);
        Assert.Equal(AuthorizationPromptObservation.MarkerMissing, result.PromptObservation);
    }
    [Fact]
    public async Task Double_click_cannot_start_second_prompt()
    {
        var host = new Host(new Probe { Visible = false }); var test = new DesktopAuthorizationTest(host);
        using var stop = new CancellationTokenSource(); var first = test.RunAsync(ct: stop.Token);
        Assert.Equal(AuthorizationTestOutcome.Busy, (await test.RunAsync()).Outcome);
        stop.Cancel(); await first; Assert.Equal(1, host.Opens);
    }
    [Fact]
    public async Task Waiting_for_disabled_confirmation_does_not_claim_a_click_or_repeat_password()
    {
        var p = new Probe { WaitForConfirmation = true };
        var result = await new DesktopAuthorizationTest(new Host(p), TimeSpan.FromMilliseconds(50)).RunAsync();
        Assert.Equal(AuthorizationTestOutcome.TimedOut, result.Outcome);
        Assert.True(result.PasswordDispatched); Assert.False(result.ConfirmationAttempted);
        Assert.Equal(AuthorizationPromptObservation.WaitingForConfirmation, result.PromptObservation);
        Assert.Equal(1, p.Writes); Assert.Equal(0, p.Clicks); Assert.True(p.Disposed);
    }
    [Fact]
    public async Task Private_exception_text_is_never_returned()
    {
        var p = new Probe { OnWrite = () => throw new Exception("secret-canary") };
        var result = await new DesktopAuthorizationTest(new Host(p)).RunAsync();
        Assert.DoesNotContain("secret-canary", System.Text.Json.JsonSerializer.Serialize(result)); Assert.True(p.Disposed);
    }
}
