using System.Diagnostics;
using System.Text.Json;
using SwarmCore.Coding.Computer;
using Talavine.TestSupport;

namespace SwarmCore.Coding.Tests;

public sealed class SharedChromeProcessTests
{
    private static Process StartChild(string command, bool input = false, bool redirect = true)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows()
            ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh")
        {
            UseShellExecute = false, RedirectStandardOutput = redirect,
            RedirectStandardError = redirect, RedirectStandardInput = input,
        };
        if (OperatingSystem.IsWindows()) start.ArgumentList.Add("/d");
        start.ArgumentList.Add(OperatingSystem.IsWindows() ? "/c" : "-c");
        start.ArgumentList.Add(command);
        return Process.Start(start) ?? throw new IOException("The controlled child did not start.");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    public void Early_exit_reports_observed_code_without_claiming_a_profile_owner_or_leaking_stderr(int exitCode)
    {
        using var root = TestTempDirectory.Create("managed-chrome-early-exit");
        var marker = Path.Combine(root.Path, "swarmcode-connection.json");
        var port = Path.Combine(root.Path, "DevToolsActivePort");
        File.WriteAllText(marker, "{}"); // obsolete connection metadata is preserved on launch failure
        File.WriteAllText(port, "12345\n/devtools/browser/stale");
        var launches = 0;
        int? observedExit = null;
        string? error = null;
        var options = new CodingComputerOptions { BrowserProfileDirectory = root.Path, Headless = true };
        var failure = Assert.Throws<InvalidOperationException>(() => SharedChromeProcess.GetEndpoint(options, default,
            () => "controlled-child-only", start =>
            {
                launches++;
                Assert.Equal("controlled-child-only", start.FileName);
                Assert.False(start.UseShellExecute);
                Assert.True(start.CreateNoWindow);
                Assert.Contains("--user-data-dir=" + root.Path, start.ArgumentList);
                Assert.Contains("--remote-debugging-port=0", start.ArgumentList);
                Assert.Contains("--remote-debugging-address=127.0.0.1", start.ArgumentList);
                Assert.Contains("--headless=new", start.ArgumentList);
                // This child never runs Chrome or opens a profile. Both pipes are drained before
                // returning its real, terminal Process to the production admission loop.
                var child = StartChild(OperatingSystem.IsWindows()
                    ? $"echo fixture-stderr https://example.invalid/?token=synthetic 1>&2 & exit /b {exitCode}"
                    : $"printf '%s\\n' 'fixture-stderr https://example.invalid/?token=synthetic' >&2; exit {exitCode}");
                try
                {
                    var stdout = child.StandardOutput.ReadToEndAsync();
                    var stderr = child.StandardError.ReadToEndAsync();
                    if (!child.WaitForExit(10_000)) throw new TimeoutException("The controlled early-exit child did not exit.");
                    Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                    observedExit = child.ExitCode; error = stderr.Result;
                    return child; // production owns this handle after successful handoff
                }
                catch
                {
                    try { if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(10_000); } }
                    finally { child.Dispose(); }
                    throw;
                }
            }));
        Assert.Equal(1, launches); Assert.Equal(exitCode, observedExit);
        Assert.Contains("fixture-stderr", error);
        Assert.Equal($"Chrome exited before exposing a fresh debugging connection (exit code {exitCode}).", failure.Message);
        Assert.DoesNotContain("already open", failure.Message);
        Assert.DoesNotContain("fixture-stderr", failure.ToString());
        Assert.DoesNotContain("example.invalid", failure.ToString());
        Assert.DoesNotContain("synthetic", failure.ToString());
        Assert.DoesNotContain(root.Path, failure.Message);
        Assert.Equal("{}", File.ReadAllText(marker));
        Assert.Equal("12345\n/devtools/browser/stale", File.ReadAllText(port));
    }

    [Fact]
    public async Task A_valid_shared_marker_reuses_the_original_process_without_a_new_launch_or_shutdown()
    {
        using var root = TestTempDirectory.Create("managed-chrome-marker-reuse");
        using var child = StartChild(OperatingSystem.IsWindows() ? "echo ready & set /p WAIT=" : "echo ready; read ignored", input: true);
        var ready = child.StandardOutput.ReadLineAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        try
        {
            Assert.Equal("ready", (await ready.WaitAsync(TimeSpan.FromSeconds(10)))?.Trim());
            var endpoint = "http://127.0.0.1:12345"; // validation only; no socket is opened
            File.WriteAllText(Path.Combine(root.Path, "swarmcode-connection.json"), JsonSerializer.Serialize(new
            {
                Pid = child.Id, StartedUtcTicks = child.StartTime.ToUniversalTime().Ticks,
                Executable = child.MainModule!.FileName, Endpoint = endpoint,
            }));
            var result = SharedChromeProcess.GetEndpoint(new() { BrowserProfileDirectory = root.Path }, default,
                () => throw new InvalidOperationException("A valid marker must not discover another executable."),
                _ => throw new InvalidOperationException("A valid marker must not launch another process."));
            Assert.Equal(endpoint, result); Assert.False(child.HasExited);
        }
        finally
        {
            child.StandardInput.Close();
            if (!child.WaitForExit(10_000)) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
            await stderr.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task A_live_legacy_personal_app_marker_is_refused_without_reusing_or_killing_the_process()
    {
        using var root = TestTempDirectory.Create("legacy-managed-chrome-marker");
        using var child = StartChild(OperatingSystem.IsWindows() ? "echo ready & set /p WAIT=" : "echo ready; read ignored", input: true);
        try
        {
            Assert.Equal("ready", (await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))?.Trim());
            File.WriteAllText(Path.Combine(root.Path, "swarmcode-connection.json"), JsonSerializer.Serialize(new
            {
                Pid = child.Id, StartedUtcTicks = child.StartTime.ToUniversalTime().Ticks,
                Executable = child.MainModule!.FileName, Endpoint = "http://127.0.0.1:12345"
            }));
            var error = Assert.ThrowsAny<IOException>(() => SharedChromeProcess.GetEndpoint(
                new() { BrowserProfileDirectory = root.Path }, default,
                () => throw new Exception("Do not launch into an occupied profile."),
                _ => throw new Exception("Do not launch into an occupied profile."), _ => false));
            Assert.Contains("older Talavine automation window", error.Message);
            Assert.False(child.HasExited);
        }
        finally
        {
            child.StandardInput.Close();
            if (!child.WaitForExit(10_000)) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
        }
    }

    [Fact]
    public void Cancellation_before_launch_preserves_original_cancellation_and_starts_no_child()
    {
        using var root = TestTempDirectory.Create("managed-chrome-cancel-before-launch");
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        var failure = Assert.Throws<OperationCanceledException>(() => SharedChromeProcess.GetEndpoint(
            new() { BrowserProfileDirectory = root.Path }, cancel.Token,
            () => throw new InvalidOperationException("Cancelled work must not discover Chrome."),
            _ => throw new InvalidOperationException("Cancelled work must not launch Chrome.")));
        Assert.Equal(cancel.Token, failure.CancellationToken);
        Assert.False(File.Exists(Path.Combine(root.Path, "swarmcode-connection.json")));
    }

    [Fact]
    public async Task Cancellation_after_launch_releases_only_the_unregistered_owned_child()
    {
        using var root = TestTempDirectory.Create("managed-chrome-cancel-after-launch");
        using var cancel = new CancellationTokenSource();
        Process? observer = null;
        try
        {
            var failure = Assert.Throws<OperationCanceledException>(() => SharedChromeProcess.GetEndpoint(
                new() { BrowserProfileDirectory = root.Path }, cancel.Token, () => "controlled-child-only", _ =>
                {
                    var child = StartChild(OperatingSystem.IsWindows() ? "set /p WAIT=" : "read ignored", input: true, redirect: false);
                    observer = Process.GetProcessById(child.Id);
                    cancel.Cancel();
                    return child;
                }));
            Assert.Equal(cancel.Token, failure.CancellationToken);
            Assert.NotNull(observer);
            await observer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(observer.HasExited);
            Assert.False(File.Exists(Path.Combine(root.Path, "swarmcode-connection.json")));
        }
        finally
        {
            if (observer is not null)
            {
                try { if (!observer.HasExited) { observer.Kill(entireProcessTree: true); await observer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); } }
                finally { observer.Dispose(); }
            }
        }
    }
    [Fact]
    public async Task Fresh_launch_marker_records_observed_executable_and_reuses_it_without_another_launch()
    {
        using var root = TestTempDirectory.Create("managed-chrome-observed-executable");
        var options = new CodingComputerOptions { BrowserProfileDirectory = root.Path };
        var launches = 0;
        Process? observer = null;
        try
        {
            var endpoint = SharedChromeProcess.GetEndpoint(options, default,
                () => "controlled-launcher-not-the-running-executable", _ =>
                {
                    launches++;
                    var child = StartChild(OperatingSystem.IsWindows()
                        ? "echo ready & ping -n 61 127.0.0.1 >nul" : "echo ready; sleep 60; :");
                    try
                    {
                        // Wait until the shell has finished starting before comparing its
                        // observed image with the marker; /bin/sh may resolve to /bin/bash.
                        Assert.Equal("ready", child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult()?.Trim());
                        observer = Process.GetProcessById(child.Id);
                        File.WriteAllText(Path.Combine(root.Path, "DevToolsActivePort"),
                            "12345\n/devtools/browser/controlled");
                        return child;
                    }
                    catch
                    {
                        try { if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(10_000); } }
                        finally { child.Dispose(); }
                        throw;
                    }
                });
            Assert.Equal("http://127.0.0.1:12345", endpoint);
            Assert.NotNull(observer);
            using var marker = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.Path, "swarmcode-connection.json")));
            Assert.Equal(observer.MainModule!.FileName, marker.RootElement.GetProperty("Executable").GetString());
            Assert.Equal(observer.Id, marker.RootElement.GetProperty("Pid").GetInt32());
            Assert.False(observer.HasExited);

            var reused = SharedChromeProcess.GetEndpoint(options, default,
                () => throw new InvalidOperationException("A matching observed process must not rediscover Chrome."),
                _ => throw new InvalidOperationException("A matching observed process must not launch Chrome."));
            Assert.Equal(endpoint, reused);
            Assert.Equal(1, launches);
            Assert.False(observer.HasExited);
        }
        finally
        {
            if (observer is not null)
            {
                try
                {
                    if (!observer.HasExited) observer.Kill(entireProcessTree: true);
                    await observer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                finally { observer.Dispose(); }
            }
        }
    }

}
