using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Settings;
using SwarmCode.Hosting.Tests;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace SwarmCode.App.Tests;

public sealed partial class RuntimeSettingsLifecycleTests
{
    [Fact]
    public void Failed_runtime_attempt_does_not_claim_a_newer_saved_request()
    {
        var activation = new DeferredRuntimeChange();
        activation.Request();
        var old = Assert.IsType<DeferredRuntimeChange.Attempt>(activation.TryBegin());
        activation.Request();

        Assert.True(activation.Finish(old, succeeded: false, failed: true));
        Assert.Equal((true, false), activation.Status);
        var current = Assert.IsType<DeferredRuntimeChange.Attempt>(activation.TryBegin());
        Assert.False(activation.Finish(current, succeeded: false, failed: true));
        Assert.Equal((true, true), activation.Status);
        activation.ActivityChanged();
        var retry = Assert.IsType<DeferredRuntimeChange.Attempt>(activation.TryBegin());
        Assert.False(activation.Finish(retry, succeeded: true));
        Assert.Equal((false, false), activation.Status);
    }

    [Fact]
    public async Task Workspace_settings_reload_keeps_the_same_outer_native_read_owner()
    {
        await using var fixture = await Fixture.OpenAsync();
        var originalWorkspace = fixture.State.Workspace!;
        var owner = originalWorkspace.Services.GetRequiredService<SwarmCore.RemoteControl.NativeDesktopReadOwner>();
        await fixture.SaveAsync("memory", """{"enabled":false}""");
        await fixture.AppliedAsync();
        Assert.NotSame(originalWorkspace, fixture.State.Workspace);
        Assert.Same(owner, fixture.State.Workspace!.Services.GetRequiredService<SwarmCore.RemoteControl.NativeDesktopReadOwner>());
        // This observes managed lifetime only: no native adapter is created and no desktop permission is requested.
        Assert.False(owner.Status.Pending);
        Assert.False(owner.Completion.IsCompleted);
    }

