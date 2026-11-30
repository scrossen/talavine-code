using System.Diagnostics;
using System.Security.Cryptography;
using SwarmCode.Hosting.Secrets;

namespace SwarmCode.Hosting.Supervision;

public static class SupervisorArtifact
{
    public sealed record SigningIdentity(string Identifier, string Team);
    public static async Task<SigningIdentity> ReadSigningIdentityAsync(string executable, CancellationToken ct)
    {
        var bundle = Bundle(executable) ?? throw new InvalidDataException("A native app bundle is required.");
        var start = new ProcessStartInfo("/usr/bin/codesign") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in new[] { "-d", "--verbose=4", bundle }) start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new IOException("Could not read the app's signing identity.");
        var output = child.StandardOutput.ReadToEndAsync(ct); var error = child.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try { await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        finally { if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } }
        var lines = ((await output.ConfigureAwait(false)) + "\n" + (await error.ConfigureAwait(false))).Split('\n');
        var identifier = lines.SingleOrDefault(line => line.StartsWith("Identifier=", StringComparison.Ordinal))?["Identifier=".Length..].Trim();
        var team = lines.SingleOrDefault(line => line.StartsWith("TeamIdentifier=", StringComparison.Ordinal))?["TeamIdentifier=".Length..].Trim();
        if (child.ExitCode != 0 || string.IsNullOrWhiteSpace(identifier) || string.IsNullOrWhiteSpace(team) || team == "not set")
            throw new InvalidDataException("The installed app has no verified publisher identity.");
        return new(identifier, team);
    }
    public static string Hash(string path) { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)); }
    public static string? Bundle(string executable)
    {
        var parent = Directory.GetParent(executable);
        return parent?.Name == "MacOS" && parent.Parent?.Name == "Contents" ? parent.Parent.Parent?.FullName : null;
    }
    public static string? Seal(string executable) => Bundle(executable) is { } bundle
        ? Hash(Path.Combine(bundle, "Contents", "_CodeSignature", "CodeResources")) : null;
    public static string WatchdogExecutable(string executable)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("The installed watchdog is verified on macOS.");
        var contents = MacVaultBridge.ContentsDirectory(executable);
        var helper = MacVaultBridge.BundledHelper(executable);
        if (contents is null || helper is null || !MacVaultBridge.IsOwnedAppExecutable(contents, executable)
            || !MacVaultBridge.IsUnlinkedOwnedFile(contents, helper))
            throw new InvalidDataException("The signed app's bundled watchdog is unavailable.");
        return helper;
    }
    public static bool Matches(SwarmCore.Coding.Supervision.SupervisionState s)
    {
        try { return s.Executable is { } exe && File.Exists(exe) && Hash(exe) == s.ExecutableHash && Seal(exe) == s.BundleSealHash
            && (!OperatingSystem.IsMacOS() || s.WatchdogExecutable == WatchdogExecutable(exe) && Hash(s.WatchdogExecutable) == s.WatchdogHash); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
    }
    public static async Task VerifyAsync(string executable, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)) throw new InvalidDataException("The installed executable is unavailable.");
        if (OperatingSystem.IsMacOS())
        {
            var bundle = Bundle(executable) ?? throw new InvalidDataException("The watchdog requires the signed native app bundle.");
            var start = new ProcessStartInfo("/usr/bin/codesign") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var arg in new[] { "--verify", "--deep", "--strict", bundle }) start.ArgumentList.Add(arg);
            using var child = Process.Start(start) ?? throw new IOException("Could not verify the installed app.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try { await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            finally { if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } }
            if (child.ExitCode != 0) throw new InvalidDataException("The installed app signature did not verify.");
        }
    }
}
