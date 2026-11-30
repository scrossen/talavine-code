namespace SwarmCore.RemoteControl.Agent;

public enum AuthorizationTestStage { Checking, OpeningPrompt, WaitingForPrompt, EnteringPassword, Confirming, Verifying }
public enum AuthorizationTestOutcome { Passed, Unavailable, Inconclusive, Failed, Cancelled, TimedOut, Busy }
public enum AuthorizationPromptObservation { None, NoWindow, MarkerMissing, Ambiguous, PasswordUnavailable, ConfirmationUnavailable, Ready, WaitingForConfirmation, ControlReadFailed, NoControls }
public sealed record AuthorizationTestResult(AuthorizationTestOutcome Outcome, string Message,
    bool PromptObserved = false, bool PasswordDispatched = false, bool ConfirmationAttempted = false,
    int? ProcessExitCode = null, int? SystemErrorCode = null, bool AdministratorCheckVerified = false,
    AuthorizationPromptObservation PromptObservation = AuthorizationPromptObservation.None);
public sealed record AuthorizationProbeCompletion(bool Authorized, int ExitCode, int? SystemErrorCode = null);

/// <summary>A host-owned, read-only authorization challenge; implementations own native process cleanup.</summary>
public interface IDesktopAuthorizationTestHost
{
    Task<string?> UnavailableReasonAsync(CancellationToken ct);
    Task<IDesktopAuthorizationProbe> OpenAsync(CancellationToken ct);
}
public interface IDesktopAuthorizationProbe : IAsyncDisposable
{
    AuthorizationPromptObservation Observation => AuthorizationPromptObservation.None;
    bool ConfirmationAttempted => false;
    Task<AuthorizationProbeCompletion> Completion { get; }
    Task<bool> ObservePromptAsync(CancellationToken ct);
    Task<DesktopToolResult> EnterPasswordAsync(CancellationToken ct);
    Task<bool> ConfirmAsync(CancellationToken ct);
}
public interface IDesktopAuthorizationTest
{
    Task<AuthorizationTestResult> RunAsync(IProgress<AuthorizationTestStage>? progress = null, CancellationToken ct = default);
}

/// <summary>Deterministic diagnostic over the same private dispatch path as agents. No model or saved credentials in receipts.</summary>
public sealed class DesktopAuthorizationTest(IDesktopAuthorizationTestHost host, TimeSpan? timeout = null) : IDesktopAuthorizationTest
{
    private readonly SemaphoreSlim gate = new(1, 1);
    public async Task<AuthorizationTestResult> RunAsync(IProgress<AuthorizationTestStage>? progress = null, CancellationToken ct = default)
    {
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false)) return new(AuthorizationTestOutcome.Busy, "An authorization test is already running.");
        var observed = false;
        var password = false;
        var confirmed = false;
        AuthorizationProbeCompletion? completion = null;
        IDesktopAuthorizationProbe? currentProbe = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        AuthorizationTestResult Result(AuthorizationTestOutcome outcome, string message) => new(outcome, message, observed, password, confirmed || currentProbe?.ConfirmationAttempted == true, completion?.ExitCode, completion?.SystemErrorCode, completion?.Authorized == true, currentProbe?.Observation ?? AuthorizationPromptObservation.None);
        try
        {
            progress?.Report(AuthorizationTestStage.Checking);
            var unavailable = await host.UnavailableReasonAsync(token).ConfigureAwait(false);
            if (unavailable is not null) return Result(AuthorizationTestOutcome.Unavailable, unavailable);
            progress?.Report(AuthorizationTestStage.OpeningPrompt);
            await using var probe = await host.OpenAsync(token).ConfigureAwait(false);
            currentProbe = probe;
            progress?.Report(AuthorizationTestStage.WaitingForPrompt);
            while (!probe.Completion.IsCompleted)
            {
                token.ThrowIfCancellationRequested();
                if (await probe.ObservePromptAsync(token).ConfigureAwait(false)) { observed = true; break; }
                await Task.Delay(250, token).ConfigureAwait(false);
            }
            if (!observed)
            {
                completion = await probe.Completion.WaitAsync(token).ConfigureAwait(false);
                if (completion.SystemErrorCode is -128 or -60006) return Result(AuthorizationTestOutcome.Cancelled, "macOS reported that the authorization request was cancelled.");
                return completion.Authorized
                    ? Result(AuthorizationTestOutcome.Inconclusive, "The administrator check succeeded without the test observing a password prompt. Authorization may have been cached or completed outside the test.")
                    : Result(AuthorizationTestOutcome.Failed, "The authorization request failed before a testable password prompt appeared. See the request error codes below; this was not a successful cached authorization.");
            }
            token.ThrowIfCancellationRequested();
            progress?.Report(AuthorizationTestStage.EnteringPassword);
            var delivery = await probe.EnterPasswordAsync(token).ConfigureAwait(false);
            password = delivery.Dispatched;
            if (!delivery.Ok || !password) return Result(AuthorizationTestOutcome.Failed,
                "The saved password could not be delivered to this prompt. No alternate input method or retry was used.");
            token.ThrowIfCancellationRequested();
            progress?.Report(AuthorizationTestStage.Confirming);
            var invoked = await probe.ConfirmAsync(token).ConfigureAwait(false);
            confirmed = probe.ConfirmationAttempted;
            if (!invoked) return Result(AuthorizationTestOutcome.Failed,
                "Password input was issued, but the same prompt's confirmation button could not be invoked.");
            progress?.Report(AuthorizationTestStage.Verifying);
            completion = await probe.Completion.WaitAsync(token).ConfigureAwait(false);
            if (completion.SystemErrorCode is -128 or -60006) return Result(AuthorizationTestOutcome.Cancelled, "macOS reported that the authorization request was cancelled.");
            return completion.Authorized ? Result(AuthorizationTestOutcome.Passed,
                "Passed: the test found its password prompt, entered the saved password, invoked confirmation, and verified administrator authorization.")
                : Result(AuthorizationTestOutcome.Failed, "macOS did not complete the read-only administrator check successfully.");
        }
        catch (OperationCanceledException) { return Result(ct.IsCancellationRequested ? AuthorizationTestOutcome.Cancelled : AuthorizationTestOutcome.TimedOut,
            ct.IsCancellationRequested ? "Test cancelled." : "Test timed out. This prompt did not complete automatically."); }
        catch { return Result(AuthorizationTestOutcome.Failed, "The authorization test could not finish. The prompt may be inaccessible or changed. No automatic retry was made."); }
        finally { gate.Release(); }
    }
}
