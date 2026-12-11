using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using SwarmCode.Hosting.Agents;
using SwarmCode.Ui;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Abstractions.Scheduling;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding.Tools.BackgroundShell;
using SwarmCore.Testing;

namespace SwarmCode.Hosting.Tests;

public sealed class TaskOwnershipTests : TempDirTest
{
    private ServiceProvider Services() => new ServiceCollection().AddLogging().AddSingleton(Paths)
        .AddSingleton<FileTaskOwnership>().AddSingleton<FileConversationJobStore>().AddSingleton<FileAgentSessionStore>()
        .AddSingleton<IAgentSessionStore, FileAgentSessionStore>()
        .AddSingleton<IConversationStore, FileConversationStore>().AddSingleton<IPendingToolCallJournal, FilePendingToolCallJournal>()
        .BuildServiceProvider();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Separate_host_observes_without_dispatch_and_reconciles_the_owner_exit(bool crash)
    {
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(Tmp, "Shared task");
        await using var services = Services();
        var store = services.GetRequiredService<FileAgentSessionStore>();
        Assert.Empty(await store.LoadAsync(task.Id)); // Retain a warm, stale cache in this process.
        var effective = services.GetRequiredService<IAgentSessionStore>();
        Assert.Empty(await effective.LoadAsync(task.Id));
        var start = new ProcessStartInfo(Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(),
            "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet")))
        { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in new[] { "exec", "--runtimeconfig", Path.Combine(AppContext.BaseDirectory, "SwarmCode.Hosting.Tests.runtimeconfig.json"),
            "--depsfile", Path.Combine(AppContext.BaseDirectory, "SwarmCode.Hosting.Tests.deps.json"),
            typeof(AppRuntimeFixture.Program).Assembly.Location, "task-owner", Paths.RootDirectory, task.Id })
            start.ArgumentList.Add(arg);
        using var child = Process.Start(start)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var ready = await child.StandardOutput.ReadLineAsync(deadline.Token);
            Assert.True(ready == "tool-started", ready ?? await child.StandardError.ReadToEndAsync(deadline.Token));
            var jobPath = Path.Combine(Paths.SessionsDirectory, "jobs", task.Id + ".json");
            var before = File.ReadAllBytes(jobPath);
            Assert.Equal("Last saved while running", TaskObservation.Read(Paths, task.Id).State);
            Assert.Equal(before, File.ReadAllBytes(jobPath));
            await using var pool = new ConversationRunnerPool(services);
            await Assert.ThrowsAsync<TaskOwnedElsewhereException>(() => pool.GetRunnerAsync(task.Id));
            using var cli = new TurnRunner(null!, null!, null) { Services = services };
            await Assert.ThrowsAsync<TaskOwnedElsewhereException>(() => cli.SelectTaskAsync(task.Id));
            await Assert.ThrowsAsync<TaskOwnedElsewhereException>(() => catalog.DeleteAsync(task.Id));
            var jobs = services.GetRequiredService<FileConversationJobStore>();
            Assert.Throws<TaskOwnedElsewhereException>(() => jobs.Save(task.Id, new()));
            using (services.GetRequiredService<FileTaskOwnership>().Open("independent", services)) { }
            Assert.Equal(before, File.ReadAllBytes(jobPath));
            if (crash) child.Kill(entireProcessTree: true);
            else await child.StandardInput.WriteLineAsync("finish");
            await child.WaitForExitAsync(deadline.Token);
            if (crash)
            {
                // Process exit can be observed before its exclusive file handle is released.
                var leasePath = Path.Combine(Paths.SessionsDirectory, "owners", task.Id + ".lock");
                while (true)
                {
                    using var released = ExclusiveFileLease.TryAcquire(leasePath);
                    if (released is not null) break;
                    await Task.Delay(25, deadline.Token);
                }
                await Assert.ThrowsAsync<TaskRecoveryRequiredException>(() => pool.GetRunnerAsync(task.Id));
                await Assert.ThrowsAsync<TaskRecoveryRequiredException>(() => cli.SelectTaskAsync(task.Id));
                using var retry = services.GetRequiredService<FileTaskOwnership>().Open(task.Id, services);
                Assert.Single(await store.LoadAsync(task.Id));
                Assert.Single(await effective.LoadAsync(task.Id));
            }
            else
            {
                Assert.Equal(0, child.ExitCode);
                Assert.Equal("Completed", TaskObservation.Read(Paths, task.Id).State);
                await cli.SelectTaskAsync(task.Id);
                Assert.Equal(2, (await store.LoadAsync(task.Id)).Count);
                Assert.Equal(2, (await effective.LoadAsync(task.Id)).Count);
                Assert.Contains("Saved tool receipt.", TaskObservation.Read(Paths, task.Id).Entries.Select(e => e.Text));
            }
            Assert.Equal(["write"], File.ReadAllLines(Path.Combine(Paths.RootDirectory, "effects.txt")));
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
        }
    }

    [Fact]
    public async Task Retired_generation_and_late_saves_cannot_restore_deleted_task()
    {
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(Tmp, "Delete");
        var owners = new FileTaskOwnership(Paths);
        using var first = owners.Acquire(task.Id);
        var firstGeneration = first.Generation;
        first.Dispose();
        using (var next = owners.Acquire(task.Id))
        using (owners.Bind(next))
        {
            Assert.NotEqual(firstGeneration, next.Generation);
            Assert.Throws<ObjectDisposedException>(() => owners.Bind(first));
            await catalog.DeleteAsync(task.Id);
        }
        var jobs = new FileConversationJobStore(Paths);
        Assert.Throws<InvalidOperationException>(() => jobs.Save(task.Id, new()));
        Assert.Throws<InvalidOperationException>(() => new FileTranscriptJournal(Paths).Append(task.Id, new NoticeEntry { Kind = NoticeKind.Info, Text = "late" }));
        Assert.Null(jobs.Load(task.Id));
        Assert.Null(await catalog.ObserveAsync(task.Id));
    }

    [Fact]
    public async Task Direct_controls_before_recovery_preserve_the_saved_job_queue_and_started_tool()
    {
        var id = (await new WorkspaceSessionCatalog(Paths).CreateAsync(Tmp, "Unsettled write")).Id;
        await using var services = Services();
        var owners = services.GetRequiredService<FileTaskOwnership>();
        var jobs = services.GetRequiredService<FileConversationJobStore>();
        var pending = services.GetRequiredService<IPendingToolCallJournal>();
        using (var previous = owners.Acquire(id))
        using (owners.Bind(previous))
        {
            jobs.Save(id, new() { State = "Running", Request = "original request", Queue = [new("saved follow-up", null, false, null)] });
            await pending.RecordRequestedAsync(id, [new("call", "fixture.write", "{}", SwarmCore.Agent.Catalog.ToolSideEffect.WritesLocal, DateTimeOffset.UtcNow)]);
            await pending.RecordStartedAsync(id, "call");
        }
        var path = Path.Combine(Paths.SessionsDirectory, "jobs", id + ".json");
        var before = File.ReadAllBytes(path);
        await using var runner = new ConversationRunner(services, id);
        Assert.False(runner.TrySend("replacement", null));
        Assert.False(await runner.EnqueueAsync("new follow-up", null));
        await runner.ResumeQueueAsync();
        runner.ClearTranscript();
        await Assert.ThrowsAsync<TaskRecoveryRequiredException>(() => runner.LoadHistoryAsync());
        Assert.False(runner.TrySend("retry", null));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.NotNull(Assert.Single(await pending.LoadAsync(id)).StartedUtc);
        Assert.False(new FileTranscriptJournal(Paths).Exists(id));
    }

    [Fact]
    public async Task Detached_snapshot_cannot_overwrite_an_intervening_owner_after_release()
    {
        var id = (await new WorkspaceSessionCatalog(Paths).CreateAsync(Tmp, "Stale")).Id;
        var jobs = new FileConversationJobStore(Paths);
        var owners = new FileTaskOwnership(Paths);
        using (var a = owners.Acquire(id))
        using (owners.Bind(a)) jobs.Save(id, new() { State = "Running" });
        var stale = jobs.Load(id)!;
        using (var b = owners.Acquire(id))
        using (owners.Bind(b)) jobs.Save(id, new() { State = "Completed" });
        Assert.Throws<InvalidOperationException>(() => jobs.Save(id, stale with { State = "Failed" }));
        Assert.Equal("Completed", jobs.Load(id)!.State);
    }

    [Fact]
    public async Task Passive_snapshot_preserves_corrupt_catalog_and_legacy_files()
    {
        File.WriteAllText(Paths.SessionIndexPath, "{broken");
        var legacy = Path.Combine(Paths.SessionsDirectory, "legacy.json");
        File.WriteAllText(legacy, "{\"turns\":[{}]}");
        var before = Directory.GetFileSystemEntries(Paths.SessionsDirectory).Order().ToArray();
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => new WorkspaceSessionCatalog(Paths).ObserveAsync("legacy"));
        var companion = new IdeCompanionTasks(new WorkspaceSessionCatalog(Paths), Paths, _ => throw new InvalidOperationException("Passive attach opened a runner."));
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => companion.ListAsync(Tmp, default));
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => companion.FindAsync(Tmp, "legacy", default));
        Assert.Throws<System.Text.Json.JsonException>(() => TaskObservation.Read(Paths, "legacy"));
        Assert.Equal(before, Directory.GetFileSystemEntries(Paths.SessionsDirectory).Order().ToArray());
        Assert.Equal("{broken", File.ReadAllText(Paths.SessionIndexPath));
        Assert.Equal("{\"turns\":[{}]}", File.ReadAllText(legacy));
    }

    [Fact]
    public async Task Deleted_payload_cleanup_can_resume_without_reopening_the_task()
    {
        var id = (await new WorkspaceSessionCatalog(Paths).CreateAsync(Tmp, "Cleanup")).Id;
        var owners = new FileTaskOwnership(Paths);
        var jobs = new FileConversationJobStore(Paths);
        using (var owner = owners.Acquire(id))
        using (owners.Bind(owner))
        {
            jobs.Save(id, new() { Request = "saved private content" });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new WorkspaceSessionCatalog(Paths).DeleteAsync(id, new CancellationToken(true)));
            jobs.Save(id, new() { Request = "still owned after cancellation" });
            await new WorkspaceSessionCatalog(Paths).DeleteAsync(id);
            Assert.Throws<InvalidOperationException>(() => jobs.Save(id, new()));
        }
        Assert.NotNull(jobs.Load(id));
        Assert.Equal("Deleted", TaskObservation.Read(Paths, id).State);
        await new WorkspaceSessionCatalog(Paths).FinishDeletedTaskCleanupAsync(id);
        Assert.Null(jobs.Load(id));
        Assert.Throws<InvalidOperationException>(() => owners.Acquire(id));
    }

    [Fact]
    public async Task Loaded_profile_stays_bound_when_its_alias_is_retargeted()
    {
        var second = new SwarmCodeDataPaths(Path.Combine(Tmp, "other-profile"));
        var alias = Path.Combine(Tmp, "alias");
        FileSystemLinks.CreateDirectoryLink(alias, Paths.RootDirectory);
        try
        {
            var throughAlias = SwarmCodeDataPaths.OpenExisting(alias);
            var id = (await new WorkspaceSessionCatalog(Paths).CreateAsync(Tmp, "Pinned")).Id;
            var owners = new FileTaskOwnership(throughAlias);
            using var owner = owners.Acquire(id);
            using var bound = owners.Bind(owner);
            Directory.Delete(alias);
            FileSystemLinks.CreateDirectoryLink(alias, second.RootDirectory);
            new FileConversationJobStore(throughAlias).Save(id, new() { Request = "first profile only" });
            Assert.Equal("first profile only", new FileConversationJobStore(Paths).Load(id)!.Request);
            Assert.Null(new FileConversationJobStore(second).Load(id));
        }
        finally { Directory.Delete(alias); }
    }

    [Fact]
    public async Task Switching_cli_tasks_stops_the_previous_tasks_real_background_shell()
    {
        var identity = new BackgroundShellOwnership(Paths.RootDirectory);
        await using var services = new ServiceCollection().AddLogging().AddSingleton(Paths).AddSingleton<FileTaskOwnership>()
            .AddSingleton(identity).AddSwarmCoreBackgroundShell().BuildServiceProvider();
        using var cli = new TurnRunner(null!, null!, null) { Services = services };
        await cli.SelectTaskAsync("original");
        var shells = services.GetRequiredService<BackgroundShellManager>();
        Assert.Throws<BackgroundShellOwnershipUnavailableException>(() => BackgroundShellOwnership.RequireProcessTreeContainment(false));
        if (!BackgroundShellOwnership.IsProcessTreeContainmentSupported)
        {
            await Assert.ThrowsAsync<BackgroundShellOwnershipUnavailableException>(() => shells.StartAsync("original", "echo late > late.txt", Tmp));
            Assert.False(File.Exists(Path.Combine(Tmp, "late.txt")));
            return;
        }
        var command = OperatingSystem.IsWindows()
            ? "echo ready>ready.txt & ping -n 3 127.0.0.1 >nul & echo late>late.txt"
            : "echo ready > ready.txt; sleep 2; echo late > late.txt";
        await shells.StartAsync("original", command, Tmp);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!File.Exists(Path.Combine(Tmp, "ready.txt"))) await Task.Delay(10, deadline.Token);
        await cli.SelectTaskAsync("next");
        using var reopened = new FileTaskOwnership(Paths).Acquire("original");
        await Task.Delay(TimeSpan.FromSeconds(2.5), deadline.Token);
        Assert.False(File.Exists(Path.Combine(Tmp, "late.txt")));
    }

    [Fact]
    public async Task Closing_pool_drains_a_runner_still_restoring_history()
    {
        var id = (await new WorkspaceSessionCatalog(Paths).CreateAsync(Tmp, "Closing pool")).Id;
        var pending = new HeldJournal();
        await using var provider = new ServiceCollection().AddLogging().AddSingleton(Paths).AddSingleton<FileTaskOwnership>()
            .AddSingleton<IConversationStore, FileConversationStore>().AddSingleton<IPendingToolCallJournal>(pending).BuildServiceProvider();
        var pool = new ConversationRunnerPool(provider);
        var opening = pool.GetRunnerAsync(id);
        await pending.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var closed = pool.DisposeAsync().AsTask();
        Assert.False(closed.IsCompleted);
        Assert.Throws<TaskOwnedElsewhereException>(() => new FileTaskOwnership(Paths).Acquire(id));
        pending.Release.TrySetResult();
        await closed.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => opening);
        using var next = new FileTaskOwnership(Paths).Acquire(id);
    }

    [Fact]
    public void Failed_runner_construction_does_not_retain_task_ownership()
    {
        using var provider = new ServiceCollection().AddLogging().AddSingleton(Paths).AddSingleton<FileTaskOwnership>()
            .AddSingleton<SwarmCore.Coding.Planning.IConversationPlanStore>(_ => throw new InvalidOperationException("fixture plan store failed"))
            .BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => new ConversationRunner(provider, "failed-open"));
        using var owner = new FileTaskOwnership(Paths).Acquire("failed-open");
    }

    private sealed class HeldJournal : IPendingToolCallJournal
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IReadOnlyList<PendingToolCall>> LoadAsync(string id, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return [];
        }
        public Task RecordRequestedAsync(string id, IReadOnlyList<PendingToolCall> calls, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RecordStartedAsync(string id, string callId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ClearAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
