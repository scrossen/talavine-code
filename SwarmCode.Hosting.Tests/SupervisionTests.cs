using SwarmCode.Hosting.Supervision;
using SwarmCode.Hosting.Goals;
using SwarmCore.Coding.Supervision;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.SelfImprovement;
using SwarmCore.Agent.Continual;

namespace SwarmCode.Hosting.Tests;

public sealed class SupervisionTests : TempDirTest
{
    [Theory]
    [InlineData("{\"finishedUtc\":null,\"buildExitCode\":null}", true)]
    [InlineData("{\"finishedUtc\":\"2026-01-01T00:00:00Z\",\"buildExitCode\":0}", false)]
    [InlineData("{\"finishedUtc\":\"2026-01-01T00:00:00Z\",\"buildExitCode\":125}", false)]
    [InlineData("{\"inProgress\":true,\"finishedUtc\":\"2026-01-01T00:00:00Z\",\"buildExitCode\":0}", true)]
    [InlineData("{\"finishedUtc\":\"bad\",\"buildExitCode\":0}", true)]
    [InlineData("{}", true)]
    [InlineData("not-json", true)]
    public void Watchdog_holds_unfinished_or_ambiguous_installations(string content, bool held)
    {
        var status = Path.Combine(Tmp, "relaunch.json");
        File.WriteAllText(status, content);
        Assert.Equal(held, SupervisorWatchdog.InstallationInProgress(status));
    }

