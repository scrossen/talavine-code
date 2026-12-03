using System.Collections.Concurrent;
using System.Reflection;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using SwarmCode.App.Components.Chat;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace SwarmCode.App.Tests;

public sealed class TaskCommandPanelTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Explicit_run_uses_reviewed_checkout_and_keeps_agent_and_user_output_separate()
    {
        await using var renderer = new BunitContext();
        var control = new Commands("task", Path.GetFullPath("checked-worktree"));
        var agent = control.Add("agent", BackgroundShellKind.Agent, "agent-only output");
        var panel = Render(renderer, control);
        Assert.Empty(panel.FindAll("[aria-label='Command']"));
        await Click(panel, "Run command");
        await Input(panel, "Command", "echo hello");
        panel.WaitForAssertion(() => Assert.Contains(control.Binding.WorkingDirectory, panel.Markup), Wait);
        Assert.Empty(control.Starts);

        var renderedClick = await CaptureRunAsync(panel);
        await Input(panel, "Command", "echo edited");
        await panel.InvokeAsync(() => DispatchClickAsync(renderedClick));
        Assert.Empty(control.Starts);
        await Click(panel, "Run");
        Assert.Equal((control.Binding, "echo edited"), Assert.Single(control.Starts));
        var user = Assert.Single(control.Runs.Values, run => run.Kind == BackgroundShellKind.User);
        control.Output[user.Id] = new("<script>literal[1]</script>", 9, 0, 17);
        control.Publish(user.Id, BackgroundShellChangeKind.Output);
        panel.WaitForAssertion(() =>
        {
            Assert.Equal("true", Chip(panel, user.Id).GetAttribute("aria-pressed"));
            Assert.Contains("User", Chip(panel, user.Id).TextContent);
            Assert.Contains("Agent", Chip(panel, agent.Id).TextContent);
            Assert.Contains("<script>literal[1]</script>", panel.Find("pre").TextContent);
            Assert.Empty(panel.FindAll("script"));
            Assert.Contains("17 characters discarded", panel.Markup);
            Assert.Contains("9 retained characters outside", panel.Markup);
        }, Wait);

        await Input(panel, "Search output", "literal[1]");
        panel.WaitForAssertion(() => Assert.Contains("1 match in retained output", panel.Markup), Wait);
        Assert.Contains((user.Id, "literal[1]"), control.Searches);
        await Chip(panel, agent.Id).ClickAsync(new MouseEventArgs());
        panel.WaitForAssertion(() =>
        {
            Assert.Equal("agent-only output", panel.Find("pre").TextContent);
            Assert.Equal("true", Chip(panel, agent.Id).GetAttribute("aria-pressed"));
        }, Wait);
        control.Exit(agent.Id, 7);
        panel.WaitForAssertion(() => Assert.Contains("Exit code 7", Chip(panel, agent.Id).TextContent), Wait);
        await Click(panel, "Remove");
        panel.WaitForAssertion(() => Assert.Empty(panel.FindAll("[data-command-run='agent']")), Wait);
        Assert.False(control.Runs.ContainsKey(agent.Id));
        Assert.True(control.Runs[user.Id].IsRunning);
    }

    [Fact]
    public async Task Late_start_stays_with_original_task_and_old_actions_cannot_launch_again()
    {
        await using var renderer = new BunitContext();
        var first = new Commands("first", Path.GetFullPath("first-worktree")) { HoldStart = true };
        var second = new Commands("second", Path.GetFullPath("second-worktree"));
        var panel = Render(renderer, first);
        await Click(panel, "Run command");
        await Input(panel, "Command", "original command");
        panel.WaitForAssertion(() => Assert.False(Button(panel, "Run").HasAttribute("disabled")), Wait);
        var oldRun = await CaptureRunAsync(panel);
        var pending = Click(panel, "Run");
        await first.StartEntered.Task.WaitAsync(Wait);
        try
        {
            panel.Render(p => p.Add(c => c.Control, second).Add(c => c.SessionId, second.TaskId)
                .Add(c => c.AttachmentGeneration, 2));
            await Click(panel, "Run command");
            await Input(panel, "Command", "second draft");
            panel.WaitForAssertion(() => Assert.False(Button(panel, "Run").HasAttribute("disabled")), Wait);
            await panel.InvokeAsync(() => DispatchClickAsync(oldRun));
        }
        finally { first.ReleaseStart.TrySetResult(); }
        await pending.WaitAsync(Wait);
        Assert.Single(first.Starts);
        Assert.Empty(second.Starts);
        Assert.Equal("second draft", panel.Find("[aria-label='Command']").GetAttribute("value"));
        Assert.DoesNotContain("original command", panel.Markup);
        Assert.Empty(panel.FindAll("[data-command-run]"));

        var oldProcess = Assert.Single(first.Runs.Values);
        panel.Render(p => p.Add(c => c.Control, first).Add(c => c.SessionId, first.TaskId)
            .Add(c => c.AttachmentGeneration, 3));
        panel.WaitForAssertion(() => Assert.Contains("Running", Chip(panel, oldProcess.Id).TextContent), Wait);
        Assert.Empty(first.Stops);
        await Chip(panel, oldProcess.Id).ClickAsync(new MouseEventArgs());
        await Click(panel, "Stop");
        panel.WaitForAssertion(() => Assert.Contains("Stopped", Chip(panel, oldProcess.Id).TextContent), Wait);
        Assert.Equal(oldProcess.Id, Assert.Single(first.Stops));
    }

    [Fact]
    public async Task Lost_checkout_holds_launch_and_keeps_managed_stop_available()
    {
        await using var renderer = new BunitContext();
        var control = new Commands("task", Path.GetFullPath("lost-worktree"));
        var run = control.Add("agent", BackgroundShellKind.Agent, "visible while held");
        var panel = Render(renderer, control);
        await Click(panel, "Run command");
        await Input(panel, "Command", "do not start");
        panel.WaitForAssertion(() => Assert.False(Button(panel, "Run").HasAttribute("disabled")), Wait);
        var previousRun = await CaptureRunAsync(panel);
        control.BindingFailure = "This task’s working folder is unavailable.";
        panel.Render(p => p.Add(c => c.CheckoutRevision, 1));
        await panel.InvokeAsync(() => DispatchClickAsync(previousRun));
        panel.WaitForAssertion(() =>
        {
            Assert.True(Button(panel, "Run").HasAttribute("disabled"));
            Assert.Contains(control.BindingFailure, panel.Markup);
            Assert.Contains("visible while held", panel.Find("pre").TextContent);
        }, Wait);
        Assert.Empty(control.Starts);
        await Click(panel, "Stop");
        panel.WaitForAssertion(() => Assert.Contains("Stopped", Chip(panel, run.Id).TextContent), Wait);
        Assert.Equal(run.Id, Assert.Single(control.Stops));
    }

    [Fact]
    public async Task Output_bursts_coalesce_and_a_late_search_cannot_replace_a_newer_query()
    {
        await using var renderer = new BunitContext();
        var control = new Commands("task", Path.GetFullPath("worktree"));
        var run = control.Add("agent", BackgroundShellKind.Agent, "begin");
        var panel = Render(renderer, control);
        await Click(panel, "Run command");
        panel.WaitForAssertion(() => Assert.Equal("begin", panel.Find("pre").TextContent), Wait);
        var initialOutputKey = await CaptureOutputKeyAsync(panel);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        control.PauseSearch = async query =>
        {
            if (query != "old") return;
            read.TrySetResult();
            await release.Task;
        };
        await Input(panel, "Search output", "old");
        var oldQueryKey = await CaptureOutputKeyAsync(panel);
        Assert.NotEqual(initialOutputKey, oldQueryKey);
        await read.Task.WaitAsync(Wait);
        var before = control.Searches.Count;
        var renderCount = panel.RenderCount;
        object? newQueryKey = null;
        try
        {
            await Input(panel, "Search output", "new");
            newQueryKey = await CaptureOutputKeyAsync(panel);
            Assert.NotEqual(oldQueryKey, newQueryKey);
            control.Output[run.Id] = new("newest output", 32, 0, 0);
            await Task.Run(() =>
            {
                for (var i = 0; i < 200; i++) control.Publish(run.Id, BackgroundShellChangeKind.Output);
            });
        }
        finally { release.TrySetResult(); }

        panel.WaitForAssertion(() =>
        {
            Assert.Equal("newest output", panel.Find("pre").TextContent);
            Assert.Contains("1 match in retained output", panel.Markup);
            Assert.Contains("Starts at the first match.", panel.Markup);
        }, Wait);
        Assert.Equal(newQueryKey, await CaptureOutputKeyAsync(panel));
        Assert.InRange(control.Searches.Count - before, 1, 2);
        Assert.InRange(panel.RenderCount - renderCount, 1, 5);
    }

    private static IRenderedComponent<BackgroundShellStrip> Render(BunitContext renderer, Commands control) =>
        renderer.Render<BackgroundShellStrip>(p => p.Add(c => c.Control, control).Add(c => c.SessionId, control.TaskId));

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<BackgroundShellStrip> view, string label) =>
        Assert.Single(view.FindAll("button"), button => button.TextContent.Trim() == label);

    private static AngleSharp.Dom.IElement Chip(IRenderedComponent<BackgroundShellStrip> view, string id) =>
        view.Find($"[data-command-run='{id}']");

    private static Task Click(IRenderedComponent<BackgroundShellStrip> view, string label) =>
        Button(view, label).ClickAsync(new MouseEventArgs());

    private static Task Input(IRenderedComponent<BackgroundShellStrip> view, string label, string value) =>
        view.Find($"input[aria-label='{label}']").InputAsync(new ChangeEventArgs { Value = value });

    private static Task<object> CaptureRunAsync(IRenderedComponent<BackgroundShellStrip> view) =>
        view.InvokeAsync(() =>
        {
            var frames = CaptureProductionFrames(view.Instance);
            var label = Array.FindIndex(frames, frame => frame.FrameType == RenderTreeFrameType.Text && frame.TextContent == "Run"
                || frame.FrameType == RenderTreeFrameType.Markup && frame.MarkupContent == "Run");
            Assert.True(label >= 0);
            var button = Array.FindLastIndex(frames, label, frame => frame.FrameType == RenderTreeFrameType.Element && frame.ElementName == "button");
            return Assert.Single(frames[button..label],
                frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "onclick").AttributeValue;
        });

    private static Task<object> CaptureOutputKeyAsync(IRenderedComponent<BackgroundShellStrip> view) =>
        view.InvokeAsync(() => Assert.Single(CaptureProductionFrames(view.Instance),
            frame => frame.FrameType == RenderTreeFrameType.Element && frame.ElementName == "pre").ElementKey);

    [Fact]
    public async Task HideEntryWhenClosed_stays_hidden_when_idle_and_opens_from_host_actions()
    {
        await using var renderer = new BunitContext();
        var control = new Commands("task", Path.GetFullPath("compact-worktree"));
        var panel = renderer.Render<BackgroundShellStrip>(p => p
            .Add(c => c.Control, control)
            .Add(c => c.SessionId, control.TaskId)
            .Add(c => c.AttachmentGeneration, 1)
            .Add(c => c.HideEntryWhenClosed, true));

        Assert.Empty(panel.FindAll(".sess-command"));

        await panel.InvokeAsync(() => panel.Instance.ToggleCommandFromHost());
        Assert.Single(panel.FindAll(".sess-command"));
        Assert.Single(panel.FindAll("[aria-label='Command']"));

        await Click(panel, "×");
        Assert.Empty(panel.FindAll(".sess-command"));
    }

    private static RenderTreeFrame[] CaptureProductionFrames(BackgroundShellStrip strip)
    {
        using var builder = new RenderTreeBuilder();
        typeof(BackgroundShellStrip).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(strip, [builder]);
        var frames = builder.GetFrames();
        return frames.Array.Take(frames.Count).ToArray();
    }

    private static Task DispatchClickAsync(object callback) => callback switch
    {
        EventCallback action => action.InvokeAsync(new MouseEventArgs()),
        EventCallback<MouseEventArgs> action => action.InvokeAsync(new MouseEventArgs()),
        Func<Task> action => action(),
        _ => throw new InvalidOperationException("The rendered Run button has no click action.")
    };

    private sealed class Commands(string taskId, string worktree) : ITaskCommandControl
    {
        public string TaskId => taskId;
        public TaskCommandBinding Binding { get; } = new(taskId, Guid.NewGuid(), worktree, DateTime.UtcNow, worktree, null, null, "fixture");
        public string? BindingFailure { get; set; }
        public bool HoldStart { get; init; }
        public TaskCompletionSource StartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseStart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<string?, Task>? PauseSearch { get; set; }
        public ConcurrentDictionary<string, BackgroundShellInfo> Runs { get; } = new();
        public ConcurrentDictionary<string, TaskCommandOutput> Output { get; } = new();
        public ConcurrentQueue<(TaskCommandBinding Binding, string Command)> Starts { get; } = new();
        public ConcurrentQueue<(string Id, string? Search)> Searches { get; } = new();
        public ConcurrentQueue<string> Stops { get; } = new();
        public event Action<BackgroundShellChange>? Changed;

        public Task<TaskCommandBinding> ReadBindingAsync(CancellationToken ct = default) => BindingFailure is { } reason
            ? Task.FromException<TaskCommandBinding>(new InvalidOperationException(reason)) : Task.FromResult(Binding);

        public async Task<BackgroundShellInfo> StartAsync(TaskCommandBinding expected, string command, CancellationToken ct = default)
        {
            Starts.Enqueue((expected, command));
            // Once admitted, the fake launch remains with its task even if the view is canceled.
            var run = Add("user", BackgroundShellKind.User, "User output", command);
            StartEntered.TrySetResult();
            if (HoldStart) await ReleaseStart.Task;
            return run;
        }

        public IReadOnlyList<BackgroundShellInfo> List() => Runs.Values.OrderByDescending(run => run.StartedUtc).ToArray();

        public async Task<TaskCommandOutput> ReadOutputAsync(string id, string? search = null, CancellationToken ct = default)
        {
            Searches.Enqueue((id, search));
            var output = Output[id];
            if (PauseSearch is { } pause) await pause(search);
            return string.IsNullOrEmpty(search) ? output : output.Output.Contains(search, StringComparison.Ordinal)
                ? output with { MatchCount = 1 } : output with { Output = "", MatchCount = 0 };
        }

        public BackgroundShellInfo Stop(string id)
        {
            Stops.Enqueue(id);
            var stopped = Runs[id] = Runs[id] with { Status = BackgroundShellStatus.Stopped };
            Publish(id, BackgroundShellChangeKind.Stopped);
            return stopped;
        }

        public bool Remove(string id)
        {
            if (!Runs.TryRemove(id, out _)) return false;
            Publish(id, BackgroundShellChangeKind.Removed);
            return true;
        }

        public BackgroundShellInfo Add(string id, BackgroundShellKind kind, string output, string command = "agent command")
        {
            Output[id] = new(output, 0, 0, 0);
            var run = Runs[id] = new(id, TaskId, id, command, worktree, BackgroundShellStatus.Running, null,
                DateTime.UtcNow, null, output.Length) { Kind = kind };
            Publish(id, BackgroundShellChangeKind.Started);
            return run;
        }

        public void Exit(string id, int code)
        {
            Runs[id] = Runs[id] with { Status = BackgroundShellStatus.Exited, ExitCode = code };
            Publish(id, BackgroundShellChangeKind.Exited);
        }

        public void Publish(string id, BackgroundShellChangeKind kind) => Changed?.Invoke(new(TaskId, id, kind));
    }
}
