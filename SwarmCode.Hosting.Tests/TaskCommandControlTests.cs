using System.Text.Json;
using System.Text.Json.Nodes;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Tools.BackgroundShell;
using SwarmCore.Testing;

namespace SwarmCode.Hosting.Tests;

public sealed partial class TaskCommandControlTests : TempDirTest
{
    private static string Sleep => OperatingSystem.IsWindows()
        ? $"\"{Path.Combine(Environment.SystemDirectory, "PING.EXE")}\" -n 61 127.0.0.1 >nul" : "sleep 60";
    private static string ExactOutput => OperatingSystem.IsWindows() ? "type marker.txt & " + Sleep : "cat marker.txt; " + Sleep;

    private ServiceProvider Services(WorkspaceSessionCatalog catalog, ICodingWorkspaceResolver resolver, CodingOptions options,
        ILoggerProvider? log = null, SwarmCore.Services.Abstractions.ICredentialStore? credentials = null)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(Paths).AddSingleton(catalog)
            .AddSingleton<FileTaskOwnership>().AddSingleton<IConversationStore, FileConversationStore>()
            .AddSingleton<RuntimeWorkAdmission>().AddSingleton(resolver).AddSingleton(Options.Create(options));
        services.AddSwarmCoreBackgroundShell();
        if (credentials is not null) services.AddSingleton(credentials).AddSingleton<AttachmentStore>()
            .AddSingleton<SwarmCore.Coding.Routing.ICodingTestReportArtifacts>(sp => sp.GetRequiredService<AttachmentStore>());
        if (log is not null) services.AddLogging(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(log));
        return services.BuildServiceProvider();
    }

    [WindowsFact]
    public async Task Natural_exit_keeps_ownership_until_its_last_descendant_is_stopped()
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "project")).FullName;
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(root);
        var options = new CodingOptions { RepositoryRoot = root };
        using var trace = new PausedContainmentTrace();
        await using var services = Services(catalog, new SessionCodingWorkspaceResolver(catalog, Options.Create(options)), options, trace);
        await using var runner = new ConversationRunner(services, task.Id);
        await runner.LoadHistoryAsync();
        var control = runner.CommandControl!;
        var parent = Path.Combine(root, "parent.cmd");
        var pidFile = Path.Combine(root, "child.pid");
        var exitParent = Path.Combine(root, "exit-parent.txt");
        await File.WriteAllLinesAsync(parent, [
            "@echo off",
            """start "" /b "%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command "[IO.File]::WriteAllText('child.pid',[string]$PID); Start-Sleep -Seconds 90" """.TrimEnd(),
            ":again",
            "if exist exit-parent.txt exit /b 0",
            "\"%SystemRoot%\\System32\\ping.exe\" -n 2 127.0.0.1 >nul",
            "goto again",
        ]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var shell = await control.StartAsync(await control.ReadBindingAsync(), "call parent.cmd");
            int pid;
            while (!File.Exists(pidFile) || !int.TryParse(await File.ReadAllTextAsync(pidFile, deadline.Token), out pid))
                await Task.Delay(25, deadline.Token);
            using var descendant = Process.GetProcessById(pid);
            trace.ShellId = shell.Id;
            await File.WriteAllTextAsync(exitParent, "go", deadline.Token);
            await trace.Entered.Task.WaitAsync(deadline.Token);
            Assert.False(descendant.HasExited);
            var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stop = Task.Factory.StartNew(() =>
            {
                stopping.TrySetResult();
                return services.GetRequiredService<BackgroundShellManager>().StopForTask(task.Id, shell.Id);
            }, default, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await stopping.Task.WaitAsync(deadline.Token);
            Assert.NotSame(stop, await Task.WhenAny(stop, Task.Delay(300, deadline.Token)));
            var closing = runner.DisposeAsync().AsTask();
            Assert.NotSame(closing, await Task.WhenAny(closing, Task.Delay(300, deadline.Token)));
            Assert.Throws<TaskOwnedElsewhereException>(() => new ConversationRunner(services, task.Id));
            trace.Release.Set();
            Assert.Equal(BackgroundShellStatus.Exited, (await stop.WaitAsync(deadline.Token)).Status);
            await closing.WaitAsync(deadline.Token);
            await using var successor = new ConversationRunner(services, task.Id);
            Assert.True(descendant.HasExited, "The exact descendant must stop before its successor can own this task.");
        }
        finally { trace.Release.Set(); }
    }

    private sealed class PausedContainmentTrace : ILoggerProvider, ILogger
    {
        public string? ShellId;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public bool IsEnabled(LogLevel level) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            if (ShellId is { } shell && format(state, error) == "Releasing background shell containment for " + shell)
            {
                Entered.TrySetResult();
                Release.Wait(TimeSpan.FromSeconds(20));
            }
        }
        public void Dispose() => Release.Dispose();
    }

    [GitFact]
    public async Task Concurrent_same_name_checkouts_keep_their_own_output_across_model_changes_and_refuse_rebound_checkout()
    {
        var primary = Directory.CreateDirectory(Path.Combine(Tmp, "primary")).FullName;
        TestGit.InitRepository(primary);
        File.WriteAllText(Path.Combine(primary, "tracked.txt"), "baseline");
        TestGit.RunChecked(primary, "add", "tracked.txt");
        TestGit.RunChecked(primary, "commit", "-m", "baseline");
        var catalog = new WorkspaceSessionCatalog(Paths);
        var options = new CodingOptions { RepositoryRoot = primary };
        var resolver = new SessionCodingWorkspaceResolver(catalog, Options.Create(options));
        await using var services = Services(catalog, resolver, options);
        async Task<WorkspaceSessionInfo> CreateAsync(string name)
        {
            var parent = Directory.CreateDirectory(Path.Combine(Tmp, name)).FullName;
            var root = Path.Combine(parent, "checkout");
            TestGit.RunChecked(primary, "worktree", "add", "-b", name, root);
            File.WriteAllText(Path.Combine(root, "marker.txt"), name + Environment.NewLine);
            var choices = await TaskWorktrees.ListAsync(primary);
            var checkout = Assert.Single(choices.Borrowable, b => b.Ref == "refs/heads/" + name);
            return await new TaskWorkspaceService(catalog, Paths).CreateAsync(choices, null, checkout, null, null, false);
        }
        var first = await CreateAsync("one");
        var second = await CreateAsync("two");
        await using var one = new ConversationRunner(services, first.Id);
        await using var two = new ConversationRunner(services, second.Id);
        await one.LoadHistoryAsync();
        await two.LoadHistoryAsync();
        var a = Assert.IsAssignableFrom<ITaskCommandControl>(one.CommandControl);
        var b = Assert.IsAssignableFrom<ITaskCommandControl>(two.CommandControl);
        var selectedA = await a.ReadBindingAsync();
        var selectedB = await b.ReadBindingAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => b.StartAsync(selectedA, "echo wrong>wrong.txt"));
        Assert.Empty(b.List());
        var aRun = await a.StartAsync(selectedA, ExactOutput);
        var bRun = await b.StartAsync(selectedB, ExactOutput);
        Assert.NotEqual(aRun.Id, bRun.Id);
        using (one.BeginTaskMaintenance()) await catalog.SetModelAsync(first.Id, "test", "model-two");
        Assert.Same(a, one.CommandControl);
        Assert.Equal(selectedA, await a.ReadBindingAsync());
        async Task CheckAsync(ITaskCommandControl control, BackgroundShellInfo run, string marker)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while ((await control.ReadOutputAsync(run.Id, marker, deadline.Token)).MatchCount == 0) await Task.Delay(20, deadline.Token);
            Assert.Equal(run.Id, Assert.Single(control.List()).Id);
            Assert.True(Assert.Single(control.List()).IsRunning);
        }
        await CheckAsync(a, aRun, "one");
        await CheckAsync(b, bRun, "two");
        Assert.Throws<InvalidOperationException>(() => a.Stop(bRun.Id));
        TestGit.RunChecked(selectedA.WorkingDirectory, "switch", "-c", "rebound");
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => a.StartAsync(selectedA, "echo wrong>wrong.txt"));
        Assert.False(File.Exists(Path.Combine(selectedA.WorkingDirectory, "wrong.txt")));
        Assert.Equal(BackgroundShellStatus.Stopped, a.Stop(aRun.Id).Status);
        Assert.True(a.Remove(aRun.Id));
        Assert.True(Assert.Single(b.List()).IsRunning);
        Assert.False(File.Exists(Path.Combine(primary, "wrong.txt")));
    }

    [Fact]
    public async Task Same_path_replacement_deleted_task_and_repository_deny_each_refuse_launch()
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "workspace")).FullName;
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(root);
        var options = new CodingOptions { RepositoryRoot = root };
        await using var services = Services(catalog, new SessionCodingWorkspaceResolver(catalog, Options.Create(options)), options);
        await using var runner = new ConversationRunner(services, task.Id);
        await runner.LoadHistoryAsync();
        var control = runner.CommandControl!;
        var old = await control.ReadBindingAsync();
        Directory.Move(root, root + "-old");
        Directory.CreateDirectory(root);
        const string command = "echo wrong>wrong.txt";
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.StartAsync(old, command));
        var current = await control.ReadBindingAsync();
        var repoSettings = Directory.CreateDirectory(Path.Combine(root, ".claude")).FullName;
        var rules = Path.Combine(repoSettings, "settings.json");
        await File.WriteAllTextAsync(rules, """{"permissions":{"deny":["shell.background.start"]}}""");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => control.StartAsync(current, command));
        Assert.Contains("Permission rules", refused.Message);
        File.Delete(rules);
        using (runner.BeginTaskMaintenance()) await catalog.DeleteAsync(task.Id);
        var deleted = await Assert.ThrowsAsync<InvalidOperationException>(() => control.StartAsync(current, command));
        Assert.Contains("deleted", deleted.Message);
        Assert.Empty(control.List());
        Assert.False(File.Exists(Path.Combine(root, "wrong.txt")));
    }

    [Fact]
    public async Task Closing_owner_waits_for_admission_and_drains_both_kinds_before_lease_release()
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "project")).FullName;
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(root);
        var options = new CodingOptions { RepositoryRoot = root };
        var resolver = new PausedResolver(new SessionCodingWorkspaceResolver(catalog, Options.Create(options)));
        await using var services = Services(catalog, resolver, options);
        await using var runner = new ConversationRunner(services, task.Id);
        await runner.LoadHistoryAsync();
        var control = runner.CommandControl!;
        var binding = await control.ReadBindingAsync();
        var manager = services.GetRequiredService<BackgroundShellManager>();
        var admission = services.GetRequiredService<RuntimeWorkAdmission>();
        await control.StartAsync(binding, Sleep);
        await manager.StartAsync(task.Id, Sleep, root);
        resolver.PauseNext = true;
        var starting = control.StartAsync(binding, "echo wrong>wrong.txt");
        await resolver.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.True(admission.HasReservations);
            Assert.Null(admission.TryBeginChange(admission.Revision));
            var closing = runner.DisposeAsync().AsTask();
            Assert.False(closing.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => control.StartAsync(binding, Sleep));
            Assert.Throws<TaskOwnedElsewhereException>(() => new ConversationRunner(services, task.Id));
            resolver.Release.TrySetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => starting);
            await closing.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Empty(manager.ListForTask(task.Id));
            Assert.Equal(0, manager.RunningCount);
            await using var reopened = new ConversationRunner(services, task.Id);
            await reopened.LoadHistoryAsync();
            Assert.Empty(reopened.CommandControl!.List());
            await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.CommandControl.StartAsync(binding, "echo wrong>wrong.txt"));
            Assert.False(File.Exists(Path.Combine(root, "wrong.txt")));
        }
        finally { resolver.Release.TrySetResult(); }
    }

    [GitFact]
    public async Task Interrupted_integration_blocks_launch_but_keeps_stop_available()
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "project")).FullName;
        TestGit.InitRepository(root);
        TestGit.RunChecked(root, "commit", "--allow-empty", "-m", "baseline");
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(root);
        var options = new CodingOptions { RepositoryRoot = root };
        await using var services = Services(catalog, new SessionCodingWorkspaceResolver(catalog, Options.Create(options)), options);
        await using var runner = new ConversationRunner(services, task.Id);
        await runner.LoadHistoryAsync();
        var control = runner.CommandControl!;
        var before = await control.ReadBindingAsync();
        var running = await control.StartAsync(before, Sleep);
        var binding = await TaskWorktrees.UseLocalAsync(await TaskWorktrees.ListAsync(root));
        var review = await TaskWorktrees.ReviewAsync(binding);
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(Paths.SessionIndexPath))!.AsObject();
        doc["pendingTaskIntegrations"] = JsonSerializer.SerializeToNode(new[]
        {
            new { TaskId = task.Id, Binding = binding, Reviewed = review, OperationId = Guid.NewGuid().ToString("N") },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await File.WriteAllTextAsync(Paths.SessionIndexPath, doc.ToJsonString());
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => control.ReadBindingAsync());
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => control.StartAsync(before, "echo wrong>wrong.txt"));
        Assert.Equal(BackgroundShellStatus.Stopped, control.Stop(running.Id).Status);
        Assert.False(File.Exists(Path.Combine(root, "wrong.txt")));
    }

    [Fact]
    public async Task Waiting_command_vetoes_a_prepared_settings_change_and_retires_with_a_committed_owner()
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "project")).FullName;
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(root);
        var options = new CodingOptions { RepositoryRoot = root };
        await using var services = Services(catalog, new SessionCodingWorkspaceResolver(catalog, Options.Create(options)), options);
        await using var runner = new ConversationRunner(services, task.Id);
        await runner.LoadHistoryAsync();
        var control = runner.CommandControl!;
        var binding = await control.ReadBindingAsync();
        var work = services.GetRequiredService<RuntimeWorkAdmission>();
        Task<BackgroundShellInfo> start;
        using (var preparing = work.TryBeginChange(work.Revision)!)
        {
            start = control.StartAsync(binding, Sleep);
            Assert.False(start.IsCompleted);
            Assert.False(preparing.TryCommit());
        }
        var shell = await start.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(shell.IsRunning);
        control.Stop(shell.Id);
        using var replacing = work.TryBeginChange(work.Revision)!;
        Assert.True(replacing.TryCommit());
        var late = control.StartAsync(binding, "echo wrong>wrong.txt");
        Assert.False(late.IsCompleted);
        await runner.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => late);
        Assert.False(File.Exists(Path.Combine(root, "wrong.txt")));
    }

    private sealed class PausedResolver(ICodingWorkspaceResolver inner) : ICodingWorkspaceResolver
    {
        public volatile bool PauseNext;
        public int CallsBeforePause;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<CodingWorkspace?> ResolveAsync(string id, CancellationToken ct)
        {
            if (PauseNext && CallsBeforePause-- <= 0)
            {
                PauseNext = false;
                Entered.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }
            return await inner.ResolveAsync(id, ct);
        }
    }
}
