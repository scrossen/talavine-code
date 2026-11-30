#if DEBUG
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.IO;
using SwarmCore.Coding.Computer;

namespace SwarmCode.Hosting.Diagnostics;

/// <summary>Opt-in installed-artifact proof using only a disposable browser profile and blank tabs.</summary>
public static class ManagedBrowserVerification
{
    public static async Task<int> RunAsync(string report)
    {
        report = Path.GetFullPath(report);
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        using var scratch = ManagedScratch.Create(Path.Combine(Path.GetDirectoryName(report)!, "scratch"), "managed-browser");
        var results = new Dictionary<string, bool>();
        Process? owned = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var personal = PersonalProcesses();
            var options = Options.Create(new CodingComputerOptions
                { UsePersonalChrome = false, BrowserProfileDirectory = scratch.Path, Headless = false });
            await using (var session = new ChromeComputerSession(options))
                results["blank_tabs_listed"] = (await session.ListAsync(timeout.Token)).Count > 0;
            using var first = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(scratch.Path, "swarmcode-connection.json"), timeout.Token));
            var pid = first.RootElement.GetProperty("Pid").GetInt32();
            owned = Process.GetProcessById(pid);
            results["separate_application"] = Path.GetFileName(owned.MainModule!.FileName) is "Google Chrome for Testing" or "Chromium";
            results["personal_chrome_unchanged"] = personal.SequenceEqual(PersonalProcesses());
            await using (var session = new ChromeComputerSession(options))
                results["second_client_connected"] = (await session.ListAsync(timeout.Token)).Count > 0;
            using var second = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(scratch.Path, "swarmcode-connection.json"), timeout.Token));
            results["same_managed_process_reused"] = pid == second.RootElement.GetProperty("Pid").GetInt32();
            var assembly = typeof(ChromeComputerSession).Assembly.Location;
            await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new
            {
                nativeLoadedArtifact = true, browserPid = pid, results,
                codingAssemblySha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(assembly, timeout.Token)))
            }, new JsonSerializerOptions { WriteIndented = true }), timeout.Token);
            return results.Values.All(v => v) ? 0 : 1;
        }
        catch (Exception error)
        {
            await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { results, errorType = error.GetType().Name }));
            return 1;
        }
        finally
        {
            // Only the process freshly launched with this owned scratch profile is ours.
            if (owned is null && File.Exists(Path.Combine(scratch.Path, "swarmcode-connection.json")))
            {
                using var marker = JsonDocument.Parse(File.ReadAllText(Path.Combine(scratch.Path, "swarmcode-connection.json")));
                try { owned = Process.GetProcessById(marker.RootElement.GetProperty("Pid").GetInt32()); }
                catch (ArgumentException) { }
            }
            if (owned is not null)
            {
                using (owned)
                {
                    if (!owned.HasExited) owned.Kill(entireProcessTree: true);
                    await owned.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
        }
    }

    private static int[] PersonalProcesses()
    {
        var pids = new List<int>();
        foreach (var process in Process.GetProcessesByName("Google Chrome"))
            using (process)
                if (!process.HasExited && Path.GetFileName(process.MainModule?.FileName) == "Google Chrome") pids.Add(process.Id);
        return pids.Order().ToArray();
    }
}
#endif
