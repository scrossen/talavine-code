using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using SwarmCore.Coding.Supervision;

namespace SwarmCode.Hosting.Supervision;

public static class WatchdogRegistration
{
    public static string Label(string profile) => "com.swarmfamily.swarmcode.supervisor." +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(profile))))[..20].ToLowerInvariant();
    public static string MacPlist(string executable, string profile)
        => new XDocument(new XDeclaration("1.0", "UTF-8", null), new XElement("plist", new XAttribute("version", "1.0"),
            new XElement("dict", new XElement("key", "Label"), new XElement("string", Label(profile)),
                new XElement("key", "ProgramArguments"), new XElement("array", new[] { executable, "--supervisor-watchdog", profile }.Select(a => new XElement("string", a))),
                new XElement("key", "RunAtLoad"), new XElement("true"),
                // The recovered native app owns its lifetime and must survive a watchdog crash/re-registration.
                new XElement("key", "AbandonProcessGroup"), new XElement("true"),
                new XElement("key", "KeepAlive"), new XElement("dict", new XElement("key", "SuccessfulExit"), new XElement("false")),
                new XElement("key", "ThrottleInterval"), new XElement("integer", "30")))).ToString();
    [DllImport("libc")] private static extern uint getuid();
    private static string RegistrationPath(string profile) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", Label(profile) + ".plist");
    private static void CheckOwnedFile(string path, string profile)
    {
        if (new FileInfo(path).LinkTarget is not null) throw new IOException("The watchdog registration must not be a symbolic link.");
        if (!File.Exists(path)) return;
        var dict = XDocument.Load(path).Root?.Element("dict") ?? throw new InvalidDataException("Invalid watchdog registration.");
        var entries = dict.Elements().ToArray();
        var label = Array.FindIndex(entries, e => e.Name == "key" && e.Value == "Label");
        var args = Array.FindIndex(entries, e => e.Name == "key" && e.Value == "ProgramArguments");
        if (label < 0 || label + 1 >= entries.Length || entries[label + 1].Value != Label(profile)
            || args < 0 || args + 1 >= entries.Length || entries[args + 1].Elements("string").Select(e => e.Value).ToArray() is not [_, "--supervisor-watchdog", var bound] || bound != profile)
            throw new InvalidDataException("Another registration owns this path.");
    }
    public static async Task InstallAsync(string executable, string profile, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("External watchdog registration is verified on macOS.");
        await SupervisorArtifact.VerifyAsync(executable, ct).ConfigureAwait(false);
        var store = new SupervisionStore(SwarmCodeDataPaths.OpenExisting(profile), existingOnly: true);
        await store.RegistrationAsync(async () =>
        {
            var state = await store.ReadAsync(ct).ConfigureAwait(false);
            if (state.Mode == SupervisionMode.Off || state.Exit != SwarmCore.Coding.Supervision.SupervisorExit.Running
                || state.Executable != executable || !SupervisorArtifact.Matches(state)) throw new InvalidOperationException("Watchdog registration was superseded or the installed app changed.");
            var path = RegistrationPath(profile); Directory.CreateDirectory(Path.GetDirectoryName(path)!); CheckOwnedFile(path, profile);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { await File.WriteAllTextAsync(temp, MacPlist(state.WatchdogExecutable!, profile), ct).ConfigureAwait(false); File.Move(temp, path, true); }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            var target = "gui/" + getuid();
            await LaunchCtlAsync(["bootout", target + "/" + Label(profile)], false, ct).ConfigureAwait(false);
            var latest = await store.ReadAsync(ct).ConfigureAwait(false);
            if (latest.Generation != state.Generation || latest.Exit != SwarmCore.Coding.Supervision.SupervisorExit.Running || !SupervisorArtifact.Matches(latest))
                throw new InvalidOperationException("A newer control suspended watchdog registration.");
            await LaunchCtlAsync(["bootstrap", target, path], true, ct).ConfigureAwait(false);
            await store.UpdateAsync(s => s.Generation == state.Generation ? s with { WatchdogRegistered = true } : null, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }
    public static async Task SuspendAsync(string profile, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var store = new SupervisionStore(SwarmCodeDataPaths.OpenExisting(profile), existingOnly: true);
        await store.RegistrationAsync(async () =>
        {
            var state = await store.ReadAsync(ct).ConfigureAwait(false);
            if (state.Exit == SwarmCore.Coding.Supervision.SupervisorExit.Running && state.Mode != SupervisionMode.Off) return false;
            CheckOwnedFile(RegistrationPath(profile), profile);
            await LaunchCtlAsync(["bootout", "gui/" + getuid() + "/" + Label(profile)], false, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }
    public static async Task UninstallAsync(string profile, long generation, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var store = new SupervisionStore(SwarmCodeDataPaths.OpenExisting(profile), existingOnly: true);
        await store.RegistrationAsync(async () =>
        {
            var state = await store.ReadAsync(ct).ConfigureAwait(false);
            if (state.Generation != generation || state.Mode != SupervisionMode.Off) return false;
            var path = RegistrationPath(profile); CheckOwnedFile(path, profile);
            if (!state.WatchdogRegistered && !File.Exists(path)) return true;
            await LaunchCtlAsync(["bootout", "gui/" + getuid() + "/" + Label(profile)], false, ct).ConfigureAwait(false);
            if (File.Exists(path)) File.Delete(path);
            await store.UpdateAsync(s => s.Generation == generation ? s with { WatchdogRegistered = false } : null, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }
    public static async Task EnsureRunningAsync(string executable, string profile, CancellationToken ct = default)
    {
        var store = new SupervisionStore(SwarmCodeDataPaths.OpenExisting(profile), existingOnly: true);
        using (var test = store.TryOwn("watchdog")) { if (test is null) return; }
        await InstallAsync(executable, profile, ct).ConfigureAwait(false);
    }
    private static async Task LaunchCtlAsync(string[] arguments, bool requireSuccess, CancellationToken ct)
    {
        var start = new ProcessStartInfo("/bin/launchctl") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var child = Process.Start(start) ?? throw new IOException("Watchdog login registration could not start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try { await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        finally { if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } }
        if (requireSuccess && child.ExitCode != 0) throw new IOException("Watchdog login registration failed; supervision remains visible in the app.");
    }
}