    [Fact]
    public async Task Save_between_the_app_read_and_workspace_factory_uses_the_committed_workspace_snapshot()
    {
        await using var fixture = await Fixture.OpenAsync();
        var manager = fixture.State.Workspaces;
        var factoryField = typeof(WorkspaceHostManager).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(f => f.FieldType == typeof(Func<string, SwarmCodeHostOptions>));
        var factory = (Func<string, SwarmCodeHostOptions>)factoryField.GetValue(manager)!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = 0;
        factoryField.SetValue(manager, (Func<string, SwarmCodeHostOptions>)(root =>
        {
            if (Interlocked.Increment(ref first) == 1)
            {
                entered.TrySetResult();
                if (!release.Task.Wait(TimeSpan.FromSeconds(60))) throw new TimeoutException("factory not released");
            }
            return factory(root);
        }));
        try
        {
            await fixture.SaveAsync("memory", """{"enabled":false,"routeProvider":"fixture","routeModel":"A"}""");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(60));
            await fixture.SaveAsync("memory", """{"enabled":true,"routeProvider":"fixture","routeModel":"B"}""");
            release.TrySetResult();
            await fixture.AppliedAsync();
            var actual = fixture.State.Workspace!.Services.GetRequiredService<SwarmCore.PersonalMemory.PersonalMemoryOptions>();
            Assert.True(actual.Enabled);
            Assert.Equal("B", actual.RouteModel);
            Assert.Equal(actual.Enabled, fixture.State.MemoryOptions.Enabled);
            Assert.Equal(actual.RouteModel, fixture.State.MemoryOptions.RouteModel);
            Assert.NotEmpty(fixture.Retirements);
            Assert.All(fixture.Retirements, r => Assert.Equal(r.RuntimeModel, r.AppModel));
            Assert.All(fixture.Retirements, r => Assert.True(r.AdmissionHeld));
        }
        finally { release.TrySetResult(); factoryField.SetValue(manager, factory); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_after_current_swap_publishes_memory_before_admission_and_reports_applied_cleanup_failure(bool cancelledCleanup)
    {
        await using var fixture = await Fixture.OpenAsync();
        var previous = fixture.State.Workspace;
        fixture.FailRetirement = true;
        fixture.CancelRetirement = cancelledCleanup;
        await fixture.SaveAsync("memory", """{"enabled":false,"routeProvider":"fixture","routeModel":"committed"}""");
        await UntilAsync(() => fixture.ReloadTask.IsCompleted && !ReferenceEquals(previous, fixture.State.Workspace));
        Assert.False(fixture.Pending);
        Assert.False(fixture.State.MemoryOptions.Enabled);
        Assert.Equal("committed", fixture.State.MemoryOptions.RouteModel);
        var retirement = Assert.Single(fixture.Retirements);
        Assert.Equal("committed", retirement.RuntimeModel);
        Assert.Equal(retirement.RuntimeModel, retirement.AppModel);
        Assert.True(retirement.AdmissionHeld);
        Assert.Contains("applied", fixture.State.LastError!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cleanup", fixture.State.LastError!, StringComparison.OrdinalIgnoreCase);
        var builds = fixture.Builds;
        await Task.Delay(150);
        Assert.Equal(builds, fixture.Builds);
        Assert.NotNull(await fixture.State.GetRunnerAsync(fixture.Session.Id));
        Assert.Equal(builds, fixture.Builds);
    }

    [Fact]
    public async Task Newer_save_during_post_commit_cleanup_failure_keeps_its_generation_and_applies_next()
    {
        await using var fixture = await Fixture.OpenAsync();
        fixture.FailRetirement = true;
        fixture.HoldRetirement = true;
        await fixture.SaveAsync("memory", """{"enabled":false,"routeProvider":"fixture","routeModel":"A"}""");
        await fixture.RetirementEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.Equal("A", fixture.State.Workspace!.MemoryOptions.RouteModel);
            Assert.Equal("A", fixture.State.MemoryOptions.RouteModel);
            Assert.False(fixture.State.MemoryOptions.Enabled);
            await fixture.SaveAsync("memory", """{"enabled":true,"routeProvider":"fixture","routeModel":"B"}""");
            Assert.Equal("A", fixture.State.MemoryOptions.RouteModel); // B is saved, still pending activation.
        }
        finally { fixture.RetirementRelease.TrySetResult(); }
        await fixture.AppliedAsync();
        Assert.Equal(3, fixture.Builds);
        Assert.True(fixture.State.MemoryOptions.Enabled);
        Assert.Equal("B", fixture.State.MemoryOptions.RouteModel);
        Assert.Equal("B", fixture.State.Workspace!.MemoryOptions.RouteModel);
        Assert.Null(fixture.State.LastError);
        var retirement = Assert.Single(fixture.Retirements);
        Assert.Equal(("A", "A", true), retirement);
    }

    [Fact]
    public async Task A_real_shell_arriving_during_startup_vetoes_retirement_and_starts_on_the_preserved_workspace()
    {
        await using var fixture = await Fixture.OpenAsync();
        var original = fixture.State.Workspace!;
        var shells = original.Services.GetRequiredService<BackgroundShellManager>();
        fixture.HoldStartup = true;
        fixture.HoldRollback = true;
        await fixture.SaveAsync("memory", """{"enabled":false}""");
        await fixture.StartupEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var release = Path.Combine(fixture.Root, "racing child release");
        var starting = shells.StartAsync(fixture.Session.Id, RuntimeSettingsShellTests.ChildCommand(release), fixture.Root);
        Assert.False(starting.IsCompleted); // asynchronous admission, not a blocked caller/thread
        fixture.StartupRelease.TrySetResult();
        await fixture.RollbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(starting.IsCompleted); // no starts before rollback has restored the old host
        fixture.RollbackRelease.TrySetResult();
        var shell = await starting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True((await shells.ReadAsync(fixture.Session.Id, shell.Id, "reload-pid=", 5)).PatternMatched);
        Assert.Same(original, fixture.State.Workspace);
        Assert.True(fixture.Pending);
        Assert.True(shells.List(fixture.Session.Id).Single(s => s.Id == shell.Id).IsRunning);
        var exit = shells.ReadAsync(fixture.Session.Id, shell.Id, waitSeconds: 10);
        await File.WriteAllTextAsync(release, "finish");
        Assert.Equal(0, (await exit).Shell.ExitCode);
        await fixture.AppliedAsync();
        Assert.Equal(3, fixture.Builds); // vetoed replacement then one successful transition
    }
    [Fact]
    public async Task A_shell_start_reservation_defers_reload_before_the_process_is_published()
    {
        await using var fixture = await Fixture.OpenAsync();
        var original = fixture.State.Workspace!;
        var shells = original.Services.GetRequiredService<BackgroundShellManager>();
        fixture.HoldShellStart = true;
        var release = Path.Combine(fixture.Root, "reserved shell release");
        var starting = Task.Run(() => shells.StartAsync(fixture.Session.Id, RuntimeSettingsShellTests.ChildCommand(release), fixture.Root));
        await fixture.ShellStartEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.Equal(0, shells.RunningCount);
            Assert.True(fixture.State.HasActiveOrQueuedWork);
            await fixture.SaveAsync("memory", """{"enabled":false}""");
            await Task.Delay(100);
            Assert.Same(original, fixture.State.Workspace);
        }
        finally { fixture.ShellStartRelease.TrySetResult(); }
        var shell = await starting.WaitAsync(TimeSpan.FromSeconds(10));
        var ready = await shells.ReadAsync(fixture.Session.Id, shell.Id, "reload-pid=", 30);
        Assert.True(ready.PatternMatched, $"Shell startup output (exit {ready.Shell.ExitCode}): {ready.Output}");
        Assert.Same(original, fixture.State.Workspace);
        var exit = shells.ReadAsync(fixture.Session.Id, shell.Id, waitSeconds: 10);
        await File.WriteAllTextAsync(release, "finish");
        Assert.Equal(0, (await exit).Shell.ExitCode);
        await fixture.AppliedAsync();
        Assert.Equal(2, fixture.Builds);
    }

