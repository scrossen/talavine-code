using System.Collections.Concurrent;
using System.Reflection;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using SwarmCode.App.Components.Chat;
using SwarmCore.Coding.Commands;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace SwarmCode.App.Tests;

public sealed class TaskProjectCommandsPanelTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Discovery_is_explicit_and_only_the_unchanged_saved_definition_can_run()
    {
        await using var renderer = new BunitContext();
        var commands = new Commands("first");
        var panel = Render(renderer, commands);
        await Click(panel, "Build / Run / Test");
        Assert.Empty(commands.Discoveries);
        await Input(panel, "Project folder in this checkout", "src/tests");
        await Click(panel, "Discover commands");
        Assert.Equal((commands.Binding, "src/tests"), Assert.Single(commands.Discoveries));
        Assert.Contains("multiple commands", panel.Markup);
        Assert.Contains("src/tests/package.json", panel.Markup);
        Assert.Contains("Choose which project to test.", panel.Markup);
        Assert.Empty(commands.Saves);
        Assert.Empty(commands.Starts);

        await SelectTest(panel);
        Assert.True(Button(panel, "Run saved revision").HasAttribute("disabled"));
        await Input(panel, "Executable", "runner");
        await Input(panel, "Argument 1", "literal spaces ; &");
        await Click(panel, "Add argument");
        await Input(panel, "Environment reference names", "CI_TOKEN\nCI_HOST");
        await Input(panel, "Timeout in seconds", "300");
        await Click(panel, "Save revision");
        var saved = Assert.Single(commands.Saves);
        Assert.Equal(0L, saved.Expected.Revision);
        Assert.Equal("runner", saved.Definition.Executable);
        Assert.Equal(new[] { "literal spaces ; &", "--report={reportPath}", "" }, saved.Definition.Arguments);
        Assert.Equal(new[] { "CI_TOKEN", "CI_HOST" }, saved.Definition.EnvironmentReferences);
        Assert.Equal("src/tests", saved.Definition.RelativeDirectory);
        Assert.Equal(300, saved.Definition.TimeoutSeconds);
        Assert.Equal(ProjectCommandExpectedEvidence.JUnit, saved.Definition.ExpectedEvidence);

        var staleRun = await CaptureActionAsync(panel, "Run saved revision");
        await Input(panel, "Argument 1", "unsaved edit");
        Assert.True(Button(panel, "Run saved revision").HasAttribute("disabled"));
        await panel.InvokeAsync(() => DispatchAsync(staleRun));
        Assert.Empty(commands.Starts);
        await Click(panel, "Discard edits");
        await Click(panel, "Run saved revision");
        Assert.Equal((commands.Binding, commands.Saved), Assert.Single(commands.Starts));
        panel.WaitForAssertion(() =>
        {
            Assert.Equal("task output", panel.Find("pre[aria-label='Command output']").TextContent);
            var chip = panel.Find("[data-command-run='project-run']");
            Assert.Equal("true", chip.GetAttribute("aria-pressed"));
            Assert.Contains("User", chip.TextContent);
            Assert.Contains("Running", panel.Markup);
        }, Wait);
        await Click(panel, "Stop");
        Assert.Equal(BackgroundShellStatus.Stopped, commands.List().Single().Status);
        panel.WaitForAssertion(() => Assert.Contains("Stopped", panel.Markup), Wait);
    }

    [Fact]
    public async Task Rapid_discover_and_review_use_the_latest_folder_and_selection()
    {
        await using var renderer = new BunitContext();
        var commands = new Commands("task");
        var panel = Render(renderer, commands);
        await Click(panel, "Build / Run / Test");
        var discover = await CaptureActionAsync(panel, "Discover commands");
        await Input(panel, "Project folder in this checkout", "src/tests");
        await panel.InvokeAsync(() => DispatchAsync(discover));
        Assert.Equal((commands.Binding, "src/tests"), Assert.Single(commands.Discoveries));
        // A captured raw callback may bypass the renderer's event dispatch.
        panel.Render();

        var review = await CaptureActionAsync(panel, "Review command");
        await Field(panel, "Project command").ChangeAsync(new ChangeEventArgs { Value = "test-a" });
        await panel.InvokeAsync(() => DispatchAsync(review));
        panel.Render();
        Assert.Equal("test-runner", Field(panel, "Executable").GetAttribute("value"));
        Assert.Empty(commands.Saves);
        Assert.Empty(commands.Starts);
    }

    [Fact]
    public async Task Rapid_save_uses_the_latest_draft_only_for_its_displayed_revision()
    {
        await using var renderer = new BunitContext();
        var commands = new Commands("task");
        var panel = Render(renderer, commands);
        await OpenReview(panel);
        var save = await CaptureActionAsync(panel, "Save revision");
        await Input(panel, "Argument 1", "literal latest draft");
        await panel.InvokeAsync(() => DispatchAsync(save));
        var saved = Assert.Single(commands.Saves);
        Assert.Equal(0L, saved.Expected.Revision);
        Assert.Equal("literal latest draft", saved.Definition.Arguments[0]);

        await Input(panel, "Argument 1", "edit of the new revision");
        await panel.InvokeAsync(() => DispatchAsync(save));
        Assert.Single(commands.Saves);
        Assert.Equal("edit of the new revision", Field(panel, "Argument 1").GetAttribute("value"));
        Assert.Empty(commands.Starts);
    }

    [Fact]
    public async Task Save_conflict_preserves_draft_and_requires_review_of_latest_revision()
    {
        await using var renderer = new BunitContext();
        var commands = new Commands("first");
        var panel = Render(renderer, commands);
        await OpenReview(panel);
        await Input(panel, "Argument 1", "my literal value");
        commands.Saved = commands.Saved with
        {
            Revision = 2,
            Definition = commands.Saved.Definition with { Arguments = ["competing value", "--report={reportPath}"] }
        };
        await Click(panel, "Save revision");
        Assert.Contains("The command changed.", panel.Markup);
        Assert.Equal("my literal value", Field(panel, "Argument 1").GetAttribute("value"));
        Assert.True(Button(panel, "Run saved revision").HasAttribute("disabled"));
        Assert.Empty(commands.Saves);

        await Click(panel, "Review latest revision");
        Assert.Contains("competing value", panel.Find(".sess-project-commands pre").TextContent);
        Assert.Equal("my literal value", Field(panel, "Argument 1").GetAttribute("value"));
        await Click(panel, "Save revision");
        var saved = Assert.Single(commands.Saves);
        Assert.Equal(2L, saved.Expected.Revision);
        Assert.Equal("my literal value", saved.Definition.Arguments[0]);
        Assert.Contains("Revision 3 saved.", panel.Markup);
        Assert.Empty(commands.Starts);
    }

    [Fact]
    public async Task Refresh_after_metadata_change_reloads_stable_candidate_and_keeps_draft_when_candidate_is_missing()
    {
        await using var renderer = new BunitContext();
        var commands = new Commands("first");
        var panel = Render(renderer, commands);
        await OpenReview(panel);
        await Click(panel, "Save revision");
        await Input(panel, "Executable", "my-test-runner");
        await Input(panel, "Argument 1", "  literal draft  ");
        await Input(panel, "Timeout in seconds", "00300");
        await Input(panel, "Environment reference names", "CI_TOKEN\n\nCI_HOST");
        commands.MetadataFingerprint = "updated-fingerprint";
        await Click(panel, "Save revision");
        Assert.Contains("Project metadata changed.", panel.Markup);

        commands.CandidateMissing = true;
        await Click(panel, "Review latest revision");
        Assert.Contains("no longer listed in the project metadata", panel.Markup);
        Assert.Equal("my-test-runner", Field(panel, "Executable").GetAttribute("value"));
        Assert.Equal("  literal draft  ", Field(panel, "Argument 1").GetAttribute("value"));
        Assert.True(Button(panel, "Run saved revision").HasAttribute("disabled"));

        commands.CandidateMissing = false;
        await Click(panel, "Review latest revision");
        Assert.Contains("fresh metadata argument", panel.Find(".sess-project-commands pre").TextContent);
        Assert.Equal("  literal draft  ", Field(panel, "Argument 1").GetAttribute("value"));
        Assert.Equal("00300", Field(panel, "Timeout in seconds").GetAttribute("value"));
        Assert.True(Button(panel, "Run saved revision").HasAttribute("disabled"));
        Assert.Equal(3, commands.Discoveries.Count);
        Assert.All(commands.Discoveries, call => Assert.Equal((commands.Binding, "."), call));

        await Click(panel, "Save revision");
        var saved = commands.Saves.Last();
        Assert.Equal("updated-fingerprint", saved.Expected.Candidate.MetadataFingerprint);
        Assert.Equal("my-test-runner", saved.Definition.Executable);
        Assert.Equal("  literal draft  ", saved.Definition.Arguments[0]);
        Assert.Equal(300, saved.Definition.TimeoutSeconds);
        Assert.Equal(new[] { "CI_TOKEN", "CI_HOST" }, saved.Definition.EnvironmentReferences);
        Assert.Empty(commands.Starts);
    }

    [Fact]
    public async Task Cleanup_pending_keeps_output_and_holds_stop_and_remove()
    {
        await using var renderer = new BunitContext();
        var commands = new Commands("task") { StopNeedsCleanup = true };
        var panel = Render(renderer, commands);
        await OpenReview(panel);
        await Click(panel, "Save revision");
        await Click(panel, "Run saved revision");
        panel.WaitForAssertion(() => Assert.NotNull(Button(panel, "Stop")), Wait);
        await Click(panel, "Stop");
        panel.WaitForAssertion(() =>
        {
            Assert.Contains("Cleanup pending", panel.Find(".sess-shell-panel__head").TextContent);
            Assert.Empty(panel.FindAll(".sess-shell-panel__actions button"));
            Assert.Equal("task output", panel.Find("pre[aria-label='Command output']").TextContent);
        }, Wait);
        commands.FinishCleanup();
        panel.WaitForAssertion(() =>
            Assert.Equal("Remove", Assert.Single(panel.FindAll(".sess-shell-panel__actions button")).TextContent.Trim()), Wait);
    }

    [Fact]
    public async Task Old_checkout_and_task_actions_cannot_admit_a_launch()
    {
        await using var renderer = new BunitContext();
        var first = new Commands("first");
        var panel = Render(renderer, first);
        await OpenReview(panel);
        await Click(panel, "Save revision");
        var oldCheckoutRun = await CaptureActionAsync(panel, "Run saved revision");
        panel.Render(p => p.Add(c => c.CheckoutRevision, 1));
        await panel.InvokeAsync(() => DispatchAsync(oldCheckoutRun));
        Assert.Empty(first.Starts);
        Assert.Empty(panel.FindAll(".sess-project-commands__review"));
        await Click(panel, "Discover commands");
        await SelectTest(panel);
        var oldTaskRun = await CaptureActionAsync(panel, "Run saved revision");

        var second = new Commands("second");
        panel.Render(p => p.Add(c => c.Control, second).Add(c => c.SessionId, second.TaskId)
            .Add(c => c.AttachmentGeneration, 2));
        await panel.InvokeAsync(() => DispatchAsync(oldTaskRun));
        Assert.Empty(first.Starts);
        Assert.Empty(second.Starts);
        Assert.Empty(panel.FindAll(".sess-project-commands"));
    }

    private static IRenderedComponent<BackgroundShellStrip> Render(BunitContext renderer, Commands control) =>
        renderer.Render<BackgroundShellStrip>(p => p.Add(c => c.Control, control).Add(c => c.SessionId, control.TaskId));

    private static async Task OpenReview(IRenderedComponent<BackgroundShellStrip> panel)
    {
        await Click(panel, "Build / Run / Test");
        await Click(panel, "Discover commands");
        await SelectTest(panel);
    }

    private static async Task SelectTest(IRenderedComponent<BackgroundShellStrip> panel)
    {
        await Field(panel, "Project command").ChangeAsync(new ChangeEventArgs { Value = "test-a" });
        await Click(panel, "Review command");
    }

    private static IElement Field(IRenderedComponent<BackgroundShellStrip> panel, string label) =>
        Assert.Single(panel.FindAll(".sess-project-commands label"),
            field => field.TextContent.TrimStart().StartsWith(label, StringComparison.Ordinal))
            .QuerySelector("input, textarea, select")!;

    private static IElement Button(IRenderedComponent<BackgroundShellStrip> panel, string text) =>
        Assert.Single(panel.FindAll("button"), button => button.TextContent.Trim() == text);

    private static Task Click(IRenderedComponent<BackgroundShellStrip> panel, string text) =>
        Button(panel, text).ClickAsync(new MouseEventArgs());

    private static Task Input(IRenderedComponent<BackgroundShellStrip> panel, string label, string value) =>
        Field(panel, label).InputAsync(new ChangeEventArgs { Value = value });

    private static Task<object> CaptureActionAsync(IRenderedComponent<BackgroundShellStrip> panel, string text) => panel.InvokeAsync(() =>
    {
        using var builder = new RenderTreeBuilder();
        typeof(TaskProjectCommandsPanel).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(panel.FindComponent<TaskProjectCommandsPanel>().Instance, [builder]);
        var rendered = builder.GetFrames();
        var frames = rendered.Array.Take(rendered.Count).ToArray();
        var label = Array.FindIndex(frames, frame =>
            frame.FrameType == RenderTreeFrameType.Text && frame.TextContent == text ||
            frame.FrameType == RenderTreeFrameType.Markup && frame.MarkupContent == text);
        Assert.True(label >= 0);
        var button = Array.FindLastIndex(frames, label, frame => frame.FrameType == RenderTreeFrameType.Element && frame.ElementName == "button");
        return Assert.Single(frames[button..label],
            frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "onclick").AttributeValue;
    });

    private static Task DispatchAsync(object callback) => callback switch
    {
        EventCallback action => action.InvokeAsync(new MouseEventArgs()),
        EventCallback<MouseEventArgs> action => action.InvokeAsync(new MouseEventArgs()),
        Func<Task> action => action(),
        _ => throw new InvalidOperationException("The rendered button has no action.")
    };

    private sealed class Commands(string taskId) : ITaskCommandControl, ITaskProjectCommandControl
    {
        private static readonly ProjectCommandCandidate Test = new("test-a", ProjectCommandPurpose.Test, "Test suite",
            "src/tests/package.json", "Test script", "test-runner", ["check", "--report={reportPath}"],
            "src/tests", TimeSpan.FromMinutes(2), ProjectCommandExpectedEvidence.JUnit, "fingerprint");

        private BackgroundShellInfo? _run;
        public string TaskId => taskId;
        public TaskCommandBinding Binding { get; } = new(taskId, Guid.NewGuid(), Path.GetFullPath(taskId), DateTime.UtcNow,
            Path.GetFullPath(taskId), null, null, "checked");
        public TaskProjectCommandRevision Saved { get; set; } = new(Test, 0, TaskProjectCommandDefinition.From(Test));
        public string MetadataFingerprint { get; set; } = Test.MetadataFingerprint;
        public bool CandidateMissing { get; set; }
        public bool StopNeedsCleanup { get; init; }
        public ConcurrentQueue<(TaskCommandBinding Binding, string Folder)> Discoveries { get; } = new();
        public ConcurrentQueue<(TaskProjectCommandRevision Expected, TaskProjectCommandDefinition Definition)> Saves { get; } = new();
        public ConcurrentQueue<(TaskCommandBinding Binding, TaskProjectCommandRevision Expected)> Starts { get; } = new();
        public event Action<BackgroundShellChange>? Changed;

        public Task<TaskCommandBinding> ReadBindingAsync(CancellationToken ct = default) => Task.FromResult(Binding);

        public Task<ProjectCommandDiscoveryResult> DiscoverAsync(TaskCommandBinding binding, string relativeDirectory = ".", CancellationToken ct = default)
        {
            Discoveries.Enqueue((binding, relativeDirectory));
            var current = Test with { MetadataFingerprint = MetadataFingerprint };
            var other = current with { Id = "test-b", DisplayName = "Other test suite", SourcePath = "src/tests/other.csproj" };
            return Task.FromResult(new ProjectCommandDiscoveryResult(relativeDirectory, CandidateMissing ? [other] : [current, other],
                [new("src/tests", "Choose which project to test.")], MetadataFingerprint));
        }

        public Task<TaskProjectCommandRevision> LoadAsync(TaskCommandBinding binding, ProjectCommandCandidate candidate,
            CancellationToken ct = default)
        {
            if (candidate.MetadataFingerprint != MetadataFingerprint) throw new InvalidOperationException("Project metadata changed.");
            return Task.FromResult(Saved.Candidate.MetadataFingerprint == candidate.MetadataFingerprint ? Saved :
                Saved with
                {
                    Candidate = candidate,
                    Definition = TaskProjectCommandDefinition.From(candidate) with { Arguments = ["fresh metadata argument", "--report={reportPath}"] },
                    RequiresSave = true
                });
        }

        public Task<TaskProjectCommandRevision> SaveAsync(TaskCommandBinding binding, TaskProjectCommandRevision expected,
            TaskProjectCommandDefinition definition, CancellationToken ct = default)
        {
            if (expected.Candidate.MetadataFingerprint != MetadataFingerprint)
                throw new InvalidOperationException("Project metadata changed.");
            if (expected.Revision != Saved.Revision)
                throw new InvalidOperationException("The command changed. Review the latest revision.");
            Saves.Enqueue((expected, definition));
            Saved = new(expected.Candidate, Saved.Revision + 1, definition);
            return Task.FromResult(Saved);
        }

        public Task<BackgroundShellInfo> RunAsync(TaskCommandBinding binding, TaskProjectCommandRevision expected, CancellationToken ct = default)
        {
            Starts.Enqueue((binding, expected));
            var run = _run = new BackgroundShellInfo("project-run", TaskId, "Tests", expected.Definition.Executable,
                Binding.WorkingDirectory, BackgroundShellStatus.Running, null, DateTime.UtcNow, null, 11)
                { Kind = BackgroundShellKind.ProjectCommand };
            Changed?.Invoke(new(TaskId, run.Id, BackgroundShellChangeKind.Started));
            return Task.FromResult(run);
        }

        public Task<BackgroundShellInfo> StartAsync(TaskCommandBinding expected, string command, CancellationToken ct = default) =>
            throw new InvalidOperationException("Project commands must use structured launch.");

        public IReadOnlyList<BackgroundShellInfo> List() => _run is { } run ? [run] : [];

        public Task<TaskCommandOutput> ReadOutputAsync(string id, string? search = null, CancellationToken ct = default) =>
            Task.FromResult(new TaskCommandOutput("task output", 0, 0, 0));

        public BackgroundShellInfo Stop(string id)
        {
            var stopped = _run = _run! with
            {
                Status = StopNeedsCleanup ? BackgroundShellStatus.CleanupPending : BackgroundShellStatus.Stopped
            };
            Changed?.Invoke(new(TaskId, id, StopNeedsCleanup ? BackgroundShellChangeKind.CleanupPending : BackgroundShellChangeKind.Stopped));
            return stopped;
        }

        public void FinishCleanup()
        {
            _run = _run! with { Status = BackgroundShellStatus.Stopped };
            Changed?.Invoke(new(TaskId, _run.Id, BackgroundShellChangeKind.Stopped));
        }

        public bool Remove(string id) => throw new NotSupportedException();
    }
}
