using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwarmCore.Coding;
using SwarmCore.Coding.Tools.BackgroundShell;
using SwarmCore.Abstractions.Processes;

namespace SwarmCode.Hosting.Tests;

public sealed partial class TaskCommandControlTests
{
    private static string FixtureImage => Path.Combine(AppContext.BaseDirectory, "AppRuntimeFixture.exe");
    private static byte[] Input(string text) => Encoding.UTF8.GetBytes(text);

    private static async Task<byte[]> WaitTerminalAsync(ITaskTerminalControl control, TaskCommandBinding binding, string id,
        string text, CancellationToken ct)
    {
        long cursor = 0;
        using var captured = new MemoryStream();
        while (true)
        {
            var read = control.ReadTerminal(binding, id, cursor);
            captured.Write(read.Data);
            cursor = read.NextCursor;
            if (Encoding.UTF8.GetString(captured.GetBuffer(), 0, checked((int)captured.Length)).Contains(text))
                return captured.ToArray();
            if (!read.HasMore && control.ListTerminals(binding).Single(s => s.Id == id).EndedUtc is not null)
                throw new InvalidOperationException($"The console probe exited before reporting its expected result. Read {captured.Length} bytes.");
            if (!read.HasMore) await Task.Delay(30, ct);
        }
    }

    [TerminalFact]
    public async Task Terminal_negotiates_real_console_unicode_ordered_input_resize_and_interrupt()
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "project")).FullName;
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(root);
        var options = new CodingOptions { RepositoryRoot = root };
        await using var services = Services(catalog, new SessionCodingWorkspaceResolver(catalog, Options.Create(options)), options);
        await using var runner = new ConversationRunner(services, task.Id);
        await runner.LoadHistoryAsync();
        var commands = runner.CommandControl!;
        var binding = await commands.ReadBindingAsync();
        var control = (ITaskTerminalControl)commands;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        var session = await control.StartTerminalAsync(binding, 120, 30, ct);
        await control.WriteTerminalAsync(binding, session.Id, Input($"\"{FixtureImage}\" terminal-probe\r"), ct);
        var ready = await WaitTerminalAsync(control, binding, session.Id, "TTY=True;READY", ct);
        Assert.Contains((byte)27, ready);
        await control.ResizeTerminalAsync(binding, session.Id, 90, 24, ct);
        var first = control.WriteTerminalAsync(binding, session.Id, Input("hé"), ct);
        var second = control.WriteTerminalAsync(binding, session.Id, Input("llo世界\r"), ct);
        await Task.WhenAll(first, second);
        await WaitTerminalAsync(control, binding, session.Id, "FRAME=90x24;TEXT=héllo世界;✓", ct);
        await control.WriteTerminalAsync(binding, session.Id, [3], ct);
        await WaitTerminalAsync(control, binding, session.Id, "INTERRUPTED-OK", ct);
        await control.WriteTerminalAsync(binding, session.Id, Input("exit 37\r"), ct);
        while (control.ListTerminals(binding).Single().EndedUtc is null) await Task.Delay(20, ct);
        Assert.Equal(37, control.ListTerminals(binding).Single().ExitCode);
    }

    [TerminalFact]
    public async Task Terminal_sessions_share_admission_but_isolate_shell_state_and_reject_stale_operations()
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "project")).FullName;
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(root);
        var options = new CodingOptions { RepositoryRoot = root };
        await using var services = Services(catalog, new SessionCodingWorkspaceResolver(catalog, Options.Create(options)), options);
        await using var runner = new ConversationRunner(services, task.Id);
        await runner.LoadHistoryAsync();
        var commands = runner.CommandControl!;
        var binding = await commands.ReadBindingAsync();
        var control = (ITaskTerminalControl)commands;
        var manager = services.GetRequiredService<BackgroundShellManager>();
        var admission = services.GetRequiredService<RuntimeWorkAdmission>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        Task<BackgroundShellInfo> starting;
        using (var changing = admission.TryBeginChange(admission.Revision)!)
        {
            starting = control.StartTerminalAsync(binding, 100, 30, ct);
            Assert.False(starting.IsCompleted);
            Assert.False(changing.TryCommit());
        }
        var a = await starting;
        var b = await control.StartTerminalAsync(binding, 100, 30, ct);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => control.WriteTerminalAsync(binding, a.Id, new byte[16385], ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => control.ResizeTerminalAsync(binding, a.Id, 501, 30, ct));
        Assert.Equal(2, manager.RunningCount);
        Assert.Empty(commands.List());
        Assert.Empty(manager.List(task.Id));
        Assert.Throws<InvalidOperationException>(() => manager.Peek(task.Id, a.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ReadAsync(task.Id, a.Id));
        Assert.Throws<InvalidOperationException>(() => manager.Stop(task.Id, a.Id));
        Assert.Throws<InvalidOperationException>(() => commands.Stop(a.Id));
        Assert.Equal(0, manager.StopAll(task.Id));
        await control.WriteTerminalAsync(binding, a.Id, Input("set TERMINAL_SENTINEL=one\r"), ct);
        await control.WriteTerminalAsync(binding, b.Id, Input("set TERMINAL_SENTINEL=two\r"), ct);
        using (runner.BeginTaskMaintenance()) await catalog.SetModelAsync(task.Id, "test", "updated-model");
        Assert.Equal(binding, await commands.ReadBindingAsync(ct));
        Assert.Same(control, runner.CommandControl);
        foreach (var (shell, expected) in new[] { (a, "one"), (b, "two") })
        {
            await control.WriteTerminalAsync(binding, shell.Id, Input("echo state[%TERMINAL_SENTINEL%]\r"), ct);
            await WaitTerminalAsync(control, binding, shell.Id, "state[" + expected + "]", ct);
        }
        foreach (var stale in new[] { binding with { OwnerGeneration = Guid.NewGuid() }, binding with { DirectoryIdentity = "changed" },
                     binding with { TaskId = "other-task" } })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => control.WriteTerminalAsync(stale, a.Id, Input("wrong"), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => control.ResizeTerminalAsync(stale, a.Id, 90, 20, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => control.StopTerminalAsync(stale, a.Id, ct));
            Assert.Throws<InvalidOperationException>(() => control.ReadTerminal(stale, a.Id, 0));
            Assert.Throws<InvalidOperationException>(() => control.RemoveTerminal(stale, a.Id));
        }
        Directory.CreateDirectory(Path.Combine(Tmp, "other"));
        foreach (var shell in new[] { a, b })
            await control.WriteTerminalAsync(binding, shell.Id, Input($"cd /d \"{Path.Combine(Tmp, "other")}\" & echo moved> \"{Path.Combine(Tmp, shell.Id)}\"\r"), ct);
        while (!File.Exists(Path.Combine(Tmp, a.Id)) || !File.Exists(Path.Combine(Tmp, b.Id))) await Task.Delay(20, ct);
        Directory.Move(root, root + "-moved");
        await Assert.ThrowsAnyAsync<Exception>(() => commands.ReadBindingAsync(ct));
        Assert.Equal(2, control.ListTerminals().Count);
        Assert.Equal(BackgroundShellStatus.Stopped, (await control.StopTerminalAsync(binding, a.Id, ct)).Status);
        Assert.True(control.RemoveTerminal(binding, a.Id));
        Assert.True(control.ListTerminals().Single().Info.IsRunning);
        await runner.DisposeAsync();
        Assert.Equal(0, manager.RunningCount);
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.WriteTerminalAsync(binding, b.Id, Input("late"), ct));
    }

    [TerminalFact]
    public async Task Terminal_raw_history_reports_exact_lost_bytes_and_stable_paged_replay()
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "project")).FullName;
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(root);
        var options = new CodingOptions { RepositoryRoot = root };
        await using var services = Services(catalog, new SessionCodingWorkspaceResolver(catalog, Options.Create(options)), options);
        await using var runner = new ConversationRunner(services, task.Id);
        await runner.LoadHistoryAsync();
        var commands = runner.CommandControl!;
        var binding = await commands.ReadBindingAsync();
        var control = (ITaskTerminalControl)commands;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = deadline.Token;
        var session = await control.StartTerminalAsync(binding, 120, 30, ct);
        await control.WriteTerminalAsync(binding, session.Id, Input($"\"{FixtureImage}\" terminal-probe flood & exit 12\r"), ct);
        while (control.ListTerminals().Single().Info.EndedUtc is null) await Task.Delay(20, ct);
        var first = control.ReadTerminal(binding, session.Id, 0);
        Assert.True(first.OmittedBytes > 0);
        Assert.Equal(first.EndCursor - 256 * 1024, first.OmittedBytes);
        Assert.True(first.HasMore);
        Assert.Equal(first.NextCursor, first.OmittedBytes + first.Data.Length);
        var cursor = first.OmittedBytes;
        using var tail = new MemoryStream();
        while (cursor < first.EndCursor)
        {
            var read = control.ReadTerminal(binding, session.Id, cursor);
            Assert.InRange(read.Data.Length, 1, 32768);
            Assert.Equal(0, read.OmittedBytes);
            Assert.Equal(first.EndCursor, read.EndCursor);
            cursor = read.NextCursor;
            tail.Write(read.Data);
        }
        Assert.Contains("FLOOD-DONE", Encoding.UTF8.GetString(tail.ToArray()));
        Assert.Equal(first.Data, control.ReadTerminal(binding, session.Id, 0).Data);
        Assert.Empty(control.ReadTerminal(binding, session.Id, cursor).Data);
    }

    private static async Task<(Process Child, Process Grandchild)> DescendantsAsync(string root, CancellationToken ct)
    {
        var path = Path.Combine(root, "descendants.pid");
        while (!File.Exists(path)) await Task.Delay(20, ct);
        var ids = (await File.ReadAllTextAsync(path, ct)).Split(' ').Select(int.Parse).ToArray();
        return (Process.GetProcessById(ids[0]), Process.GetProcessById(ids[1]));
    }

    [TerminalTheory]
    [InlineData("stop")]
    [InlineData("exit")]
    [InlineData("owner-close")]
    public async Task Terminal_cleanup_joins_exact_descendants_before_publishing_final_state(string reason)
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "project")).FullName;
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(root);
        var options = new CodingOptions { RepositoryRoot = root };
        await using var services = Services(catalog, new SessionCodingWorkspaceResolver(catalog, Options.Create(options)), options);
        await using var runner = new ConversationRunner(services, task.Id);
        await runner.LoadHistoryAsync();
        var control = (ITaskTerminalControl)runner.CommandControl!;
        var binding = await runner.CommandControl!.ReadBindingAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        var shell = await control.StartTerminalAsync(binding, 100, 30, ct);
        await control.WriteTerminalAsync(binding, shell.Id, Input($"start \"\" /b \"{FixtureImage}\" terminal-descendant\r"), ct);
        var descendants = await DescendantsAsync(root, ct);
        using var child = descendants.Child;
        using var grandchild = descendants.Grandchild;
        Assert.False(child.HasExited);
        Assert.False(grandchild.HasExited);
        if (reason == "stop") Assert.Equal(BackgroundShellStatus.Stopped, (await control.StopTerminalAsync(binding, shell.Id, ct)).Status);
        else if (reason == "exit")
        {
            await control.WriteTerminalAsync(binding, shell.Id, Input("exit 23\r"), ct);
            while (control.ListTerminals(binding).Single().EndedUtc is null) await Task.Delay(10, ct);
            Assert.Equal(23, control.ListTerminals(binding).Single().ExitCode);
        }
        else
        {
            await runner.DisposeAsync().AsTask().WaitAsync(ct);
            await using var successor = new ConversationRunner(services, task.Id);
        }
        Assert.True(child.HasExited && grandchild.HasExited);
    }

    [TerminalFact]
    public async Task Terminal_job_query_fault_and_delayed_proof_keep_owner_while_the_next_terminal_stops()
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "project")).FullName;
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(root);
        var options = new CodingOptions { RepositoryRoot = root };
        await using var services = Services(catalog, new SessionCodingWorkspaceResolver(catalog, Options.Create(options)), options);
        await using var runner = new ConversationRunner(services, task.Id);
        await runner.LoadHistoryAsync();
        var commands = runner.CommandControl!;
        var control = (ITaskTerminalControl)commands;
        var binding = await commands.ReadBindingAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        var a = await control.StartTerminalAsync(binding, 100, 30, ct);
        var b = await control.StartTerminalAsync(binding, 100, 30, ct);
        await control.WriteTerminalAsync(binding, b.Id, Input($"\"{FixtureImage}\" terminal-descendant\r"), ct);
        var pair = await DescendantsAsync(root, ct);
        using var child = pair.Child;
        using var grandchild = pair.Grandchild;
        var manager = services.GetRequiredService<BackgroundShellManager>();
        using var release = new ManualResetEventSlim();
        int heldPid = 0, observations = 0;
        ChildProcessLifetimeContainment.DelayEmptyJobForTests.Value = pid =>
        {
            Interlocked.CompareExchange(ref heldPid, pid, 0);
            if (pid != heldPid) return false;
            if (Interlocked.Increment(ref observations) == 1) throw new IOException("Synthetic job query failure.");
            return !release.IsSet;
        };
        try
        {
            var pending = await control.StopTerminalAsync(binding, a.Id, ct);
            Assert.Equal(BackgroundShellStatus.CleanupPending, pending.Status);
            Assert.Null(pending.EndedUtc);
            Assert.True(Volatile.Read(ref observations) > 1);
            Assert.Equal(2, manager.RunningCount);
            Assert.Throws<InvalidOperationException>(() => control.RemoveTerminal(binding, a.Id));
            await Assert.ThrowsAsync<InvalidOperationException>(() => control.WriteTerminalAsync(binding, a.Id, Input("late"), ct));
            var closing = runner.DisposeAsync().AsTask();
            await Task.WhenAll(child.WaitForExitAsync(ct), grandchild.WaitForExitAsync(ct));
            while (manager.RunningCount != 1) await Task.Delay(10, ct);
            Assert.False(closing.IsCompleted);
            Assert.Throws<TaskOwnedElsewhereException>(() => new ConversationRunner(services, task.Id));
            release.Set();
            await closing.WaitAsync(ct);
            Assert.Equal(0, manager.RunningCount);
            await using var successor = new ConversationRunner(services, task.Id);
            await successor.LoadHistoryAsync(ct);
            Assert.Empty(((ITaskTerminalControl)successor.CommandControl!).ListTerminals());
        }
        finally
        {
            release.Set();
            ChildProcessLifetimeContainment.DelayEmptyJobForTests.Value = null;
            await runner.DisposeAsync().AsTask().WaitAsync(ct);
        }
    }

    [TerminalFact]
    public async Task Terminal_display_failure_is_reported_after_containment_is_verified()
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c echo fixture")
            { WorkingDirectory = Tmp };
        using var terminal = WindowsPseudoConsole.CreateSuspended(start, "terminal-display-" + Guid.NewGuid().ToString("N"), 100, 30,
            (_, _) => { signal.TrySetResult(); throw new IOException("Synthetic reader failure."); });
        terminal.Resume();
        await signal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        terminal.Dispose();
        Assert.True(terminal.OutputIncomplete);
    }

    [TerminalFact]
    public async Task Terminal_crashing_only_the_host_kills_nested_processes_and_allows_recovery()
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "project")).FullName;
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(root);
        var start = new ProcessStartInfo(FixtureImage)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var arg in new[] { "terminal-owner", Paths.RootDirectory, task.Id }) start.ArgumentList.Add(arg);
        start.Environment["TERMINAL_TEST_DEVELOPER"] = "keep";
        start.Environment["SWARMCODE_HOST_TOOLS_ATTEMPT"] = "synthetic-private-capability";
        using var host = Process.Start(start)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        try
        {
            var ready = await host.StandardOutput.ReadLineAsync(ct);
            Assert.True(ready == "terminal-ready", ready ?? await host.StandardError.ReadToEndAsync(ct));
            await host.StandardInput.WriteLineAsync($"\"{FixtureImage}\" terminal-descendant");
            var descendants = await DescendantsAsync(root, ct);
            using var child = descendants.Child;
            using var grandchild = descendants.Grandchild;
            Assert.Equal("filtered", await File.ReadAllTextAsync(Path.Combine(root, "environment-check.txt"), ct));
            Assert.False(child.HasExited);
            Assert.False(grandchild.HasExited);
            var options = new CodingOptions { RepositoryRoot = root };
            await using var services = Services(catalog, new SessionCodingWorkspaceResolver(catalog, Options.Create(options)), options);
            Assert.Throws<TaskOwnedElsewhereException>(() => new ConversationRunner(services, task.Id));
            host.Kill(entireProcessTree: false);
            await host.WaitForExitAsync(ct);
            await Task.WhenAll(child.WaitForExitAsync(ct), grandchild.WaitForExitAsync(ct));
            var ownership = new BackgroundShellOwnership(Paths.RootDirectory);
            Assert.True(await ownership.PreviousWorkersStoppedAsync(task.Id, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, ct));
            await using var successor = new ConversationRunner(services, task.Id);
            await successor.LoadHistoryAsync(ct);
            Assert.Empty(((ITaskTerminalControl)successor.CommandControl!).ListTerminals());
        }
        finally
        {
            if (!host.HasExited) { host.Kill(entireProcessTree: true); await host.WaitForExitAsync(); }
        }
    }

    [TerminalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Terminal_suspended_creation_rechecks_checkout_and_owner_before_resume(bool closeOwner)
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "project")).FullName;
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(root);
        var options = new CodingOptions { RepositoryRoot = root };
        var resolver = new PausedResolver(new SessionCodingWorkspaceResolver(catalog, Options.Create(options)));
        await using var services = Services(catalog, resolver, options);
        await using var runner = new ConversationRunner(services, task.Id);
        await runner.LoadHistoryAsync();
        var commands = runner.CommandControl!;
        var control = (ITaskTerminalControl)commands;
        var binding = await commands.ReadBindingAsync();
        var manager = services.GetRequiredService<BackgroundShellManager>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        resolver.CallsBeforePause = 1;
        resolver.PauseNext = true;
        var starting = control.StartTerminalAsync(binding, 100, 30, ct);
        await resolver.Entered.Task.WaitAsync(ct);
        try
        {
            var suspended = Assert.Single(control.ListTerminals());
            Assert.Equal(1, manager.RunningCount);
            await Assert.ThrowsAsync<InvalidOperationException>(() => control.WriteTerminalAsync(binding, suspended.Info.Id, Input("exit 42\r"), ct));
            var closing = closeOwner ? runner.DisposeAsync().AsTask() : null;
            if (closing is not null)
            {
                Assert.False(closing.IsCompleted);
                Assert.Throws<TaskOwnedElsewhereException>(() => new ConversationRunner(services, task.Id));
            }
            else
            {
                // Windows pins a process's current directory against rename. Its recorded birth time
                // is another part of the physical binding and can change while that handle is held.
                Directory.SetCreationTimeUtc(root, Directory.GetCreationTimeUtc(root).AddMinutes(-4));
            }
            resolver.Release.TrySetResult();
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => starting);
            if (closing is not null) await closing.WaitAsync(ct);
            Assert.Equal(0, manager.RunningCount);
        }
        finally { resolver.Release.TrySetResult(); }
    }
}

internal sealed class TerminalFactAttribute : FactAttribute
{
    public TerminalFactAttribute()
    {
        if (!WindowsPseudoConsole.IsSupported) Skip = "Requires x64 Windows with ConPTY.";
    }
}

internal sealed class TerminalTheoryAttribute : TheoryAttribute
{
    public TerminalTheoryAttribute()
    {
        if (!WindowsPseudoConsole.IsSupported) Skip = "Requires x64 Windows with ConPTY.";
    }
}
