using Bunit;
using Microsoft.Extensions.DependencyInjection;
using SwarmCode.App.Components.Shared;
using SwarmCore.RemoteControl.Agent;

namespace SwarmCode.App.Tests;

public class AuthorizationTestPanelTests : BunitContext
{
    private sealed class Test : IDesktopAuthorizationTest
    {
        public int Runs;
        public CancellationToken Token;
        public readonly TaskCompletionSource<AuthorizationTestResult> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<AuthorizationTestResult> RunAsync(IProgress<AuthorizationTestStage>? progress = null, CancellationToken ct = default)
        {
            Runs++; Token = ct; progress?.Report(AuthorizationTestStage.WaitingForPrompt);
            return Result.Task.WaitAsync(ct);
        }
    }
    [Fact]
    public void Unsupported_host_has_no_test_button() => Assert.Empty(Render<AuthorizationTestPanel>().FindAll("button"));

    [Fact]
    public async Task Explicit_click_starts_once_disables_button_and_shows_verified_result()
    {
        var test = new Test(); Services.AddSingleton<IDesktopAuthorizationTest>(test);
        var view = Render<AuthorizationTestPanel>();
        Assert.Equal(0, test.Runs);
        var click = view.Find("button").ClickAsync(new());
        view.WaitForAssertion(() => { Assert.Equal(1, test.Runs); Assert.True(view.Find("button").HasAttribute("disabled")); });
        test.Result.SetResult(new(AuthorizationTestOutcome.Passed, "Verified test result.", true, true, true, AdministratorCheckVerified: true));
        await click;
        view.WaitForAssertion(() => Assert.Contains("Passed:", view.Markup));
        Assert.Contains("Administrator check verified: Yes", view.Markup);
        Assert.False(view.Find("button").HasAttribute("disabled"));
    }
    [Fact]
    public async Task Cancel_reaches_running_test_without_starting_another()
    {
        var test = new Test(); Services.AddSingleton<IDesktopAuthorizationTest>(test);
        var view = Render<AuthorizationTestPanel>();
        var click = view.Find("button").ClickAsync(new());
        view.WaitForAssertion(() => Assert.Equal(1, test.Runs));
        view.FindAll("button").Single(x => x.TextContent == "Cancel test").Click();
        await click;
        Assert.True(test.Token.IsCancellationRequested); Assert.Equal(1, test.Runs);
        Assert.DoesNotContain("Administrator check verified: Yes", view.Markup);
    }
    [Fact]
    public async Task Cached_authorization_is_not_shown_as_a_pass()
    {
        var test = new Test(); test.Result.SetResult(new(AuthorizationTestOutcome.Inconclusive, "The check succeeded without an observed prompt.", AdministratorCheckVerified: true));
        Services.AddSingleton<IDesktopAuthorizationTest>(test);
        var view = Render<AuthorizationTestPanel>(); await view.Find("button").ClickAsync(new());
        Assert.Contains("Inconclusive:", view.Markup); Assert.Contains("Administrator check verified: Yes", view.Markup);
        Assert.Contains("Password input issued: No", view.Markup);
        Assert.Contains("Confirmation step attempted: No", view.Markup);
    }
    [Fact]
    public async Task Request_failure_shows_numeric_diagnostics_without_claiming_cached_success()
    {
        var test = new Test(); test.Result.SetResult(new(AuthorizationTestOutcome.Failed,
            "Authorization request failed.", ProcessExitCode: 1, SystemErrorCode: -50));
        Services.AddSingleton<IDesktopAuthorizationTest>(test);
        var view = Render<AuthorizationTestPanel>(); await view.Find("button").ClickAsync(new());
        Assert.Contains("Failed:", view.Markup); Assert.Contains("Request exit code: 1", view.Markup);
        Assert.Contains("macOS error code: -50", view.Markup);
        Assert.DoesNotContain("Inconclusive:", view.Markup);
    }

    [Theory]
    [InlineData(AuthorizationPromptObservation.NoWindow, "No authorization window was exposed")]
    [InlineData(AuthorizationPromptObservation.ControlReadFailed, "reading its controls failed")]
    [InlineData(AuthorizationPromptObservation.NoControls, "exposed no accessible controls")]
    [InlineData(AuthorizationPromptObservation.MarkerMissing, "accessible text did not identify this test")]
    [InlineData(AuthorizationPromptObservation.Ambiguous, "More than one window")]
    [InlineData(AuthorizationPromptObservation.PasswordUnavailable, "writable password field was unavailable")]
    [InlineData(AuthorizationPromptObservation.ConfirmationUnavailable, "native confirmation button was unavailable")]
    [InlineData(AuthorizationPromptObservation.WaitingForConfirmation, "become enabled after password entry")]
    public async Task Timeout_explains_the_last_observed_detection_stage(AuthorizationPromptObservation stage, string expected)
    {
        var test = new Test(); test.Result.SetResult(new(AuthorizationTestOutcome.TimedOut, "Test timed out.", PromptObservation: stage));
        Services.AddSingleton<IDesktopAuthorizationTest>(test);
        var view = Render<AuthorizationTestPanel>(); await view.Find("button").ClickAsync(new());
        Assert.Contains(expected, view.Markup); Assert.Contains("TimedOut:", view.Markup);
        Assert.Contains("Password input issued: No", view.Markup);
    }

}