    [Fact] public async Task Independent_writers_preserve_pause_and_reject_stale_controls()
    {
        var a = new SupervisionStore(Paths); var b = new SupervisionStore(Paths);
        await a.ControlAsync(0, SupervisionMode.Shadow);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => b.UpdateAsync(s => s with { Status = "pulse" + i })));
        if (OperatingSystem.IsWindows())
        {
            // An external reader can hold state.json without FILE_SHARE_DELETE while the
            // writer owns state.lock. Closing that reader must let the exact write finish.
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<SupervisionState> write;
            using (File.Open(Path.Combine(a.DirectoryPath, "state.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                write = Task.Run(() => b.UpdateAsync(s =>
                {
                    loaded.TrySetResult();
                    return s with { Status = "reader released" };
                }));
                await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(65);
            }
            var persisted = await write.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("reader released", persisted.Status);
            Assert.Equal(SupervisionMode.Shadow, persisted.Mode);
            Assert.Equal(1, persisted.Generation);
        }
        await a.UpdateAsync(s => s with { RecoveryHeld = true, StartupToken = "superseded" });
        var state = await a.ControlAsync(1, SupervisionMode.Off);
        Assert.False(state.RecoveryHeld); Assert.Null(state.StartupToken);
        Assert.Equal(2, state.Generation); Assert.Equal(SupervisionMode.Off, (await b.ReadAsync()).Mode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => b.ControlAsync(1, SupervisionMode.Active));
        using var one = a.TryOwn("watchdog"); Assert.NotNull(one); Assert.Null(b.TryOwn("watchdog"));
    }
    [Fact] public async Task Copied_profile_state_cannot_control_original_process()
    {
        var a = new SupervisionStore(Paths); await a.ControlAsync(0, SupervisionMode.Shadow);
        var copy = new SwarmCodeDataPaths(Path.Combine(Tmp, "copy")); var b = new SupervisionStore(copy); Directory.CreateDirectory(b.DirectoryPath);
        File.Copy(Path.Combine(a.DirectoryPath, "state.json"), Path.Combine(b.DirectoryPath, "state.json"));
        await Assert.ThrowsAsync<InvalidDataException>(() => b.ReadAsync());
    }
    [Fact] public async Task Periodic_checkpoint_works_without_a_selected_chat_and_does_not_mint_resume()
    {
        var goals = new FileCodingGoalStore(Paths); var now = DateTimeOffset.UtcNow;
        var goal = await goals.CreateOrJoinAsync(new() { Surface = "coding", PartitionKey = CodingGoalOrchestrator.Partition,
            IdempotencyKey = "supervised", ConversationId = "existing", ExecutorKey = CodingGoalOrchestrator.ExecutorKey,
            ObjectiveText = "Finish existing fixture", ObjectiveSummary = "Fixture", Authority = ContinualObjectiveAuthority.UserRequested("fixture") }, now);
        var binding = new SupervisedGoal(goal.Id, goal.ConversationId, SupervisionPolicy.Intent(goal));
        var store = new SupervisionStore(Paths); await store.ControlAsync(0, SupervisionMode.Shadow, [binding]);
        var dispatch = 0; var repair = 0;
        var supervisor = new GoalSupervisor(store, goals, (_, _, _) => { dispatch++; return Task.FromResult(true); }, _ => { repair++; return Task.CompletedTask; });
        await supervisor.TickAsync(); Assert.Equal(0, repair); Assert.Equal(0, dispatch);
        await store.ControlAsync(1, SupervisionMode.Active);
        await supervisor.TickAsync(); Assert.Equal(1, repair); Assert.Equal(1, dispatch);
        var current = (await goals.GetAsync(goal.Id))!;
        Assert.True(await goals.ControlAsync(goal.Id, current.Version, CodingGoalControl.Pause, now));
        await supervisor.TickAsync(); Assert.Equal(1, dispatch);
        Assert.Equal(ContinualObjectiveStatus.Paused, (await goals.GetAsync(goal.Id))!.Status);
        await goals.DeleteConversationAsync(goal.ConversationId);
        await supervisor.TickAsync(); Assert.Equal(1, dispatch); Assert.Null(await goals.GetAsync(goal.Id));
    }
    [Fact] public async Task Exclusive_runtime_owner_and_intentional_quit_are_durable()
    {
        var a = new SupervisionStore(Paths); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var runtime = new SupervisorRuntime(a, f => f(), _ => { Interlocked.Increment(ref calls); entered.TrySetResult(); return Task.CompletedTask; });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await using var duplicate = new SupervisorRuntime(new(Paths), f => f(), _ => { Interlocked.Increment(ref calls); return Task.CompletedTask; });
        Assert.NotNull(duplicate.Error); Assert.Equal(1, calls);
        for (var i = 0; i < 100 && (await a.ReadAsync()).Host is null; i++) await Task.Delay(20);
        await runtime.ExitAsync(SupervisorExit.UserQuit);
        Assert.Equal(SupervisorExit.UserQuit, (await new SupervisionStore(Paths).ReadAsync()).Exit);
    }
    [Fact] public async Task Unreleased_handoff_cannot_take_over_or_mutate_goal_data()
    {
        var identity = await ObservabilityFixture.SeedAsync(Paths.RootDirectory, Path.Combine(Tmp, "repo"));
        var goals = new FileCodingGoalStore(Paths); var goal = (await goals.GetAsync(identity.GoalId))!;
        var binding = new SupervisedGoal(goal.Id, goal.ConversationId, SupervisionPolicy.Intent(goal));
        var inventory = Path.Combine(Paths.RootDirectory, "goals", "objectives.json"); var before = await File.ReadAllBytesAsync(inventory);
        var file = Path.Combine(Tmp, "handoff.json");
        var handoff = new SupervisionHandoff(0, "External fixture controller", new string('a', 64), false, [binding]);
        await File.WriteAllTextAsync(file, System.Text.Json.JsonSerializer.Serialize(handoff, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        await SupervisionHandoffImporter.ImportAsync(Paths, file);
        var store = new SupervisionStore(Paths);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ControlAsync(1, SupervisionMode.Active));
        Assert.False(await store.AllowsRepairAsync(goal.Id));
        handoff = handoff with { ExpectedGeneration = 1, Released = true };
        await File.WriteAllTextAsync(file, System.Text.Json.JsonSerializer.Serialize(handoff, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        await SupervisionHandoffImporter.ImportAsync(Paths, file);
        await store.ControlAsync(2, SupervisionMode.Active);
        Assert.True(await store.AllowsRepairAsync(goal.Id));
        Assert.Equal(before, await File.ReadAllBytesAsync(inventory));
        Assert.Equal(ContinualObjectiveStatus.Paused, (await goals.GetAsync(goal.Id))!.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SupervisionHandoffImporter.ImportAsync(Paths, file));
    }
    [Fact] public async Task Watchdog_startup_does_not_recreate_a_deleted_profile()
    {
        var root = Path.Combine(Tmp, "removed-profile"); var paths = new SwarmCodeDataPaths(root);
        await new SupervisionStore(paths).ControlAsync(0, SupervisionMode.Shadow);
        Directory.Delete(root, true);
        Assert.False(await SupervisorWatchdog.AuthorizeRestartAsync(root, "1", "stale"));
        Assert.Equal(0, await SupervisorWatchdog.RunAsync(root)); Assert.False(Directory.Exists(root));
        Assert.Throws<DirectoryNotFoundException>(() => SwarmCodeDataPaths.OpenExisting(root));
    }
    [Fact] public async Task Existing_helper_refuses_profile_or_state_deleted_between_its_checks()
    {
        var root = Path.Combine(Tmp, "racing-delete"); var paths = new SwarmCodeDataPaths(root);
        await new SupervisionStore(paths).ControlAsync(0, SupervisionMode.Shadow);
        var helper = new SupervisionStore(paths, true, () => Directory.Delete(root, true));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => helper.UpdateAsync(s => s with { WatchdogAt = DateTimeOffset.UtcNow }));
        Assert.False(Directory.Exists(root));
        paths = new(root); var initial = new SupervisionStore(paths); await initial.ControlAsync(0, SupervisionMode.Shadow);
        var stateFile = Path.Combine(initial.DirectoryPath, "state.json");
        helper = new(paths, true, () => File.Delete(stateFile));
        await Assert.ThrowsAsync<InvalidDataException>(() => helper.UpdateAsync(s => s with { WatchdogAt = DateTimeOffset.UtcNow }));
        Assert.False(File.Exists(stateFile));
    }
    [Fact] public async Task Removed_state_and_stale_writer_cannot_resurrect_configuration()
    {
        var store = new SupervisionStore(Paths); await store.ControlAsync(0, SupervisionMode.Shadow);
        File.Delete(Path.Combine(store.DirectoryPath, "state.json"));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ControlAsync(1, SupervisionMode.Active));
        Assert.False(File.Exists(Path.Combine(store.DirectoryPath, "state.json")));
    }
    [Fact] public async Task Heartbeat_continues_while_ui_and_checkpoint_callbacks_wait()
    {
        var store = new SupervisionStore(Paths); var ui = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = new SupervisorRuntime(store, _ => ui.Task, async ct => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); var first = (await store.ReadAsync()).Host!;
        var until = DateTime.UtcNow.AddSeconds(7); SupervisionState latest;
        do { await Task.Delay(50); latest = await store.ReadAsync(); } while (latest.Host!.Sequence <= first.Sequence && DateTime.UtcNow < until);
        Assert.True(latest.Host!.Sequence > first.Sequence); Assert.Equal(first.UiAt, latest.Host.UiAt);
        ui.TrySetResult();
    }
    [Fact] public async Task Prepared_activation_can_abort_only_its_exact_unstarted_attempt()
    {
        var rebuild = new Improvement.SwarmCodeRebuild(Paths, () => new(), new JsonFileSelfImprovementBacklog(Paths.SelfImprovementDirectory));
        var plan = new Improvement.RebuildPlan(true, "fixture", Tmp, Path.Combine(Tmp, "app.exe"), "windows", "unused", []);
        rebuild.WriteRelaunchScript(plan, Environment.ProcessId, []); var attempt = rebuild.ReadStatus()!.AttemptId!;
        Assert.False(await rebuild.AbortPreparedAsync(Guid.NewGuid().ToString("N")));
        Assert.True(rebuild.ReadStatus()!.InProgress);
        Assert.Throws<InvalidOperationException>(() => rebuild.WriteRelaunchScript(plan, Environment.ProcessId, []));
        Assert.True(await rebuild.AbortPreparedAsync(attempt)); Assert.False(rebuild.ReadStatus()!.InProgress);
        Assert.Equal("helper_not_started", rebuild.ReadStatus()!.FailurePhase);
    }
    [Fact] public async Task Registration_and_controls_serialize_without_holding_the_state_lock()
    {
        var a = new SupervisionStore(Paths); var b = new SupervisionStore(Paths);
        await a.ControlAsync(0, SupervisionMode.Shadow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = a.RegistrationAsync(async () => { entered.SetResult(); await release.Task; return true; });
        await entered.Task;
        var stop = b.ControlAsync(1, SupervisionMode.Off);
        try
        {
            await Task.Delay(50); Assert.False(stop.IsCompleted);
            // Quit/maintenance and daemon pulses must still be able to persist while registration waits on OS work.
            await b.UpdateAsync(s => s with { Exit = SupervisorExit.UserQuit });
            Assert.Equal(SupervisorExit.UserQuit, (await a.ReadAsync()).Exit);
        }
        finally { release.TrySetResult(); }
        await registration; Assert.Equal(SupervisionMode.Off, (await stop).Mode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.ControlAsync(1, SupervisionMode.Active));
    }
    [Fact] public void Unverifiable_process_evidence_is_not_treated_as_a_dead_app()
    {
        var host = new SupervisorHost("fixture", Environment.ProcessId, DateTime.UtcNow.Ticks, "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0);
        Assert.Throws<IOException>(() => SupervisorWatchdog.ExactProcess(host));
    }
    [Fact] public void Timed_out_launcher_is_terminated_and_reaped_without_claiming_no_child_started()
    {
        if (OperatingSystem.IsWindows()) return;
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sleep")
            { ArgumentList = { "30" }, UseShellExecute = false, RedirectStandardOutput = true })!;
        var error = Assert.Throws<IOException>(() => SupervisorWatchdog.CompleteLauncher(child, 20));
        Assert.Contains("uncertain", error.Message); Assert.True(child.HasExited);
    }
    [Fact] public void Login_registration_escapes_paths_and_is_profile_scoped()
    {
        var xml = WatchdogRegistration.MacPlist("/owned/a & b/app", Paths.RootDirectory);
        Assert.Contains("a &amp; b", xml); Assert.Contains("--supervisor-watchdog", xml);
        Assert.NotEqual(WatchdogRegistration.Label(Paths.RootDirectory), WatchdogRegistration.Label(Path.Combine(Tmp, "other")));
    }
}
