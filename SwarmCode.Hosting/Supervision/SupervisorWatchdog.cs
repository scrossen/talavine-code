using System.Diagnostics;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding.Supervision;

namespace SwarmCode.Hosting.Supervision;

/// <summary>Independent deterministic recovery. No model, goal store writer, installer or tool executor.</summary>
public sealed class SupervisorWatchdog(SupervisionStore store, Func<bool> installationOwned)
{
    public static long? RecoveryGeneration { get; private set; }
    public static async Task<bool> AuthorizeRestartAsync(string profile, string generation, string? token, CancellationToken ct = default)
    {
        if (!long.TryParse(generation, out var expected) || string.IsNullOrWhiteSpace(token)
            || !Path.IsPathFullyQualified(profile) || !File.Exists(Path.Combine(profile, "supervision", "state.json"))) return false;
        var store = new SupervisionStore(SwarmCodeDataPaths.OpenExisting(profile), existingOnly: true); var authorized = false;
        await store.UpdateAsync(s =>
        {
            if (s.Generation != expected || s.StartupToken != token || s.Exit != SupervisorExit.Running || s.Mode != SupervisionMode.Active
                || s.Host?.Instance != "starting-" + token || s.Host.ProcessId != Environment.ProcessId || !ExactProcess(s.Host)
                || !SupervisorArtifact.Matches(s)) return null;
            authorized = true; return s with { StartupToken = null };
        }, ct).ConfigureAwait(false);
        if (authorized) RecoveryGeneration = expected;
        return authorized;
    }
    public static bool ExactProcess(SupervisorHost host)
    {
        using var inspection = ExactProcessIdentityInspector.Inspect(new ExactProcessIdentity(host.ProcessId,
            new DateTime(host.StartTimeUtcTicks, DateTimeKind.Utc), host.Executable));
        return inspection.State switch
        {
            ExactProcessInspectionState.Matches => true,
            ExactProcessInspectionState.Absent or ExactProcessInspectionState.IdentityMismatch => false,
            _ => throw new IOException("The process identity could not be verified; recovery is held.")
        };
    }
    public Task TickAsync(CancellationToken ct = default)
        => new WatchdogEngine(store, new NativeProcessControl(Path.GetDirectoryName(store.DirectoryPath)!), installationOwned).TickAsync(ct);
    private sealed class NativeProcessControl(string profile) : ISupervisedProcessControl
    {
        public bool IsExactProcessAlive(SupervisorHost host) => ExactProcess(host);
        public bool ArtifactMatches(SupervisionState state) => SupervisorArtifact.Matches(state);
        public Task VerifyArtifactAsync(string executable, CancellationToken ct) => SupervisorArtifact.VerifyAsync(executable, ct);
        public void StopExact(SupervisorHost host)
        {
            if (!ExactProcess(host)) return;
            using var process = Process.GetProcessById(host.ProcessId);
            // Recheck PID start identity on the handle immediately before dispatch.
            if (process.StartTime.ToUniversalTime().Ticks == host.StartTimeUtcTicks) process.Kill();
        }
        public SupervisorHost StartExact(SupervisionState state, string token)
        {
            if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Installed recovery is verified on macOS.");
            // A stopped direct child can stall .NET's macOS SIGCHLD reaper. A short,
            // fixed launcher exits immediately so launchd owns the app's lifetime.
            // The executable is an argument, never interpolated into shell code.
            var start = new ProcessStartInfo("/bin/bash") { UseShellExecute = false, RedirectStandardOutput = true,
                RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(state.Executable!)! };
            foreach (var arg in new[] { "--noprofile", "--norc", "-c", "\"$@\" </dev/null >/dev/null 2>&1 & child=$!; printf '%s\\n' \"$child\"", "swarmcode-supervisor", state.Executable! }) start.ArgumentList.Add(arg);
            foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("BASH_FUNC_", StringComparison.Ordinal)
                || k is "BASH_ENV" or "ENV" or "SHELLOPTS" or "BASHOPTS" or "BASH_XTRACEFD" or "PS4" or "CDPATH" or "GLOBIGNORE").ToArray()) start.Environment.Remove(key);
            start.Environment[SwarmCodeDataPaths.HomeEnvironmentVariable] = profile;
            start.Environment["SWARMCODE_SUPERVISOR_RESTART"] = state.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["SWARMCODE_SUPERVISOR_TOKEN"] = token;
            using var launcher = Process.Start(start) ?? throw new IOException("The exact installed app could not restart.");
            var output = CompleteLauncher(launcher);
            if (launcher.ExitCode != 0 || !int.TryParse(output, out var pid)) throw new IOException("The app launcher did not provide an exact process identity.");
            // The shell can print its child's PID just before exec completes. Refresh the
            // handle on each bounded probe; never publish a shell or a different executable.
            for (var probe = 0; probe < 100; probe++)
            {
                using var child = Process.GetProcessById(pid);
                if (child.MainModule?.FileName == state.Executable)
                    return new SupervisorHost("starting-" + token, child.Id, child.StartTime.ToUniversalTime().Ticks, state.Executable!, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0);
                Thread.Sleep(10);
            }
            throw new IOException("The launched process does not match the pinned app; startup remains fenced.");
        }
    }

    internal static string CompleteLauncher(Process launcher, int timeoutMilliseconds = 5000)
    {
        if (!launcher.WaitForExit(timeoutMilliseconds))
        {
            // Stop/reap only our short-lived launcher. A child may already exist;
            // retain the charged attempt and unpublished startup fence as uncertain.
            try { launcher.Kill(); }
            catch (InvalidOperationException) when (launcher.HasExited) { }
            finally
            {
                if (!launcher.WaitForExit(1000)) throw new IOException("The owned app launcher did not exit after termination; startup remains fenced.");
            }
            throw new IOException("The app launcher timed out; an uncertain child remains fenced.");
        }
        return launcher.StandardOutput.ReadToEnd().Trim();
    }

    // Legacy contradictory flags remain held: older helpers could record completion before installation.
    internal static bool InstallationInProgress(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var root = json.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return true;
            if (root.TryGetProperty("inProgress", out var legacy) && legacy.ValueKind != System.Text.Json.JsonValueKind.False)
                return true;
            if (!root.TryGetProperty("finishedUtc", out var finished) || finished.ValueKind != System.Text.Json.JsonValueKind.String
                || !finished.TryGetDateTime(out _)) return true;
            return !root.TryGetProperty("buildExitCode", out var code) || !code.TryGetInt32(out _);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { return true; }
    }

    public static async Task<int> RunSafeAsync(string profile)
    {
        try { return await RunAsync(profile).ConfigureAwait(false); }
        catch (Exception e) { Console.Error.WriteLine("Supervisor watchdog held: " + e.GetType().Name); return 2; }
    }
    public static async Task<int> RunAsync(string profile, CancellationToken ct = default)
    {
        if (!Path.IsPathFullyQualified(profile) || !File.Exists(Path.Combine(profile, "supervision", "state.json"))) return 0;
        var paths = SwarmCodeDataPaths.OpenExisting(profile); var store = new SupervisionStore(paths, existingOnly: true);
        FileStream? owned;
        while ((owned = store.TryOwn("watchdog")) is null)
        {
            if ((await store.ReadAsync(ct).ConfigureAwait(false)).Mode == SupervisionMode.Off) return 0;
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        using var owner = owned;
        bool Installing() => InstallationInProgress(Path.Combine(paths.SelfImprovementDirectory, Improvement.SwarmCodeRebuild.StatusName));
        using var self = Process.GetCurrentProcess();
        var selfExe = Environment.ProcessPath!;
        var admitted = await store.ReadAsync(ct).ConfigureAwait(false);
        if (admitted.WatchdogExecutable != selfExe || !SupervisorArtifact.Matches(admitted)) return 0;
        await SupervisorArtifact.VerifyAsync(admitted.Executable!, ct).ConfigureAwait(false);
        var watchdog = new SupervisorWatchdog(store, Installing);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var state = await store.ReadAsync(ct).ConfigureAwait(false);
                if (state.WatchdogExecutable != selfExe || !SupervisorArtifact.Matches(state)) return 0;
                await store.UpdateAsync(s => s.WatchdogExecutable == selfExe && s.WatchdogHash == admitted.WatchdogHash
                    ? s with { WatchdogGeneration = s.Generation, WatchdogHost = new SupervisorHost("watchdog", self.Id, self.StartTime.ToUniversalTime().Ticks, selfExe, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0) } : null, ct).ConfigureAwait(false);
                await watchdog.TickAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                try { await store.UpdateAsync(s => SupervisionPolicy.Event(s, "Watchdog held: " + e.GetType().Name, DateTimeOffset.UtcNow), ct).ConfigureAwait(false); }
                catch (Exception) { /* Preserve corrupt/locked authority; retry without OS effects. */ }
            }
            try { var state = await store.ReadAsync(ct).ConfigureAwait(false);
                if (state.Mode == SupervisionMode.Off || state.Exit != SupervisorExit.Running) break; }
            catch (Exception) { /* An unreadable control is a hold. */ }
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        return 0;
    }
}
