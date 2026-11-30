using SwarmCode.Hosting.Improvement;
using SwarmCore.Coding.Supervision;

namespace SwarmCode.Hosting.Supervision;

/// <summary>Accept a verified replacement only at startup of the existing installed host.
/// Disk changes under an already running process never gain a new artifact pin.</summary>
public static class SupervisorArtifactStartup
{
    public static Task<bool> RefreshAsync(SupervisionStore store, string instance, string executable, CancellationToken ct)
        => RefreshAsync(store, instance, executable, token => VerifyCurrentAsync(executable, token), ct,
            pin => Capture(executable) == (pin with { Signing = null }));

    internal static async Task<ArtifactPin> VerifyCurrentAsync(string executable, CancellationToken token)
        {
            var pin = Capture(executable);
            await SupervisorArtifact.VerifyAsync(executable, token).ConfigureAwait(false);
            var root = Path.GetDirectoryName(executable)!;
            if (SupervisorArtifact.Bundle(executable) is { } bundle) root = Path.Combine(bundle, "Contents");
            var hashes = InstalledArtifactSnapshot.Capture(root);
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            if (!await RelaunchInstalledFixVerifier.MatchesCurrentProcessAsync(root, hashes,
                    process.StartTime.ToUniversalTime(), token).ConfigureAwait(false))
                throw new InvalidDataException("The running app does not match the verified installed files.");
            await SupervisorArtifact.VerifyAsync(executable, token).ConfigureAwait(false);
            if (Capture(executable) != pin) throw new InvalidDataException("The installed app changed during startup verification.");
            var signing = OperatingSystem.IsMacOS()
                ? await SupervisorArtifact.ReadSigningIdentityAsync(executable, token).ConfigureAwait(false) : null;
            if (Capture(executable) != pin) throw new InvalidDataException("The installed app changed while reading its publisher.");
            return pin with { Signing = signing };
        }

    private static ArtifactPin Capture(string executable) => new(executable, SupervisorArtifact.Hash(executable), SupervisorArtifact.Seal(executable),
        OperatingSystem.IsMacOS() ? SupervisorArtifact.WatchdogExecutable(executable) : null,
        OperatingSystem.IsMacOS() ? SupervisorArtifact.Hash(SupervisorArtifact.WatchdogExecutable(executable)) : null);

    internal sealed record ArtifactPin(string Executable, string Hash, string? Seal, string? Watchdog, string? WatchdogHash)
    {
        public SupervisorArtifact.SigningIdentity? Signing { get; init; }
    }

    internal static async Task<bool> RefreshAsync(SupervisionStore store, string instance, string executable,
        Func<CancellationToken, Task<ArtifactPin>> verify, CancellationToken ct = default, Func<ArtifactPin, bool>? stillMatches = null)
    {
        var baseline = await store.ReadAsync(ct).ConfigureAwait(false);
        if (baseline.Mode != SupervisionMode.Active || baseline.Exit != SupervisorExit.Running
            || baseline.Executable != executable || baseline.Host?.Executable != executable || baseline.Host.Instance != instance
            || OperatingSystem.IsMacOS() && (string.IsNullOrWhiteSpace(baseline.SigningIdentifier) || string.IsNullOrWhiteSpace(baseline.SigningTeam))
            || baseline.RecoveryHeld || baseline.ExternalOwner is not null && !baseline.ExternalOwnerReleased) return false;
        var pin = await verify(ct).ConfigureAwait(false);
        if (pin.Executable != executable || pin.Signing?.Identifier != baseline.SigningIdentifier || pin.Signing?.Team != baseline.SigningTeam) return false;
        var published = false;
        SupervisionState Publish(SupervisionState s)
        {
            published = true;
            return SupervisionPolicy.Event(s with { ExecutableHash = pin.Hash, BundleSealHash = pin.Seal,
                WatchdogExecutable = pin.Watchdog, WatchdogHash = pin.WatchdogHash },
                "Verified installed app startup; existing goal supervision continues.", DateTimeOffset.UtcNow);
        }
        var saved = await store.UpdateAsync(s => s.Generation != baseline.Generation || s.Mode != baseline.Mode || s.Exit != baseline.Exit
            || s.Host?.Instance != instance || s.Executable != baseline.Executable || s.ExecutableHash != baseline.ExecutableHash
            || s.BundleSealHash != baseline.BundleSealHash || s.WatchdogExecutable != baseline.WatchdogExecutable
            || s.SigningIdentifier != baseline.SigningIdentifier || s.SigningTeam != baseline.SigningTeam
            || s.WatchdogHash != baseline.WatchdogHash || s.RecoveryHeld != baseline.RecoveryHeld
            || s.ExternalOwner != baseline.ExternalOwner || s.ExternalOwnerReleased != baseline.ExternalOwnerReleased
            || stillMatches is not null && !stillMatches(pin) ? null
            : Publish(s), ct).ConfigureAwait(false);
        return published && saved.ExecutableHash == pin.Hash && saved.BundleSealHash == pin.Seal && saved.Host?.Instance == instance
            && saved.WatchdogExecutable == pin.Watchdog && saved.WatchdogHash == pin.WatchdogHash
            && saved.Generation == baseline.Generation && saved.Mode == SupervisionMode.Active && saved.Exit == SupervisorExit.Running;
    }
}
