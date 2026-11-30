using System.Collections.Concurrent;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using SwarmCode.App.Components.Chat;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Commands;
using SwarmCore.Coding.Projects;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace SwarmCode.App.Tests;

public sealed class CheckoutPreparationPanelTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    private static readonly DateTimeOffset VerifiedAt = new(2026, 11, 23, 16, 0, 0, TimeSpan.Zero);
    private static readonly AgentProcedurePlannerRoute StartingRoute = new("Local coding", "Compatible-0123456789abcdef0123456789abcdef", "model-b");
    private static readonly AgentProcedurePlannerRoute ActualRoute = StartingRoute with { Model = "model-a" };

    [Fact]
    public async Task Reopening_the_task_recovers_nested_setup_and_can_stop_its_exact_run()
    {
        await using var renderer = new BunitContext();
        var first = new Host("first");
        var second = new Host("second");
        var panel = Render(renderer, first);
        await OpenAsync(panel);
        await panel.Find(".sess-project-commands input").InputAsync(new ChangeEventArgs { Value = "src/tests" });
        await ClickAsync(panel, "Discover commands");
        panel.WaitForAssertion(() => Assert.Contains("for src/tests", Preparation(panel).TextContent), Wait);
        panel.WaitForAssertion(() => Button(panel, "Prepare checkout"), Wait);
        Assert.Contains("Setup requires a saved test command", Preparation(panel).TextContent);
        Assert.DoesNotContain("Save a test command with a TRX or JUnit report first", Preparation(panel).TextContent);
        await ClickAsync(panel, "Prepare checkout");

        var start = Assert.Single(first.Starts);
        Assert.Equal((first.Binding, "src/tests", 0L), start);
        panel.WaitForAssertion(() => Assert.Contains("Step 1 of 2", Preparation(panel).TextContent), Wait);
        Assert.Equal("Setup steps", Preparation(panel).QuerySelector("progress")!.GetAttribute("aria-label"));
        var statusToken = first.Reads.Last().Token;
        await ClickAsync(panel, "Build / Run / Test");
        Assert.True(statusToken.IsCancellationRequested);
        Assert.Empty(panel.FindAll("section[aria-label='Prepare checkout']"));

        Navigate(panel, second, 2);
        await OpenAsync(panel);
        Assert.DoesNotContain("src/tests", Preparation(panel).TextContent);
        Assert.Empty(first.Stops);

        Navigate(panel, first, 3);
        await OpenAsync(panel);
        panel.WaitForAssertion(() => Assert.Contains("src/tests · Running commands", Preparation(panel).TextContent), Wait);
        Assert.Equal(".", first.Reads.Last().Folder);
        await ClickAsync(panel, "Stop setup");
        Assert.Equal((first.Binding, first.RunId), Assert.Single(first.Stops));
        panel.WaitForAssertion(() => Assert.Contains("Setup stopped", Preparation(panel).TextContent), Wait);
        Assert.Empty(second.Stops);
    }

    [Fact]
    public async Task A_delayed_read_cannot_replace_state_in_another_task()
    {
        await using var renderer = new BunitContext();
        var read = new TaskCompletionSource<CheckoutPreparationState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Host("first") { DelayRead = read.Task };
        var second = new Host("second") { State = new(8, null, [], true) };
        var panel = Render(renderer, first);
        await OpenAsync(panel);
        await first.ReadCalled.Task.WaitAsync(Wait);
        var oldToken = first.Reads.First().Token;

        Navigate(panel, second, 2);
        await OpenAsync(panel);
        panel.WaitForAssertion(() => Assert.Contains("A previous setup needs inspection", Preparation(panel).TextContent), Wait);
        Assert.True(oldToken.IsCancellationRequested);
        // This adapter deliberately completes after cancellation. The earlier task must still stay offscreen.
        read.SetResult(new(3, null, [], false) { Activity = new(first.RunId, "first/folder", "failed", 0, 0, "first task error") });
        await first.ReadReturned.Task.WaitAsync(Wait);
        await panel.InvokeAsync(() => { });
        Assert.Contains("needs inspection", Preparation(panel).TextContent);
        Assert.DoesNotContain("first task error", Preparation(panel).TextContent);
        Assert.Empty(panel.FindAll("progress"));
        Assert.DoesNotContain(Preparation(panel).QuerySelectorAll("button"), button => button.TextContent.Trim() == "Prepare checkout");
    }

    [Fact]
    public async Task A_start_admitted_after_navigation_keeps_running_without_the_view()
    {
        await using var renderer = new BunitContext();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Host("first") { DelayStart = release.Task };
        var second = new Host("second");
        var panel = Render(renderer, first);
        await OpenAsync(panel);
        panel.WaitForAssertion(() => Button(panel, "Prepare checkout"), Wait);
        var click = ClickAsync(panel, "Prepare checkout");
        await first.StartCalled.Task.WaitAsync(Wait);
        Navigate(panel, second, 2);
        await OpenAsync(panel);
        release.SetResult();
        await click.WaitAsync(Wait);

        Assert.Equal("running", first.State.Activity?.Phase);
        Assert.False(first.StartToken.CanBeCanceled);
        Assert.DoesNotContain("Running commands", Preparation(panel).TextContent);
        Assert.Empty(second.Starts);
        Assert.Empty(first.Stops);
    }

    [Fact]
    public async Task Rollback_conflict_refreshes_history_and_preserves_selection_without_retrying()
    {
        await using var renderer = new BunitContext();
        var previous = new CheckoutPreparationRevision(Guid.NewGuid(), VerifiedAt, true);
        var current = new CheckoutPreparationRevision(Guid.NewGuid(), VerifiedAt.AddHours(1), true);
        var host = new Host("task") { State = new(5, current.Id, [previous, current], false), ConflictOnce = true };
        var panel = Render(renderer, host);
        await OpenAsync(panel);
        panel.WaitForAssertion(() => Assert.Equal("Setup history", Preparation(panel).QuerySelector("summary")!.TextContent), Wait);
        var selector = () => Preparation(panel).QuerySelector("select")!;
        await selector().ChangeAsync(new ChangeEventArgs { Value = previous.Id.ToString() });
        await ClickAsync(panel, "Use selected setup");

        Assert.Equal((host.Binding, ".", 5L, previous.Id), Assert.Single(host.Restores));
        Assert.Equal(previous.Id.ToString(), selector().GetAttribute("value"));
        Assert.Contains("The saved setup changed", Preparation(panel).QuerySelector("[role='alert']")!.TextContent);
        await ClickAsync(panel, "Use selected setup");
        Assert.Equal((host.Binding, ".", 6L, previous.Id), host.Restores.Last());
        Assert.Equal(previous.Id, host.State.ActiveRevisionId);
        Assert.Contains("Selected setup restored", Preparation(panel).TextContent);
    }

    [Fact]
    public async Task Inspection_uses_displayed_state_and_keeps_unverified_setup_on_hold()
    {
        await using var renderer = new BunitContext();
        var host = new Host("task") { State = new(4, null, [], true) { InspectionId = Guid.NewGuid() } };
        var panel = Render(renderer, host);
        await OpenAsync(panel);
        panel.WaitForAssertion(() => Button(panel, "Check saved results"), Wait);
        Assert.Contains("without rerunning commands", Preparation(panel).TextContent);
        await ClickAsync(panel, "Check saved results");
        Assert.Equal((host.Binding, ".", 4L), Assert.Single(host.Inspections));
        Assert.Contains("The last command could not be verified", Preparation(panel).QuerySelector("[role='alert']")!.TextContent);
        Assert.Contains("needs inspection", Preparation(panel).TextContent);
        Assert.Empty(host.Starts);
    }

    [Fact]
    public async Task Held_setup_after_reopen_identifies_the_command_and_retains_an_evidence_reference()
    {
        await using var renderer = new BunitContext();
        var pending = new CheckoutPreparationPendingCommand(Guid.NewGuid(), "Build inventory app", null);
        var host = new Host("reopened") { State = new(4, null, [], true) { PendingCommand = pending } };
        var panel = Render(renderer, host);
        await OpenAsync(panel);
        panel.WaitForAssertion(() => Assert.Contains("Check the result of Build inventory app", Preparation(panel).TextContent), Wait);

        var section = Preparation(panel);
        var evidence = Assert.Single(section.QuerySelectorAll("details"), detail =>
            detail.QuerySelector("summary")?.TextContent == "Command evidence");
        Assert.Equal(pending.InvocationId.ToString(), evidence.QuerySelector("code")!.TextContent);
        Assert.DoesNotContain(section.QuerySelectorAll("button"), button =>
            button.TextContent.Trim() is "Prepare checkout" or "Check saved results" or "Open command run");
        Assert.Empty(host.Starts);
        Assert.Empty(host.Inspections);
    }

    [Fact]
    public async Task Opening_held_command_evidence_selects_the_exact_retained_run_without_executing_it()
    {
        await using var renderer = new BunitContext();
        var pending = new CheckoutPreparationPendingCommand(Guid.NewGuid(), "Build inventory app", "held-build");
        var host = new Host("task") { State = new(7, null, [], true) { PendingCommand = pending } };
        var exact = new BackgroundShellInfo("held-build", host.TaskId, "Build inventory app", "build", host.Binding.WorkingDirectory,
            BackgroundShellStatus.Exited, 0, VerifiedAt.UtcDateTime, VerifiedAt.UtcDateTime, 4)
            { Kind = BackgroundShellKind.ProjectCommand, ProjectInvocation = pending.InvocationId };
        host.CommandRuns = [exact with { Id = "another-build", ProjectInvocation = Guid.NewGuid() }, exact];
        var panel = Render(renderer, host);
        await OpenAsync(panel);
        panel.WaitForAssertion(() => Button(panel, "Open command run"), Wait);
        await ClickAsync(panel, "Open command run");

        panel.WaitForAssertion(() => Assert.Equal("true", panel.Find("[data-command-run='held-build']").GetAttribute("aria-pressed")), Wait);
        Assert.Equal("false", panel.Find("[data-command-run='another-build']").GetAttribute("aria-pressed"));
        Assert.Empty(host.Starts);
        Assert.Empty(host.Stops);
        Assert.Empty(host.Inspections);
    }

    [Theory]
    [InlineData(true, "Saved steps reused.")]
    [InlineData(false, "New setup verified and saved.")]
    public async Task Completed_setup_exposes_report_counts_and_distinguishes_replay(bool replayed, string label)
    {
        await using var renderer = new BunitContext();
        var revision = new CheckoutPreparationRevision(Guid.NewGuid(), VerifiedAt, true);
        var host = new Host("task");
        var evidence = new CodingTestEvidence(host.RunId, CodingTestReportKind.JUnit, CodingTestRunStatus.Passed, "Tests passed.", VerifiedAt, VerifiedAt)
            { Counts = new(3, 2, 2, 0, 0, 1) };
        host.State = new(1, revision.Id, [revision], false)
        {
            Activity = new(host.RunId, ".", "passed", 2, 2, Result: new CheckoutPreparationResult(replayed, revision.Id, ["test-id"], evidence,
                StartingRoute.Lane, ActualRoute.Lane) { StartingRoute = StartingRoute, ActualRoute = ActualRoute })
        };
        var panel = Render(renderer, host);
        await OpenAsync(panel);
        panel.WaitForAssertion(() => Assert.Contains(label, Preparation(panel).TextContent), Wait);
        Assert.Contains("JUnit report · 2 passed · 1 skipped", Preparation(panel).TextContent);
        Assert.Equal("polite", Preparation(panel).QuerySelector("[role='status'][aria-live]")!.GetAttribute("aria-live"));
        Assert.DoesNotContain(revision.Id.ToString(), Preparation(panel).TextContent);
        Assert.DoesNotContain(host.RunId.ToString(), Preparation(panel).TextContent);
        Assert.Equal(!replayed, Preparation(panel).TextContent.Contains("Plan learned by Local coding / model-a", StringComparison.Ordinal));
        Assert.Equal(!replayed, Preparation(panel).TextContent.Contains("Starting choice Local coding / model-b", StringComparison.Ordinal));
        Assert.DoesNotContain(ActualRoute.Provider, Preparation(panel).TextContent);
    }

    [Fact]
    public async Task Reopened_history_credits_the_learning_model_when_the_starting_model_shared_its_lane()
    {
        await using var renderer = new BunitContext();
        var stored = new CheckoutPreparationRevision(Guid.NewGuid(), VerifiedAt, true)
            { StartingRoute = StartingRoute, ActualRoute = ActualRoute };
        var host = new Host("reopened") { State = new(3, stored.Id, [stored], false) };
        var panel = Render(renderer, host);
        await OpenAsync(panel);
        panel.WaitForAssertion(() => Assert.Contains("Learned by Local coding / model-a", Preparation(panel).QuerySelectorAll("option")[1].TextContent), Wait);
        Assert.Contains("Original starting choice Local coding / model-b", Preparation(panel).TextContent);
        Assert.DoesNotContain(ActualRoute.Provider, Preparation(panel).TextContent);
        Assert.DoesNotContain("Plan learned by", Preparation(panel).TextContent);
        Assert.Empty(host.Starts);
    }

    [Fact]
    public async Task Visible_progress_uses_the_activity_read_and_refreshes_full_history_once_at_completion()
    {
        await using var renderer = new BunitContext();
        var host = new Host("task");
        var panel = Render(renderer, host);
        await OpenAsync(panel);
        panel.WaitForAssertion(() => Button(panel, "Prepare checkout"), Wait);
        host.State = host.State with { Activity = new(host.RunId, ".", "running", 1, 2) };
        panel.WaitForAssertion(() => Assert.Contains("Step 1 of 2", Preparation(panel).TextContent), Wait);
        Assert.Single(host.Reads);

        var revision = new CheckoutPreparationRevision(Guid.NewGuid(), VerifiedAt, true);
        host.State = new(7, revision.Id, [revision], false) { Activity = new(host.RunId, ".", "passed", 2, 2) };
        panel.WaitForAssertion(() => Button(panel, "Run saved setup"), Wait);
        Assert.Equal(2, host.Reads.Count);
        Assert.True(host.ActivityReads >= 2);
    }

    private static IRenderedComponent<BackgroundShellStrip> Render(BunitContext renderer, Host host) =>
        renderer.Render<BackgroundShellStrip>(p => p.Add(c => c.Control, host).Add(c => c.SessionId, host.TaskId));

    private static void Navigate(IRenderedComponent<BackgroundShellStrip> panel, Host host, int generation) =>
        panel.Render(p => p.Add(c => c.Control, host).Add(c => c.SessionId, host.TaskId).Add(c => c.AttachmentGeneration, generation));

    private static async Task OpenAsync(IRenderedComponent<BackgroundShellStrip> panel)
    {
        await ClickAsync(panel, "Build / Run / Test");
        panel.WaitForAssertion(() => Preparation(panel), Wait);
    }

    private static IElement Preparation(IRenderedComponent<BackgroundShellStrip> panel) => panel.Find("section[aria-label='Prepare checkout']");

    private static IElement Button(IRenderedComponent<BackgroundShellStrip> panel, string label) =>
        Assert.Single(panel.FindAll("button"), button => button.TextContent.Trim() == label);

    private static Task ClickAsync(IRenderedComponent<BackgroundShellStrip> panel, string label) => Button(panel, label).ClickAsync(new MouseEventArgs());

    private sealed class Host(string taskId) : ITaskCommandControl, ITaskProjectCommandControl, ITaskCheckoutPreparation
    {
        private CheckoutPreparationState _state = new(0, null, [], false);
        private int _activityReads;
        public CheckoutPreparationState State { get => Volatile.Read(ref _state); set => Volatile.Write(ref _state, value); }
        public int ActivityReads => Volatile.Read(ref _activityReads);
        public ConcurrentQueue<(TaskCommandBinding Binding, string Folder, CancellationToken Token)> Reads { get; } = new();
        public ConcurrentQueue<(TaskCommandBinding Binding, string Folder, long Version)> Starts { get; } = new();
        public ConcurrentQueue<(TaskCommandBinding Binding, Guid Run)> Stops { get; } = new();
        public ConcurrentQueue<(TaskCommandBinding Binding, string Folder, long Version, Guid Revision)> Restores { get; } = new();
        public ConcurrentQueue<(TaskCommandBinding Binding, string Folder, long Version)> Inspections { get; } = new();
        public bool ConflictOnce { get; set; }
        public Task<CheckoutPreparationState>? DelayRead { get; init; }
        public Task? DelayStart { get; init; }
        public IReadOnlyList<BackgroundShellInfo> CommandRuns { get; set; } = [];
        public TaskCompletionSource ReadCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReadReturned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StartCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken StartToken { get; private set; }
        public string TaskId => taskId;
        public Guid RunId { get; } = Guid.NewGuid();
        public TaskCommandBinding Binding { get; } = new(taskId, Guid.NewGuid(), Path.GetFullPath(taskId), VerifiedAt.UtcDateTime,
            Path.GetFullPath(taskId), null, null, "checked");
        public event Action<BackgroundShellChange>? Changed { add { } remove { } }

        public async Task<CheckoutPreparationState> GetPreparationAsync(TaskCommandBinding binding, string relativeDirectory, CancellationToken ct = default)
        {
            Reads.Enqueue((binding, relativeDirectory, ct));
            ReadCalled.TrySetResult();
            try { return DelayRead is { } delayed ? await delayed : State; }
            finally { ReadReturned.TrySetResult(); }
        }

        public Task<CheckoutPreparationActivity?> GetPreparationActivityAsync(TaskCommandBinding binding, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _activityReads);
            return Task.FromResult(State.Activity);
        }

        public async Task<Guid> StartPreparationAsync(TaskCommandBinding binding, string relativeDirectory, long expectedVersion, CancellationToken ct = default)
        {
            StartToken = ct;
            Starts.Enqueue((binding, relativeDirectory, expectedVersion));
            StartCalled.TrySetResult();
            if (DelayStart is { } delayed) await delayed.WaitAsync(ct);
            State = State with { Activity = new(RunId, relativeDirectory, "running", 1, 2) };
            return RunId;
        }

        public Task StopPreparationAsync(TaskCommandBinding binding, Guid runId, CancellationToken ct = default)
        {
            Stops.Enqueue((binding, runId));
            State = State with { Activity = State.Activity! with { Phase = "stopped" } };
            return Task.CompletedTask;
        }

        public Task InspectPreparationAsync(TaskCommandBinding binding, string relativeDirectory, long expectedVersion, CancellationToken ct = default)
        {
            Inspections.Enqueue((binding, relativeDirectory, expectedVersion));
            throw new InvalidOperationException("The last command could not be verified from retained evidence.");
        }

        public Task RollbackPreparationAsync(TaskCommandBinding binding, string relativeDirectory, long expectedVersion, Guid revisionId,
            CancellationToken ct = default)
        {
            Restores.Enqueue((binding, relativeDirectory, expectedVersion, revisionId));
            if (ConflictOnce)
            {
                ConflictOnce = false;
                State = State with { Version = expectedVersion + 1 };
                throw new InvalidOperationException("The saved setup changed. Review the latest setup history.");
            }
            State = State with { Version = expectedVersion + 1, ActiveRevisionId = revisionId };
            return Task.CompletedTask;
        }

        public Task<TaskCommandBinding> ReadBindingAsync(CancellationToken ct = default) => Task.FromResult(Binding);
        public Task<ProjectCommandDiscoveryResult> DiscoverAsync(TaskCommandBinding binding, string relativeDirectory = ".", CancellationToken ct = default)
            => Task.FromResult(new ProjectCommandDiscoveryResult(relativeDirectory, [], [], "metadata"));
        public IReadOnlyList<BackgroundShellInfo> List() => CommandRuns;
        public Task<TaskProjectCommandRevision> LoadAsync(TaskCommandBinding binding, ProjectCommandCandidate candidate, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<TaskProjectCommandRevision> SaveAsync(TaskCommandBinding binding, TaskProjectCommandRevision expected,
            TaskProjectCommandDefinition definition, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<BackgroundShellInfo> RunAsync(TaskCommandBinding binding, TaskProjectCommandRevision expected, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<BackgroundShellInfo> StartAsync(TaskCommandBinding expected, string command, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<TaskCommandOutput> ReadOutputAsync(string id, string? search = null, CancellationToken ct = default)
            => Task.FromResult(new TaskCommandOutput("Held command output", 0, 0, 0));
        public BackgroundShellInfo Stop(string id) => throw new NotSupportedException();
        public bool Remove(string id) => throw new NotSupportedException();
    }
}