    [Fact]
    public async Task Real_shell_output_does_not_signal_runtime_lifecycle_but_exit_does()
    {
        await using var fixture = await Fixture.OpenAsync();
        var original = fixture.State.Workspace!;
        var work = original.Services.GetRequiredService<RuntimeWorkAdmission>();
        var shells = original.Services.GetRequiredService<BackgroundShellManager>();
        var outputs = 0; var lifecycle = 0;
        shells.Changed += change => { if (change.Kind == BackgroundShellChangeKind.Output) Interlocked.Increment(ref outputs); };
        work.ActivityChanged += () => Interlocked.Increment(ref lifecycle);
        var release = Path.Combine(fixture.Root, "output shell release");
        var shell = await shells.StartAsync(fixture.Session.Id, RuntimeSettingsShellTests.ChildCommand(release, output: true), fixture.Root);
        Assert.True((await shells.ReadAsync(fixture.Session.Id, shell.Id, "reload-pid=", 5)).PatternMatched);
        await fixture.SaveAsync("memory", """{"enabled":false}""");
        var before = Volatile.Read(ref lifecycle);
        await UntilAsync(() => Volatile.Read(ref outputs) >= 2);
        Assert.Equal(before, Volatile.Read(ref lifecycle));
        Assert.Same(original, fixture.State.Workspace);
        var exit = shells.ReadAsync(fixture.Session.Id, shell.Id, waitSeconds: 10);
        await File.WriteAllTextAsync(release, "finish");
        Assert.Equal(0, (await exit).Shell.ExitCode);
        await fixture.AppliedAsync();
        Assert.True(Volatile.Read(ref lifecycle) > before);
        Assert.Equal(2, fixture.Builds);
    }
    [Fact]
    public async Task Finishing_a_native_lane_turn_preserves_its_real_background_child_until_exit()
    {
        await using var fixture = await Fixture.OpenAsync();
        var state = fixture.State;
        var original = state.Workspace!;
        var runner = await state.GetRunnerAsync(fixture.Session.Id);
        Assert.NotNull(runner);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.TurnFinished += _ => finished.TrySetResult();
        Assert.True(runner.TrySend("bounded native lifecycle fixture", "native", modelOverride: "fixture"));
        await fixture.Turn.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var shells = original.Services.GetRequiredService<BackgroundShellManager>();
        var release = Path.Combine(fixture.Root, "release native child");
        var child = await shells.StartAsync(runner.ConversationId, RuntimeSettingsShellTests.ChildCommand(release), fixture.Root);
        var ready = await shells.ReadAsync(runner.ConversationId, child.Id, "reload-pid=[0-9]+", 5);
        Assert.True(ready.PatternMatched, ready.Output);
        var pid = int.Parse(System.Text.RegularExpressions.Regex.Match(ready.Output, "reload-pid=([0-9]+)").Groups[1].Value);
        using var process = System.Diagnostics.Process.GetProcessById(pid);
        var started = process.StartTime.ToUniversalTime();
        Assert.True((await fixture.SaveAsync("memory", """{"enabled":false}""")).RequiresReload);
        fixture.Turn.Release.TrySetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);
        Assert.False(runner.IsRunning);
        Assert.Same(original, state.Workspace);
        Assert.False(process.HasExited);
        Assert.Equal(started, process.StartTime.ToUniversalTime());
        Assert.True(shells.List(runner.ConversationId).Single(s => s.Id == child.Id).IsRunning);
        Assert.True(state.MemoryOptions.Enabled);
        Assert.True(fixture.Pending);
        var exit = shells.ReadAsync(runner.ConversationId, child.Id, waitSeconds: 10);
        await File.WriteAllTextAsync(release, "finish");
        Assert.Equal(0, (await exit).Shell.ExitCode);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.AppliedAsync();
        Assert.NotSame(original, state.Workspace);
        Assert.False(state.MemoryOptions.Enabled);
        Assert.Equal(2, fixture.Builds); // initial workspace plus one coalesced saved change
        Assert.Equal(fixture.Session.Id, state.Preferences.Current.LastSessionId);
        Console.WriteLine($"NATIVE_TURN_RELOAD_CHILD pid={pid} started={started:O} exit=0 transitions=1");
    }

    [Fact]
    public async Task A_paused_foreground_queue_is_preserved_until_the_person_removes_it()
    {
        await using var fixture = await Fixture.OpenAsync();
        var state = fixture.State; var original = state.Workspace;
        var runner = (await state.GetRunnerAsync(fixture.Session.Id))!;
        runner.Cancel();
        Assert.True(await runner.EnqueueAsync("retained paused follow-up", "native", modelOverride: "chosen-model"));
        Assert.True(runner.QueuePaused);
        var queued = Assert.Single(runner.QueuedMessages);
        Assert.True((await fixture.SaveAsync("memory", """{"enabled":false}""")).RequiresReload);
        await Task.Delay(150);
        Assert.Same(original, state.Workspace);
        Assert.Equal(queued, Assert.Single(runner.QueuedMessages));
        Assert.Equal("chosen-model", Assert.Single(runner.QueuedMessages).ModelOverride);
        Assert.True(fixture.Pending);
        Assert.True(await runner.RemoveQueuedAsync(queued.Id));
        await fixture.AppliedAsync();
        Assert.Equal(2, fixture.Builds);
    }

    [Fact]
    public async Task A_paused_scheduled_workspace_queue_defers_the_foreground_runtime_replacement()
    {
        await using var fixture = await Fixture.OpenAsync();
        var state = fixture.State; var original = state.Workspace;
        var other = Path.Combine(fixture.Root, "scheduled repository"); Directory.CreateDirectory(other);
        var session = await state.Sessions.CreateAsync(other, laneName: "native");
        var lease = await state.ScheduledRuns.AcquireAsync(other, session.Id, default);
        try
        {
            lease.Runner.Cancel();
            Assert.True(await lease.Runner.EnqueueAsync("scheduled paused follow-up", "native"));
            Assert.True(lease.Runner.QueuePaused);
            Assert.True((await fixture.SaveAsync("memory", """{"enabled":false}""")).RequiresReload);
            await Task.Delay(150);
            Assert.Same(original, state.Workspace);
            Assert.True(fixture.Pending);
            Assert.True(state.HasActiveOrQueuedWork);
            Assert.True(await lease.Runner.RemoveQueuedAsync(Assert.Single(lease.Runner.QueuedMessages).Id));
            await fixture.AppliedAsync();
            Assert.NotSame(original, state.Workspace);
        }
        finally { await lease.ReleaseAsync(); }
    }

    [Fact]
    public void A_callback_queued_by_failed_reload_does_not_retry_the_same_request()
    {
        var changes = new DeferredRuntimeChange();
        changes.Request();
        var first = Assert.IsType<DeferredRuntimeChange.Attempt>(changes.TryBegin());
        Assert.False(changes.Finish(first, succeeded: false));
        Assert.True(changes.IsPending);
        Assert.Null(changes.TryBegin());
        changes.ActivityChanged();
        var retry = Assert.IsType<DeferredRuntimeChange.Attempt>(changes.TryBegin());
        Assert.Equal(first.Request, retry.Request);
        Assert.NotEqual(first.Activity, retry.Activity);
        Assert.False(changes.Finish(retry, succeeded: true));
        Assert.False(changes.IsPending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_or_cancelled_start_keeps_pending_memory_and_old_workspace_until_lifecycle_retry(bool cancel)
    {
        await using var fixture = await Fixture.OpenAsync();
        var original = fixture.State.Workspace!;
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.State.Changed += () =>
        {
            if (!fixture.Pending && !ReferenceEquals(original, fixture.State.Workspace) && fixture.State.LastError is null)
                activated.TrySetResult();
        };
        fixture.Fail = true; fixture.CancelFailure = cancel;
        await fixture.SaveAsync("memory", """{"enabled":false}""");
        await UntilAsync(() => fixture.Builds >= 2 && fixture.ReloadTask.IsCompleted);
        Assert.Same(original, fixture.State.Workspace);
        Assert.True(fixture.Pending);
        Assert.True(fixture.State.MemoryOptions.Enabled);
        Assert.True(fixture.State.Agents.IsAttached(original.Services.GetRequiredService<SwarmCode.Hosting.Agents.SwarmCodeAgentHost>()));
        var failedBuilds = fixture.Builds;
        await Task.Delay(350);
        Assert.Equal(failedBuilds, fixture.Builds); // no self-triggered permanent-error spin
        fixture.Fail = false;
        var runner = await fixture.State.GetRunnerAsync(fixture.Session.Id); // independent runner-open lifecycle
        Assert.NotNull(runner);
        await fixture.AppliedAsync();
        await activated.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(fixture.State.MemoryOptions.Enabled);
        Assert.Equal(failedBuilds + 1, fixture.Builds);
    }

    [Fact]
    public async Task A_false_reload_without_a_workspace_stays_pending_until_an_explicit_open()
    {
        await using var fixture = await Fixture.OpenAsync();
        await fixture.State.CloseProjectAsync();
        Assert.Null(fixture.State.Workspace);
        // The settings adapter remains installation-owned; the old object is safe for a saved edit.
        await fixture.SaveAsync("memory", """{"enabled":false}""");
        await Task.Delay(150);
        Assert.True(fixture.Pending);
        Assert.True(fixture.State.MemoryOptions.Enabled);
        Assert.True(await fixture.State.OpenWorkspaceAsync(fixture.Root));
        await fixture.AppliedAsync();
        Assert.False(fixture.State.MemoryOptions.Enabled);
        Assert.Equal(fixture.Root, fixture.State.RepositoryRoot);
    }

    [Fact]
    public async Task A_newer_saved_request_during_apply_is_not_cleared_by_the_older_success()
    {
        await using var fixture = await Fixture.OpenAsync();
        fixture.HoldStartup = true;
        await fixture.SaveAsync("memory", """{"enabled":false}""");
        await fixture.StartupEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.SaveAsync("memory", """{"enabled":true}""");
        fixture.StartupRelease.TrySetResult();
        await fixture.AppliedAsync();
        Assert.True(fixture.State.MemoryOptions.Enabled);
        Assert.Equal(3, fixture.Builds);
    }

    [Fact]
    public async Task New_work_during_preparation_wins_the_final_admission_check()
    {
        await using var fixture = await Fixture.OpenAsync();
        var original = fixture.State.Workspace;
        var runner = (await fixture.State.GetRunnerAsync(fixture.Session.Id))!;
        fixture.HoldPreparation = true;
        await fixture.SaveAsync("memory", """{"enabled":false}""");
        await fixture.PreparationEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        runner.Cancel();
        Assert.True(await runner.EnqueueAsync("new work wins", "native"));
        fixture.PreparationRelease.TrySetResult();
        await UntilAsync(() => fixture.ReloadTask.IsCompleted);
        Assert.Same(original, fixture.State.Workspace);
        Assert.True(fixture.Pending);
        Assert.Equal("new work wins", Assert.Single(runner.QueuedMessages).Text);
        Assert.True(await runner.RemoveQueuedAsync(Assert.Single(runner.QueuedMessages).Id));
        await fixture.AppliedAsync();
        Assert.NotSame(original, fixture.State.Workspace);
        Assert.Equal(3, fixture.Builds); // rejected preparation plus one successful transition
    }

    private static async Task UntilAsync(Func<bool> predicate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        while (!predicate()) await Task.Delay(10, deadline.Token);
    }

    internal sealed class ControlledTurn : ICodingTurnOrchestrator
    {
        private static readonly CodingLane Native = new("native", SwarmCore.Coding.Native.CodexNativeLaneRunner.ProviderId, "fixture");
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<CodingLane> Lanes => [Native];
        public CodingLane? ResolveLane(string? name) => Native;
        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Assert.True(Native.IsNative);
            yield return new CodingLaneSelected("fixture-native-turn", Native, 1);
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            yield return new TurnCompleted("fixture-native-turn", "fixture native lane finished", TimeSpan.Zero);
        }
    }

    private sealed class Startup(Func<CancellationToken, Task> start, Func<CancellationToken, Task> stop) : IHostedService
    {
        public Task StartAsync(CancellationToken ct) => start(ct);
        public Task StopAsync(CancellationToken ct) => stop(ct);
    }

    internal sealed class Fixture : IAsyncDisposable
    {
        private readonly Talavine.TestSupport.TestTempDirectory _scratch = Talavine.TestSupport.TestTempDirectory.Create("runtime-settings-lifecycle");
        // Production harness paths require physical directories; the lease retains its original cleanup spelling.
        public string Root => SwarmCore.Missions.SandboxPathResolver.ResolvePhysicalPath(_scratch.Path);
        public AppState State { get; private set; } = null!;
        public WorkspaceSessionInfo Session { get; private set; } = null!;
        public ControlledTurn Turn { get; } = new();
        private SwarmCodeSettingsHost _settings = null!;
        private int _builds;
        public int Builds => Volatile.Read(ref _builds);
        public volatile bool Fail, CancelFailure, HoldStartup, HoldPreparation, HoldShellStart, HoldRollback;
        public bool FailRetirement;
        public bool CancelRetirement;
        public bool HoldRetirement;
        public TaskCompletionSource RetirementEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RetirementRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<(string? RuntimeModel, string? AppModel, bool AdmissionHeld)> Retirements { get; } = [];
        private sealed class Retirement(Fixture fixture, int build) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                if (build == 1 && fixture.State.Workspace is { } current
                    && !ReferenceEquals(current.Services.GetRequiredService<Retirement>(), this))
                {
                    var work = current.Services.GetRequiredService<RuntimeWorkAdmission>();
                    var changing = (bool)typeof(RuntimeWorkAdmission).GetField("_changing", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(work)!;
                    fixture.Retirements.Add((current.Services.GetRequiredService<SwarmCore.PersonalMemory.PersonalMemoryOptions>().RouteModel,
                        fixture.State.MemoryOptions.RouteModel, changing));
                    if (fixture.HoldRetirement)
                    {
                        fixture.RetirementEntered.TrySetResult();
                        await fixture.RetirementRelease.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    if (fixture.FailRetirement)
                    {
                        if (fixture.CancelRetirement) throw new OperationCanceledException("fixture retirement cleanup cancelled");
                        throw new InvalidOperationException("fixture retirement cleanup failed");
                    }
                }
            }
        }
        public TaskCompletionSource RollbackEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RollbackRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ShellStartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ShellStartRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StartupEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StartupRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PreparationEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PreparationRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Pending => ((DeferredRuntimeChange)typeof(AppState).GetField("_settingsReload", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(State)!).IsPending;
        public Task ReloadTask => (Task)typeof(AppState).GetField("_settingsReloadTask", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(State)!;

        public static async Task<Fixture> OpenAsync(Action<IServiceCollection>? configure = null,
            SwarmCore.Coding.Projects.ITaskPreviewAgent? taskPreviewAgent = null)
        {
            var fixture = new Fixture();
            try
            {
                var paths = new SwarmCodeDataPaths(Path.Combine(fixture.Root, "profile"));
                await new SwarmCore.HarnessLearning.FileHarnessLearningState(Path.Combine(paths.RootDirectory, "harness-learning")).SetPausedAsync(true);
                await File.WriteAllTextAsync(paths.UserConfigPath, """
                    {"PersonalMemory":{"Enabled":true},"Coding":{"SelfImprovement":{"Enabled":false}},"CodingLanes":{"DefaultLane":"native","Lanes":[{"Name":"native","Provider":"CodexNative","Model":"fixture"}]}}
                    """);
                fixture.State = new(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore(),
                    configureWorkspaceServices: services =>
                    {
                        var build = Interlocked.Increment(ref fixture._builds);
                        services.AddSingleton<Retirement>(_ => new(fixture, build));
                        if (fixture.HoldPreparation && build == 2)
                        {
                            fixture.PreparationEntered.TrySetResult();
                            // Only this controlled preparation worker waits; the app's UI and old runtime remain free.
                            if (!fixture.PreparationRelease.Task.Wait(TimeSpan.FromSeconds(10)))
                                throw new TimeoutException("fixture preparation was not released");
                        }
                        services.AddSingleton<ICodingTurnOrchestrator>(fixture.Turn);
                        configure?.Invoke(services);
                        // UI catalog lookups stay entirely synthetic; no authenticated CLI or provider access.
                        services.AddSingleton(new CodingModelCatalog(new SwarmCore.LlmRouting.LlmProviderRegistry([]), []));
                        services.AddSingleton(sp => new BackgroundShellManager(() =>
                        {
                            if (fixture.HoldShellStart)
                            {
                                fixture.HoldShellStart = false;
                                fixture.ShellStartEntered.TrySetResult();
                                if (!fixture.ShellStartRelease.Task.Wait(TimeSpan.FromSeconds(10)))
                                    throw new TimeoutException("fixture shell reservation was not released");
                            }
                            return new BackgroundShellOptions();
                        }, work: sp.GetRequiredService<RuntimeWorkAdmission>()));
                        services.AddSingleton<IHostedService>(sp =>
                        {
                            _ = sp.GetRequiredService<Retirement>();
                            return new Startup(async ct =>
                        {
                            if (fixture.HoldStartup && build == 2)
                            {
                                fixture.StartupEntered.TrySetResult();
                                await fixture.StartupRelease.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                            }
                            if (fixture.Fail && build > 1)
                            {
                                if (fixture.CancelFailure) throw new OperationCanceledException("fixture startup cancelled");
                                throw new InvalidOperationException("fixture startup failed");
                            }
                        }, async ct =>
                        {
                            if (fixture.HoldRollback && build == 2)
                            {
                                fixture.RollbackEntered.TrySetResult();
                                await fixture.RollbackRelease.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                            }
                            });
                        });
                    }, editorDiscoveryDirectory: Path.Combine(fixture.Root, "editor-owners"), taskPreviewAgent: taskPreviewAgent);
                Assert.True(await fixture.State.OpenWorkspaceAsync(fixture.Root).WaitAsync(TimeSpan.FromSeconds(20)), fixture.State.LastError);
                fixture.Session = await fixture.State.NewSessionAsync();
                fixture._settings = Assert.IsType<SwarmCodeSettingsHost>(fixture.State.Workspace!.Services.GetRequiredService<SwarmCore.Coding.Settings.IAgentSettingsHost>());
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }

        public async Task<SwarmCore.Coding.Settings.SettingsChangeResult> SaveAsync(string document, string json)
        {
            var snapshot = (await _settings.ReadAsync(null, default)).Single(x => x.Id == document);
            return await _settings.ApplyUserEditAsync(new(document, snapshot.Revision, JsonNode.Parse(json)!.AsObject()), default);
        }
        public Task AppliedAsync() => UntilAsync(() => !Pending && ReloadTask.IsCompleted);
        public async ValueTask DisposeAsync()
        {
            StartupRelease.TrySetResult(); PreparationRelease.TrySetResult(); ShellStartRelease.TrySetResult(); RollbackRelease.TrySetResult(); Turn.Release.TrySetResult();
            RetirementRelease.TrySetResult();
            if (State is not null)
            {
                var paths = State.Paths;
                await State.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
                using var pool = new SqliteConnection($"Data Source={Path.Combine(paths.RootDirectory, "services.db")}");
                SqliteConnection.ClearPool(pool);
            }
            await _scratch.DisposeAsync();
        }
    }
}
