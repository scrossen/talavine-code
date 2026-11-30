using System.Diagnostics;
using SwarmCore.Coding.Supervision;

namespace SwarmCode.Hosting.Supervision;

/// <summary>The pulse and checkpoint loops are independent. A slow provider or goal-store call cannot
/// imitate a frozen dispatcher. One OS-owned host per profile publishes health.</summary>
public sealed class SupervisorRuntime : IAsyncDisposable
{
    private readonly SupervisionStore _store;
    private readonly FileStream? _owner;
    private readonly string _instance = Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _pulse, _checkpoints, _attention;
    private Task _registration = Task.CompletedTask;
    private int _registering;
    private readonly Func<Func<Task>, Task> _invokeUi;
    private readonly Func<CancellationToken, Task> _checkpoint;
    private readonly Func<bool> _waitingForHuman;
    private readonly Func<CancellationToken, Task<bool>> _verifiedRepair;
    private long _uiTicks = DateTimeOffset.UtcNow.UtcTicks;
    private int _pinging;
    private int _registrationAttempts;
    private bool _registrationChecked;
    private readonly TaskCompletionSource<bool> _admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _error;
    public DateTimeOffset? ErrorAt { get; private set; }
    public string? Error { get => _error; private set { _error = value; ErrorAt = value is null ? null : DateTimeOffset.UtcNow; } }
    public bool OwnsProfile => _owner is not null;
    public SupervisorRuntime(SupervisionStore store, Func<Func<Task>, Task> invokeUi, Func<CancellationToken, Task> checkpoint, Func<bool>? waitingForHuman = null, Func<CancellationToken, Task<bool>>? verifiedRepair = null,
        Func<CancellationToken, Task>? attentionCheckpoint = null)
    {
        _store = store; _invokeUi = invokeUi; _checkpoint = checkpoint; _waitingForHuman = waitingForHuman ?? (() => false); _verifiedRepair = verifiedRepair ?? (_ => Task.FromResult(false)); _owner = store.TryOwn("host");
        _pulse = _owner is null ? Task.CompletedTask : Task.Run(PulseAsync);
        _checkpoints = _owner is null ? Task.CompletedTask : Task.Run(CheckpointsAsync);
        _attention = _owner is null || attentionCheckpoint is null ? Task.CompletedTask : Task.Run(async () =>
        {
            try
            {
                if (!await _admitted.Task.WaitAsync(_stop.Token).ConfigureAwait(false)) return;
                while (!_stop.IsCancellationRequested)
                {
                    try { await attentionCheckpoint(_stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                    catch (Exception e) { Error = "Goal attention notification failed: " + e.GetType().Name; }
                    await Task.Delay(TimeSpan.FromSeconds(15), _stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        });
        if (_owner is null) Error = "Another app host owns this profile's supervision.";
    }
    public async Task PinCurrentArtifactAsync(CancellationToken ct = default)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("App executable is unknown.");
        var pin = await SupervisorArtifactStartup.VerifyCurrentAsync(exe, ct).ConfigureAwait(false);
        if (_owner is null) throw new InvalidOperationException("Another app owns supervision.");
        await _store.UpdateAsync(s => s.Host?.Instance != _instance ? throw new InvalidOperationException("Wait for this app heartbeat before activation.")
            : !SupervisorArtifact.Matches(s with { Executable = exe, ExecutableHash = pin.Hash, BundleSealHash = pin.Seal,
                WatchdogExecutable = pin.Watchdog, WatchdogHash = pin.WatchdogHash }) ? throw new InvalidDataException("The app changed before activation.")
            : s with { Executable = exe, ExecutableHash = pin.Hash, BundleSealHash = pin.Seal,
                WatchdogExecutable = pin.Watchdog, WatchdogHash = pin.WatchdogHash,
                SigningIdentifier = pin.Signing?.Identifier, SigningTeam = pin.Signing?.Team }, ct).ConfigureAwait(false);
    }
    private async Task PulseAsync()
    {
        using var process = Process.GetCurrentProcess();
        var exe = Environment.ProcessPath!; var first = true;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                if (Interlocked.CompareExchange(ref _pinging, 1, 0) == 0)
                    _ = PingAsync();
                var state = await _store.UpdateAsync(s =>
                {
                    if (!first && s.Host?.Instance != _instance) throw new InvalidOperationException("Supervision host ownership changed.");
                    // Manual launch may reopen after Quit; a watchdog launch must match the current control generation.
                    var recovery = SupervisorWatchdog.RecoveryGeneration;
                    if (first && recovery is { } expected && (s.Generation != expected || s.Mode != SupervisionMode.Active || s.Exit != SupervisorExit.Running))
                        throw new UnauthorizedAccessException("The watchdog startup was superseded by a newer control.");
                    var uiTicks = Interlocked.Read(ref _uiTicks);
                    var now = DateTimeOffset.UtcNow;
                    var host = new SupervisorHost(_instance, process.Id, process.StartTime.ToUniversalTime().Ticks, exe, now,
                        new DateTimeOffset(uiTicks, TimeSpan.Zero), (s.Host?.Sequence ?? 0) + 1) { WaitingForHuman = _waitingForHuman() };
                    return SupervisionPolicy.RecordPulse(s, host, first) with {
                        Exit = first && recovery is null && s.Exit == SupervisorExit.UserQuit ? SupervisorExit.Running : s.Exit,
                        RestartToken = first ? null : s.RestartToken };
                }, _stop.Token).ConfigureAwait(false);
                if (first && state.Exit == SupervisorExit.Maintenance
                    && await _verifiedRepair(_stop.Token).ConfigureAwait(false))
                {
                    await PinCurrentArtifactAsync(_stop.Token).ConfigureAwait(false);
                    await ExitAsync(SupervisorExit.Running, _stop.Token).ConfigureAwait(false);
                }
                if (first && state.Mode == SupervisionMode.Active && state.Exit == SupervisorExit.Running
                    && !SupervisorArtifact.Matches(state))
                {
                    try { await SupervisorArtifactStartup.RefreshAsync(_store, _instance, exe, _stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (_stop.IsCancellationRequested) { throw; }
                    catch (Exception e) { Error = "Installed app verification failed: " + e.GetType().Name; }
                    state = await _store.ReadAsync(_stop.Token).ConfigureAwait(false);
                }
                first = false;
                _admitted.TrySetResult(true);
                if (!_registrationChecked && _registrationAttempts < 3 && state.Mode == SupervisionMode.Active
                    && state.Exit == SupervisorExit.Running && state.WatchdogRegistered && SupervisorArtifact.Matches(state))
                {
                    if (Interlocked.CompareExchange(ref _registering, 1, 0) == 0)
                        _registration = Task.Run(async () =>
                        {
                            try
                            {
                                _registrationAttempts++;
                                await WatchdogRegistration.EnsureRunningAsync(exe, Path.GetDirectoryName(_store.DirectoryPath)!, _stop.Token).ConfigureAwait(false);
                                _registrationChecked = true;
                            }
                            catch (Exception e) { Error = "Watchdog registration needs attention: " + e.GetType().Name; }
                            finally { Interlocked.Exchange(ref _registering, 0); }
                        });
                }
                await Task.Delay(TimeSpan.FromSeconds(5), _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception e) { Error = "Supervisor heartbeat held: " + e.Message; }
        finally { _admitted.TrySetResult(false); }
    }
    private async Task PingAsync()
    {
        try { await _invokeUi(() => { Interlocked.Exchange(ref _uiTicks, DateTimeOffset.UtcNow.UtcTicks); return Task.CompletedTask; }).WaitAsync(_stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception e) { Error = "UI acknowledgment failed: " + e.Message; }
        finally { Interlocked.Exchange(ref _pinging, 0); }
    }
    private async Task CheckpointsAsync()
    {
        try
        {
            if (!await _admitted.Task.WaitAsync(_stop.Token).ConfigureAwait(false)) return;
            while (!_stop.IsCancellationRequested)
            {
                try { await _checkpoint(_stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                catch (Exception e) { Error = "Supervisor checkpoint held: " + e.Message; }
                await Task.Delay(TimeSpan.FromSeconds(15), _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }
    public async Task<bool> ExitAsync(SupervisorExit reason, CancellationToken ct = default)
    {
        var state = await _store.UpdateAsync(s => s.Host?.Instance == _instance && !(reason == SupervisorExit.UserQuit && s.Exit == SupervisorExit.Maintenance)
            && !(reason == SupervisorExit.Running && s.Exit != SupervisorExit.Maintenance)
            && !(reason == SupervisorExit.Maintenance && s.Exit != SupervisorExit.Running)
            ? SupervisionPolicy.Event(s with { Exit = reason, RestartToken = null, StartupToken = null },
                reason == SupervisorExit.UserQuit ? "The app was intentionally closed; watchdog restart is suspended."
                    : reason == SupervisorExit.Running ? "Verified app startup acknowledged; supervision is running." : "The repair helper owns installation.", DateTimeOffset.UtcNow) : null, ct).ConfigureAwait(false);
        if (reason != SupervisorExit.Running && state.WatchdogRegistered)
            await WatchdogRegistration.SuspendAsync(Path.GetDirectoryName(_store.DirectoryPath)!, ct).ConfigureAwait(false);
        if (reason == SupervisorExit.Running) _registrationChecked = false;
        return state.Host?.Instance == _instance && state.Exit == reason;
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await Task.WhenAll(_pulse, _checkpoints, _attention).ConfigureAwait(false); await _registration.ConfigureAwait(false); }
        finally { _owner?.Dispose(); _stop.Dispose(); }
    }
}
