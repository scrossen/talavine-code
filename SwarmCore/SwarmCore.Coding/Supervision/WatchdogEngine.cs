namespace SwarmCore.Coding.Supervision;

public interface ISupervisionStateStore
{
    Task<SupervisionState> ReadAsync(CancellationToken ct = default);
    Task<SupervisionState> UpdateAsync(Func<SupervisionState, SupervisionState?> edit, CancellationToken ct = default);
}
public interface ISupervisedProcessControl
{
    bool IsExactProcessAlive(SupervisorHost host);
    bool ArtifactMatches(SupervisionState state);
    Task VerifyArtifactAsync(string executable, CancellationToken ct);
    void StopExact(SupervisorHost host);
    SupervisorHost StartExact(SupervisionState state, string token);
}

/// <summary>Verified deterministic recovery procedure. Host adapters supply persistence and OS effects.
/// No agent/model decides whether a process is safe to kill or which executable may run.</summary>
public sealed class WatchdogEngine(ISupervisionStateStore store, ISupervisedProcessControl process,
    Func<bool> installationOwned, TimeProvider? time = null)
{
    private DateTimeOffset Now => (time ?? TimeProvider.System).GetUtcNow();
    public async Task TickAsync(CancellationToken ct = default)
    {
        var initial = await store.UpdateAsync(s => s with { WatchdogAt = Now }, ct).ConfigureAwait(false);
        var alive = !initial.RecoveryHeld && initial.Host is not null && process.IsExactProcessAlive(initial.Host);
        var decision = SupervisionPolicy.Evaluate(initial, Now, alive, installationOwned(), process.ArtifactMatches(initial));
        if (decision.Action != WatchdogAction.Restart)
        {
            await store.UpdateAsync(s => s.Generation != initial.Generation || s.Status == decision.Reason ? null
                : SupervisionPolicy.Event(s, decision.Reason, Now), ct).ConfigureAwait(false);
            return;
        }
        await process.VerifyArtifactAsync(initial.Executable!, ct).ConfigureAwait(false);
        var token = Guid.NewGuid().ToString("N");
        var claimed = await store.UpdateAsync(s => s.Generation != initial.Generation || s.Host != initial.Host
            || SupervisionPolicy.Evaluate(s, Now, s.Host is not null && process.IsExactProcessAlive(s.Host), installationOwned(), process.ArtifactMatches(s)).Action != WatchdogAction.Restart
            ? null : SupervisionPolicy.Event(s with { RestartToken = token, Restarts = s.Restarts + 1,
                LastRestartAt = Now, HealthySince = null, NextRestartAt = Now + SupervisionPolicy.Backoff(s.Restarts + 1) }, decision.Reason, Now), ct).ConfigureAwait(false);
        if (claimed.RestartToken != token) return;
        try
        {
            var stopped = false;
            await store.UpdateAsync(s =>
            {
                if (!Authorized(s, token, claimed.Generation) || installationOwned() || !process.ArtifactMatches(s)
                    || s.Host?.Instance != claimed.Host?.Instance) return null;
                // The dispatcher may recover while signature verification or the restart claim is in flight.
                var stillUnhealthy = SupervisionPolicy.Evaluate(s with { NextRestartAt = null, Restarts = Math.Max(0, s.Restarts - 1) },
                    Now, s.Host is not null && process.IsExactProcessAlive(s.Host), false, true).Action == WatchdogAction.Restart;
                if (!stillUnhealthy) return s with { RestartToken = null, Restarts = Math.Max(0, s.Restarts - 1), NextRestartAt = null };
                if (s.Host is { } host && process.IsExactProcessAlive(host)) process.StopExact(host);
                stopped = true; return null;
            }, ct).ConfigureAwait(false);
            if (!stopped) return;
            if (claimed.Host is { } prior)
            {
                var exited = false;
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    try { exited = !process.IsExactProcessAlive(prior); }
                    catch (IOException) { /* Unknown is not absence. Reinspect this exact stopped instance. */ }
                    if (exited) break;
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
                if (!exited)
                {
                    await HoldAsync(token, claimed.Generation, "The stopped app's exit could not be verified; recovery is held for inspection.", ct).ConfigureAwait(false);
                    return;
                }
            }
            await store.UpdateAsync(s =>
            {
                if (!Authorized(s, token, claimed.Generation) || installationOwned() || !process.ArtifactMatches(s)
                    || s.Host?.Instance != claimed.Host?.Instance || s.Host is not null && process.IsExactProcessAlive(s.Host)) return null;
                var child = process.StartExact(s, token);
                return SupervisionPolicy.Event(s with { RestartToken = null, StartupToken = token, Host = child },
                    "Restart launched; waiting for a fresh host and dispatcher acknowledgment.", Now);
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            await HoldAsync(token, claimed.Generation, "A process transition was not confirmed; the attempt remains counted and startup is fenced.", ct).ConfigureAwait(false);
            throw;
        }
    }
    private Task HoldAsync(string token, long generation, string reason, CancellationToken ct)
        => store.UpdateAsync(s => Authorized(s, token, generation)
            ? SupervisionPolicy.Event(s with { RecoveryHeld = true }, reason, Now) : null, ct);

    private static bool Authorized(SupervisionState s, string token, long generation)
        => s.Generation == generation && s.Mode == SupervisionMode.Active && s.Exit == SupervisorExit.Running && s.RestartToken == token
            && (s.ExternalOwner is null || s.ExternalOwnerReleased);
}
