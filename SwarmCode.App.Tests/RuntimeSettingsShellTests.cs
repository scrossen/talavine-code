using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Settings;
using SwarmCode.Hosting.Tests;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace SwarmCode.App.Tests;

public sealed class RuntimeSettingsShellTests
{
    [Fact]
    public async Task Saving_settings_preserves_the_exact_workspace_and_child_until_the_child_finishes()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("runtime-settings-shell");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        await File.WriteAllTextAsync(paths.UserConfigPath, """
            {"Coding":{"SelfImprovement":{"Enabled":false}},"CodingLanes":{"Lanes":[{"Name":"test","Provider":"Ollama","Model":"fixture"}]}}
            """);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        BackgroundShellManager? shells = null;
        try
        {
            Assert.True(await state.OpenWorkspaceAsync(scratch.Path, deadline.Token), state.LastError);
            var session = await state.NewSessionAsync(deadline.Token);
            var original = state.Workspace!;
            shells = original.Services.GetRequiredService<BackgroundShellManager>();
            var release = Path.Combine(scratch.Path, "release child");
            var shell = await shells.StartAsync(session.Id, ChildCommand(release), scratch.Path, "settings-reload-child", deadline.Token);
            var ready = await shells.ReadAsync(session.Id, shell.Id, "reload-pid=[0-9]+", 5, deadline.Token);
            Assert.True(ready.PatternMatched, ready.Output);
            var pid = int.Parse(Regex.Match(ready.Output, "reload-pid=([0-9]+)").Groups[1].Value);
            using var child = Process.GetProcessById(pid);
            var started = child.StartTime.ToUniversalTime();
            Console.WriteLine($"RUNTIME_RELOAD_CHILD_READY pid={pid} started={started:O}");
            var transitioned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var transitions = 0;
            state.Workspaces.Changed += () =>
            {
                if (!ReferenceEquals(original, state.Workspace))
                {
                    Interlocked.Increment(ref transitions);
                    transitioned.TrySetResult();
                }
            };
            var activation = original.Services.GetRequiredService<SettingsActivation>();
            for (var i = 0; i < 20; i++)
                if (i % 2 == 0) activation.RequestReload();
                else Assert.True(await state.ReloadWorkspaceAsync());
            await Task.WhenAll(Enumerable.Range(0, 128).Select(_ => Task.Run(activation.RequestReload)));
            Assert.True(state.RuntimeSettingsReloadPending);
            // A premature replacement is observable immediately; allow the real asynchronous
            // host to attempt it, rather than claiming survival from a single synchronous read.
            await Task.WhenAny(transitioned.Task, Task.Delay(TimeSpan.FromSeconds(1), deadline.Token));
            Assert.Same(original, state.Workspace);
            Assert.False(child.HasExited);
            Assert.Equal(started, child.StartTime.ToUniversalTime());
            Assert.Single(shells.List(session.Id), s => s.Id == shell.Id && s.IsRunning);
            Assert.Equal(0, Volatile.Read(ref transitions));
            Assert.Equal(session.Id, state.Preferences.Current.LastSessionId);
            var exitRead = shells.ReadAsync(session.Id, shell.Id, waitSeconds: 15, ct: deadline.Token);
            await File.WriteAllTextAsync(release, "complete", deadline.Token);
            await child.WaitForExitAsync(deadline.Token);
            var completed = await exitRead;
            Assert.Equal(BackgroundShellStatus.Exited, completed.Shell.Status);
            Assert.Equal(0, completed.Shell.ExitCode);
            await transitioned.Task.WaitAsync(TimeSpan.FromSeconds(15), deadline.Token);
            await Task.Delay(150, deadline.Token);
            Assert.NotSame(original, state.Workspace);
            Assert.Equal(1, Volatile.Read(ref transitions));
            Assert.Equal(session.Id, state.Preferences.Current.LastSessionId);
            Console.WriteLine($"RUNTIME_RELOAD_CHILD pid={pid} started={started:O} exit={completed.Shell.ExitCode} transitions={transitions}");
        }
        finally
        {
            if (shells is not null) await Task.Run(() => shells.StopAll(state.Preferences.Current.LastSessionId ?? ""));
            await state.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            using var pool = new SqliteConnection($"Data Source={Path.Combine(paths.RootDirectory, "services.db")}");
            SqliteConnection.ClearPool(pool);
        }
    }

    internal static string ChildCommand(string release, bool output = false)
    {
        if (OperatingSystem.IsWindows())
        {
            var script = $"Write-Output ('reload-pid=' + $PID); $until=[DateTime]::UtcNow.AddSeconds(60); while (!(Test-Path -LiteralPath '{release.Replace("'", "''")}') -and [DateTime]::UtcNow -lt $until) {{ {(output ? "Write-Output output-tick;" : "")} Start-Sleep -Milliseconds 50 }}; if (!(Test-Path -LiteralPath '{release.Replace("'", "''")}')) {{ exit 77 }}";
            return $"\"{Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")}\" -NoLogo -NoProfile -NonInteractive -EncodedCommand {Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script))}";
        }
        var quoted = "'" + release.Replace("'", "'\"'\"'") + "'";
        return $"echo reload-pid=$$; i=0; while [ ! -f {quoted} ] && [ \"$i\" -lt 600 ]; do {(output ? "echo output-tick;" : "")} /bin/sleep 0.1; i=$((i+1)); done; [ -f {quoted} ] || exit 77";
    }
}
