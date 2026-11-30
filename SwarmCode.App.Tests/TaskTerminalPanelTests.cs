using System.Collections.Concurrent;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using SwarmCode.App.Components.Chat;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace SwarmCode.App.Tests;

public sealed class TaskTerminalPanelTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(8);

    [Fact]
    public async Task Shared_pane_switch_detaches_old_callbacks_and_reattaches_the_same_session()
    {
        await using var context = new BunitContext();
        PrepareRenderer(context);
        var control = new Terminals("first");
        var strip = context.Render<BackgroundShellStrip>(p => p.Add(c => c.Control, control)
            .Add(c => c.SessionId, control.TaskId).Add(c => c.AttachmentGeneration, 1));
        if (!WindowsPseudoConsole.IsSupported)
        {
            Assert.DoesNotContain(strip.FindAll("button"), button => button.TextContent == "Terminal");
            return;
        }

        await Click(strip, "Terminal");
        Assert.Empty(control.Launches);
        strip.WaitForAssertion(() => Assert.False(Button(strip, "New terminal").HasAttribute("disabled")), Wait);
        Assert.Contains(control.Binding.WorkingDirectory, strip.Markup);
        await Click(strip, "New terminal");
        strip.WaitForAssertion(() => Assert.DoesNotContain("Input paused", strip.Markup), Wait);
        var firstView = strip.FindComponent<TaskTerminalPanel>().Instance;
        var firstKey = ScreenKey(strip);
        var session = Assert.Single(control.ListTerminals());
        Assert.Equal((control.Binding, 80, 24), Assert.Single(control.Launches));
        await strip.InvokeAsync(async () => Assert.True(await firstView.WriteTerminal(firstKey, [3])));

        await Click(strip, "Run command");
        Assert.Empty(strip.FindAll("[aria-label='Task terminal']"));
        Assert.Single(strip.FindAll("input[aria-label='Command']"));
        var oneShot = control.OneShot;
        strip.WaitForAssertion(() => Assert.Single(strip.FindAll($"[data-command-run='{oneShot.Id}']")), Wait);
        Assert.DoesNotContain(strip.FindAll("[data-command-run]"), button => button.GetAttribute("data-command-run") == session.Info.Id);
        await strip.InvokeAsync(async () => Assert.False(await firstView.ResizeTerminal(firstKey, 90, 27)));
        Assert.Empty(control.Resizes);
        Assert.Empty(control.Stops);
        Assert.True(Assert.Single(control.ListTerminals()).Info.IsRunning);

        control.CanStart = false;
        await Click(strip, "Terminal");
        strip.WaitForAssertion(() =>
        {
            Assert.Equal("true", strip.Find($"[data-terminal-session='{session.Info.Id}']").GetAttribute("aria-pressed"));
            Assert.True(Button(strip, "New terminal").HasAttribute("disabled"));
            Assert.DoesNotContain("Input paused", strip.Markup);
        }, Wait);
        Assert.Empty(strip.FindAll("input[aria-label='Command']"));
        Assert.NotEqual(firstKey, ScreenKey(strip));
        Assert.Single(control.Launches);
        var nextView = strip.FindComponent<TaskTerminalPanel>().Instance;
        await strip.InvokeAsync(async () => Assert.False(await nextView.WriteTerminal(firstKey, [88])));
        var input = Assert.Single(control.Inputs);
        Assert.Equal(session.Info.Id, input.Id);
        Assert.Equal(new byte[] { 3 }, input.Data);
        await Click(strip, "Stop");
        strip.WaitForAssertion(() =>
        {
            Assert.Contains("Stopping. Checking processes.", strip.Markup);
            Assert.True(Button(strip, "Stop").HasAttribute("disabled"));
            Assert.DoesNotContain(strip.FindAll("button"), button => button.TextContent == "Close terminal");
        }, Wait);
        Assert.Equal(session.Info.Id, Assert.Single(control.Stops));
        await strip.InvokeAsync(async () => Assert.False(await nextView.WriteTerminal(ScreenKey(strip), [88])));
        control.CompleteStop(session.Info.Id);
        strip.WaitForAssertion(() => Assert.Contains("Some terminal output could not be captured.", strip.Markup), Wait);
        await Click(strip, "Close terminal");
        strip.WaitForAssertion(() => Assert.Empty(strip.FindAll("[data-terminal-session]")), Wait);
        Assert.Empty(control.ListTerminals());
    }

    [Fact]
    public async Task History_gap_pauses_input_until_reconstruction_is_acknowledged_and_retires_old_task_view()
    {
        await using var context = new BunitContext();
        var renderer = new HeldResetRenderer();
        context.Services.AddSingleton<IJSRuntime>(renderer);
        var one = new Terminals("one");
        var two = new Terminals("two");
        var terminal = context.Render<TaskTerminalPanel>(p => p.Add(c => c.Control, one).Add(c => c.AttachmentGeneration, 1));
        terminal.WaitForAssertion(() => Assert.False(Button(terminal, "New terminal").HasAttribute("disabled")), Wait);
        await Click(terminal, "New terminal");
        terminal.WaitForAssertion(() => Assert.DoesNotContain("Input paused", terminal.Markup), Wait);
        var key = ScreenKey(terminal);
        await terminal.InvokeAsync(async () => Assert.True(await terminal.Instance.WriteTerminal(key, [7])));
        var session = Assert.Single(one.ListTerminals()).Info;
        one.PublishPage(session.Id, 0, new([65, 66, 67], 12, 9, false, 12));
        Assert.True(await renderer.ReplayingReset.Task.WaitAsync(Wait));
        terminal.WaitForAssertion(() =>
        {
            Assert.Contains("Input paused", terminal.Markup);
            Assert.Contains("Older output was dropped", terminal.Markup);
        }, Wait);
        await terminal.InvokeAsync(async () => Assert.False(await terminal.Instance.WriteTerminal(key, [3])));
        Assert.Equal(new byte[] { 7 }, Assert.Single(one.Inputs).Data);
        renderer.Acknowledge.TrySetResult(true);
        terminal.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("Input paused", terminal.Markup);
            Assert.Contains("rebuilt from retained output", terminal.Markup);
        }, Wait);
        await terminal.InvokeAsync(async () => Assert.True(await terminal.Instance.ResizeTerminal(key, 60, 10)));
        Assert.Equal((session.Id, 60, 10), Assert.Single(one.Resizes));

        terminal.Render(p => p.Add(c => c.Control, two).Add(c => c.AttachmentGeneration, 2));
        await terminal.InvokeAsync(async () => Assert.False(await terminal.Instance.WriteTerminal(key, [3])));
        Assert.Empty(two.Inputs);
        Assert.Empty(two.Launches);
        Assert.Empty(terminal.FindAll("[data-terminal-session]"));
        Assert.True(Assert.Single(one.ListTerminals()).Info.IsRunning);
    }

    [Fact]
    public async Task Detached_input_callback_settles_and_only_its_terminal_keeps_the_notice_until_dismissed()
    {
        await using var context = new BunitContext();
        var renderer = new HeldResetRenderer();
        context.Services.AddSingleton<IJSRuntime>(renderer);
        var original = new Terminals("original") { NextTerminalId = "same-id" };
        var second = new Terminals("second") { NextTerminalId = "same-id" };
        var panel = context.Render<TaskTerminalPanel>(p => p.Add(c => c.Control, original).Add(c => c.AttachmentGeneration, 1));
        panel.WaitForAssertion(() => Assert.False(Button(panel, "New terminal").HasAttribute("disabled")), Wait);
        await Click(panel, "New terminal");
        panel.WaitForAssertion(() => Assert.DoesNotContain("Input paused", panel.Markup), Wait);
        var originalKey = ScreenKey(panel);
        original.HoldInput = true;
        bool? accepted = null;
        var callback = panel.InvokeAsync(async () => { accepted = await panel.Instance.WriteTerminal(originalKey, [3]); });
        await original.InputEntered.Task.WaitAsync(Wait);
        var disposal = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        renderer.NextDetach = disposal;
        try
        {
            panel.Render(p => p.Add(c => c.Control, second).Add(c => c.AttachmentGeneration, 2));
            await callback.WaitAsync(Wait);
            Assert.False(accepted);
            Assert.False(original.ReleaseInput.Task.IsCompleted);
            panel.WaitForAssertion(() => Assert.False(Button(panel, "New terminal").HasAttribute("disabled")), Wait);
            await Click(panel, "New terminal");
            panel.WaitForAssertion(() =>
            {
                Assert.NotEqual(originalKey, ScreenKey(panel));
                Assert.DoesNotContain("Input paused", panel.Markup);
                Assert.Empty(panel.FindAll(".sess-terminal__receipt"));
            }, Wait);

            panel.Render(p => p.Add(c => c.Control, original).Add(c => c.AttachmentGeneration, 3));
            panel.WaitForAssertion(() => Assert.Contains("Input paused", panel.Markup), Wait);
            disposal.TrySetResult(3);
            panel.WaitForAssertion(() =>
            {
                Assert.Contains("Queued terminal input was discarded.", panel.Markup);
                Assert.Contains("Input in progress may have reached the shell.", panel.Markup);
                Assert.DoesNotContain("Input paused", panel.Markup);
            }, Wait);
            Assert.Single(original.Inputs);
            Assert.Empty(second.Inputs);
            await Click(panel, "Dismiss");
            panel.WaitForAssertion(() => Assert.Empty(panel.FindAll(".sess-terminal__receipt")), Wait);
            panel.Render(p => p.Add(c => c.Control, original).Add(c => c.AttachmentGeneration, 4));
            panel.WaitForAssertion(() =>
            {
                Assert.Single(panel.FindAll("[data-terminal-view]"));
                Assert.DoesNotContain("Input paused", panel.Markup);
                Assert.Empty(panel.FindAll(".sess-terminal__receipt"));
            }, Wait);
        }
        finally
        {
            disposal.TrySetResult(3);
            original.ReleaseInput.TrySetResult();
        }
    }

    private static BunitJSModuleInterop PrepareRenderer(BunitContext context)
    {
        var module = context.JSInterop.SetupModule("./js/task-terminal.js");
        var renderer = module.SetupModule("create", _ => true);
        renderer.Setup<bool>("setInput", _ => true).SetResult(true);
        renderer.Setup<int>("dispose", _ => true).SetResult(0);
        return renderer;
    }

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<Microsoft.AspNetCore.Components.IComponent> panel, string label)
        => Assert.Single(panel.FindAll("button"), button => button.TextContent.Trim() == label);

    private static Task Click(IRenderedComponent<Microsoft.AspNetCore.Components.IComponent> panel, string label)
        => panel.InvokeAsync(() => Button(panel, label).ClickAsync(new MouseEventArgs()));

    private static string ScreenKey(IRenderedComponent<Microsoft.AspNetCore.Components.IComponent> panel)
        => Assert.IsType<string>(panel.Find("[data-terminal-view]").GetAttribute("data-terminal-view"));

    private sealed class HeldResetRenderer : IJSRuntime, IJSObjectReference
    {
        public TaskCompletionSource<bool> ReplayingReset { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Acknowledge { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int>? NextDetach { private get; set; }

        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
            => InvokeAsync<T>(identifier, CancellationToken.None, args);

        public async ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier is "import" or "create") return (T)(object)this;
            if (identifier == "write" && args is { Length: 4 } && args[3] is true)
            {
                ReplayingReset.TrySetResult(args[2] is true);
                return (T)(object)await Acknowledge.Task.WaitAsync(cancellationToken);
            }
            if (identifier is "setInput" or "write") return (T)(object)true;
            if (identifier == "dispose")
            {
                var pending = NextDetach;
                NextDetach = null;
                return (T)(object)(pending is null ? 0 : await pending.Task.WaitAsync(cancellationToken));
            }
            throw new InvalidOperationException($"Unexpected terminal interop method {identifier}.");
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Terminals : ITaskCommandControl, ITaskTerminalControl
    {
        private readonly ConcurrentDictionary<string, BackgroundShellInfo> _terminals = new();
        private readonly ConcurrentDictionary<long, TaskTerminalOutput> _pages = new();

        public Terminals(string taskId)
        {
            TaskId = taskId;
            var path = Path.GetFullPath(taskId);
            Binding = new(taskId, Guid.NewGuid(), path, DateTime.UtcNow, path, null, null, "fixture");
            OneShot = new("command", taskId, "Agent run", "echo agent", path, BackgroundShellStatus.Running, null, DateTime.UtcNow, null, 0);
        }

        public string TaskId { get; }
        public TaskCommandBinding Binding { get; }
        public BackgroundShellInfo OneShot { get; }
        public bool CanStart { get; set; } = true;
        public string? NextTerminalId { private get; set; }
        public bool HoldInput { private get; set; }
        public TaskCompletionSource InputEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseInput { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<(TaskCommandBinding Binding, int Cols, int Rows)> Launches { get; } = new();
        public ConcurrentQueue<(string Id, byte[] Data)> Inputs { get; } = new();
        public ConcurrentQueue<(string Id, int Cols, int Rows)> Resizes { get; } = new();
        public ConcurrentQueue<string> Stops { get; } = new();
        public event Action<BackgroundShellChange>? Changed;

        public Task<TaskCommandBinding> ReadBindingAsync(CancellationToken ct = default) => CanStart
            ? Task.FromResult(Binding) : Task.FromException<TaskCommandBinding>(new InvalidOperationException("The task folder is unavailable."));

        public Task<BackgroundShellInfo> StartTerminalAsync(TaskCommandBinding expected, int columns, int rows, CancellationToken ct = default)
        {
            Assert.Equal(Binding, expected);
            Launches.Enqueue((expected, columns, rows));
            var id = NextTerminalId ?? Guid.NewGuid().ToString("N");
            NextTerminalId = null;
            var entry = new BackgroundShellInfo(id, TaskId, "Command Prompt", "cmd.exe", Binding.WorkingDirectory,
                BackgroundShellStatus.Running, null, DateTime.UtcNow, null, 0) { Kind = BackgroundShellKind.UserTerminal };
            _terminals[entry.Id] = entry;
            Changed?.Invoke(new(TaskId, entry.Id, BackgroundShellChangeKind.Started));
            return Task.FromResult(entry);
        }

        public IReadOnlyList<BackgroundShellInfo> ListTerminals(TaskCommandBinding expected)
        {
            Assert.Equal(Binding, expected);
            return [.. _terminals.Values];
        }

        public IReadOnlyList<(TaskCommandBinding Binding, BackgroundShellInfo Info)> ListTerminals()
            => _terminals.Values.Select(info => (Binding, info)).ToArray();

        public TaskTerminalOutput ReadTerminal(TaskCommandBinding expected, string id, long cursor)
        {
            Assert.Equal(Binding, expected);
            Assert.Contains(id, _terminals.Keys);
            return _pages.TryRemove(cursor, out var page) ? page : new([], cursor, 0, false, cursor);
        }

        public Task WriteTerminalAsync(TaskCommandBinding expected, string id, byte[] data, CancellationToken ct = default)
        {
            Assert.Equal(Binding, expected);
            Inputs.Enqueue((id, data));
            InputEntered.TrySetResult();
            return HoldInput ? ReleaseInput.Task : Task.CompletedTask;
        }

        public Task ResizeTerminalAsync(TaskCommandBinding expected, string id, int columns, int rows, CancellationToken ct = default)
        {
            Assert.Equal(Binding, expected);
            Resizes.Enqueue((id, columns, rows));
            return Task.CompletedTask;
        }

        public Task<BackgroundShellInfo> StopTerminalAsync(TaskCommandBinding expected, string id, CancellationToken ct = default)
        {
            Assert.Equal(Binding, expected);
            Stops.Enqueue(id);
            var finished = _terminals[id] with { Status = BackgroundShellStatus.CleanupPending };
            _terminals[id] = finished;
            Changed?.Invoke(new(TaskId, id, BackgroundShellChangeKind.CleanupPending));
            return Task.FromResult(finished);
        }

        public void CompleteStop(string id)
        {
            _terminals[id] = _terminals[id] with { Status = BackgroundShellStatus.Stopped, OutputIncomplete = true };
            Changed?.Invoke(new(TaskId, id, BackgroundShellChangeKind.Stopped));
        }

        public bool RemoveTerminal(TaskCommandBinding expected, string id)
        {
            Assert.Equal(Binding, expected);
            return _terminals.TryRemove(id, out _);
        }

        public void PublishPage(string id, long cursor, TaskTerminalOutput page)
        {
            _pages[cursor] = page;
            Changed?.Invoke(new(TaskId, id, BackgroundShellChangeKind.Output));
        }

        public IReadOnlyList<BackgroundShellInfo> List() => [OneShot];
        public Task<TaskCommandOutput> ReadOutputAsync(string id, string? search = null, CancellationToken ct = default)
            => Task.FromResult(new TaskCommandOutput("one-shot output", 0, 0, 0));
        public Task<BackgroundShellInfo> StartAsync(TaskCommandBinding expected, string command, CancellationToken ct = default)
            => throw new InvalidOperationException("No one-shot command was requested by this fixture.");
        public BackgroundShellInfo Stop(string id) => throw new InvalidOperationException();
        public bool Remove(string id) => throw new InvalidOperationException();
    }
}
