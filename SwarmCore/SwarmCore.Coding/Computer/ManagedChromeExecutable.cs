using System.Diagnostics;
using Microsoft.Playwright;

namespace SwarmCore.Coding.Computer;

/// <summary>Managed macOS sessions must have a different app identity from personal Chrome.</summary>
internal static class ManagedChromeExecutable
{
    internal static bool HasSeparateAppIdentity(string executable)
        => Path.GetFileName(executable) is "Google Chrome for Testing" or "Chromium";

    internal static string Find(string profile, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var playwright = Playwright.CreateAsync().GetAwaiter().GetResult();
        var candidates = new[]
        {
            "/Applications/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Applications", "Google Chrome for Testing.app", "Contents", "MacOS", "Google Chrome for Testing"),
            playwright.Chromium.ExecutablePath
        };
        return Resolve(candidates, ReadProfileVersion(profile), File.Exists,
            executable => ReadVersion(executable, ct), () =>
            {
                // Use Playwright's own pinned browser installer; never fall back to
                // /Applications/Google Chrome.app when its separate runtime is missing.
                ct.ThrowIfCancellationRequested();
                var code = Microsoft.Playwright.Program.Main(["install", "chromium"]);
                ct.ThrowIfCancellationRequested();
                if (code != 0) throw new IOException("Talavine's separate browser could not be installed. Retry when the browser download is available.");
            });
    }

    internal static string Resolve(IEnumerable<string> candidates, Version? profileVersion,
        Func<string, bool> exists, Func<string, Version> readVersion, Action install)
    {
        var paths = candidates.Where(HasSeparateAppIdentity).Distinct(StringComparer.Ordinal).ToArray();
        string? Select() => paths.FirstOrDefault(p => exists(p)
            && (profileVersion is null || readVersion(p) >= profileVersion));
        if (Select() is { } existing) return existing;
        if (!paths.Any(exists))
        {
            install();
            if (Select() is { } installed) return installed;
        }
        throw new IOException(profileVersion is null
            ? "Talavine's separate browser is unavailable. Install Google Chrome for Testing and retry."
            : "Talavine's separate browser is older than this browser profile. Install a current Google Chrome for Testing and retry. Your saved browser data has not been changed.");
    }

    private static Version? ReadProfileVersion(string profile)
    {
        var path = Path.Combine(profile, "Last Version");
        if (!File.Exists(path)) return null;
        if (Version.TryParse(File.ReadAllText(path).Trim(), out var version)) return version;
        throw new IOException("The saved browser version could not be read. The browser profile has not been opened or changed.");
    }

    private static Version ReadVersion(string executable, CancellationToken ct)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("--version");
        using var process = Process.Start(start) ?? throw new IOException("The separate browser version could not be checked.");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var error = process.StandardError.ReadToEndAsync(ct);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            process.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
            var text = output.GetAwaiter().GetResult();
            error.GetAwaiter().GetResult();
            if (process.ExitCode == 0 && Version.TryParse(text.Trim().Split(' ').LastOrDefault(), out var version)) return version;
            throw new IOException("The separate browser version could not be checked.");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
