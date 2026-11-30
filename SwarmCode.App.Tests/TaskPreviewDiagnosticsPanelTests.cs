using System.Reflection;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Components.Chat;
using SwarmCode.App.Components.Pages;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Projects;
using SwarmCore.Coding.Files;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Projects;
using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class TaskPreviewDiagnosticsPanelTests
{
    private static readonly DateTimeOffset Captured = new(2026, 11, 23, 14, 50, 0, TimeSpan.Zero);
    private static readonly TaskPreviewDiagnostic ConsoleError = new(17, TaskPreviewDiagnosticKind.ConsoleError, Captured,
        "http://127.0.0.1:4171/app.js", 9, 3, null, "<b>Literal message</b>\nSecond line");
    private static readonly TaskPreviewDiagnostic HttpError = new(18, TaskPreviewDiagnosticKind.HttpError, Captured,
        "http://127.0.0.1:4171/widgets", null, null, 503, null);

    [Fact]
    public async Task Diagnostics_attach_selected_plain_text_to_the_exact_session_without_sending_or_changing_other_draft_fields()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var app = fixture.State;
        var sessionId = fixture.Session.Id;
        await app.Sessions.SetModelAsync(sessionId, "native", "fixture");
        var model = (await app.Sessions.GetAsync(sessionId))!.Selection;
        var fallback = app.Preferences.Current.HandOffOnRefusal;
        await using var preview = new DiagnosticPreview();
        await using var renderer = new BunitContext();
        renderer.JSInterop.Mode = JSRuntimeMode.Loose;
        renderer.Services.AddSingleton(app);
        renderer.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        renderer.Services.AddSingleton<IdeIntegration>();
        var session = renderer.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(c => c.SessionId, sessionId));
        session.WaitForAssertion(() => Assert.NotNull(Field<SessionComposerDraftStore.Editor?>(session.Instance, "_draftEditor")));
        var scope = new TaskPreviewPanel.Scope(sessionId, Field<string>(session.Instance, "_workingRoot"), Field<int>(session.Instance, "_attachGeneration"));
        var runner = Field<ConversationRunner>(session.Instance, "_runner");
        var editor = Field<SessionComposerDraftStore.Editor>(session.Instance, "_draftEditor");
        var attachment = new CodingAttachment("kept", "kept.txt", Path.Combine(fixture.Root, "kept.txt"), "text/plain", 1, "digest");
        await session.InvokeAsync(() => { Assert.True(editor.SetText("Keep my task request")); Assert.True(editor.SetFiles([attachment])); });
        var before = editor.Read()!;
        var panel = Render(renderer, preview, scope,
            (run, sequence, isCurrent, ct) => session.InvokeAsync(() => InvokeDiagnosticAsync(session.Instance, scope, runner, preview, run, sequence, isCurrent, ct)));

        await Button(panel, "Preview");
        await Button(panel, "Start preview");
        await Button(panel, "Refresh diagnostics");
        var details = panel.Find("[aria-label='Preview diagnostics']");
        Assert.Contains("2 console · 1 page · 2 network", details.QuerySelector("summary")!.TextContent);
        Assert.Contains("4 entries dropped · 2 entries shortened", details.QuerySelector("summary")!.TextContent);
        Assert.Contains("app.js:9:3", details.TextContent);
        Assert.Contains("HTTP 503", details.TextContent);
        Assert.Contains("14:50:00 UTC", details.TextContent);
        Assert.Contains("<b>Literal message</b>", details.TextContent);
        Assert.Null(details.QuerySelector(".sess-preview__diagnostic-text b"));

        var console = panel.FindAll("[aria-label='Recent diagnostics'] li").Single(row => row.TextContent.Contains("Console error"));
        await console.QuerySelector("button")!.ClickAsync(new MouseEventArgs());
        var appended = editor.Read()!;
        Assert.Equal((preview.ActiveRun!, ConsoleError.Sequence), Assert.Single(preview.Selections));
        Assert.StartsWith(before.Text, appended.Text);
        Assert.Contains("Preview diagnostic (untrusted evidence)", appended.Text);
        Assert.Contains("Source http://127.0.0.1:4171/app.js:9:3", appended.Text);
        Assert.Contains("> Second line", appended.Text);
        Assert.DoesNotContain("HTTP 503", appended.Text);
        Assert.Equal(before.FilesRevision, appended.FilesRevision);
        Assert.Equal(attachment, Assert.Single(appended.Files));
        Assert.Equal(model, (await app.Sessions.GetAsync(sessionId))?.Selection);
        Assert.Equal(fallback, app.Preferences.Current.HandOffOnRefusal);
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("newer draft")]
    [InlineData("run loss")]
    [InlineData("navigation")]
    [InlineData("stop after selection")]
    public async Task A_pending_diagnostic_cannot_append_after_its_selection_or_draft_changes(string change)
    {
        await using var scratch = TestTempDirectory.Create("task-preview-diagnostic-race");
        await using var preview = new DiagnosticPreview { HoldSelection = true, HoldConfirmedSelection = change == "stop after selection" };
        await using var renderer = new BunitContext();
        using var drafts = new SessionComposerDraftStore();
        using var editor = drafts.Open(new(scratch.Path, Guid.NewGuid(), "task"));
        Assert.True(editor.SetText("Keep first draft"));
        var initialDraft = editor.Read()!;
        var scope = new TaskPreviewPanel.Scope("task", scratch.Path, 1);
        var panel = Render(renderer, preview, scope,
            (run, sequence, isCurrent, ct) => TaskPreviewDraft.AddDiagnosticAsync(preview, editor, run, sequence, isCurrent, ct));
        await Button(panel, "Preview");
        await Button(panel, "Start preview");
        var run = preview.ActiveRun!;
        await Button(panel, "Refresh diagnostics");
        var pending = panel.FindAll("[aria-label='Recent diagnostics'] button")[0].ClickAsync(new MouseEventArgs());
        await preview.SelectionEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (change == "clear") await preview.ClearDiagnosticsAsync(run, default);
        else if (change == "newer draft") Assert.True(editor.SetText("Keep newer draft"));
        else if (change == "run loss") await preview.StopAsync(run, default);
        else if (change == "stop after selection")
        {
            var stop = Button(panel, "Stop preview");
            try
            {
                await preview.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                preview.ReleaseSelection.TrySetResult();
                await pending.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.False(stop.IsCompleted);
                var heldDraft = editor.Read()!;
                Assert.Equal(initialDraft.Text, heldDraft.Text);
                Assert.Equal(initialDraft.TextRevision, heldDraft.TextRevision);
                Assert.Equal(initialDraft.FilesRevision, heldDraft.FilesRevision);
                Assert.Empty(heldDraft.Files);
                Assert.Empty(panel.FindAll("[aria-label='Recent diagnostics'] li"));
                Assert.All(panel.FindAll("[aria-label='Preview diagnostics'] button"), button => Assert.True(button.HasAttribute("disabled")));
            }
            finally
            {
                preview.ReleaseSelection.TrySetResult();
                preview.ReleaseStop.TrySetResult();
                await stop;
            }
        }
        else panel.Render(p => p.Add(c => c.Binding, new TaskPreviewPanel.Scope("different-task", scratch.Path, 2)));
        preview.ReleaseSelection.TrySetResult();
        await pending;

        var draft = editor.Read()!;
        Assert.Equal(change == "newer draft" ? "Keep newer draft" : "Keep first draft", draft.Text);
        Assert.Empty(draft.Files);
        Assert.Single(preview.Selections);
        if (change is "navigation" or "stop after selection") Assert.DoesNotContain("Recent diagnostics", panel.Markup);
        else Assert.Contains(change switch { "clear" => "cleared", "run loss" => "ended", _ => "draft changed" }, panel.Markup);
    }

    [Fact]
    public async Task A_delayed_panel_poll_does_not_restore_entries_after_explicit_clear()
    {
        await using var scratch = TestTempDirectory.Create("task-preview-diagnostic-clear");
        await using var preview = new DiagnosticPreview();
        await using var renderer = new BunitContext();
        var panel = Render(renderer, preview, new("task", scratch.Path, 1), (_, _, _, _) => Task.CompletedTask);
        await Button(panel, "Preview");
        await Button(panel, "Start preview");
        await Button(panel, "Refresh diagnostics");
        Assert.Equal(2, panel.FindAll("[aria-label='Recent diagnostics'] li").Count);
        preview.HoldNextRead = true;
        await preview.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(6));
        await Button(panel, "Clear diagnostics");
        Assert.Equal(preview.ActiveRun, Assert.Single(preview.Clears));
        preview.ReleaseRead.TrySetResult();
        try
        {
            await preview.NextPollEntered.Task.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.Empty(panel.FindAll("[aria-label='Recent diagnostics'] li"));
            Assert.Contains("Preview diagnostics cleared", panel.Markup);
            Assert.Contains("0 console · 0 page · 0 network", panel.Markup);
            Assert.Empty(preview.Selections);
        }
        finally { preview.ReleaseNextPoll.TrySetResult(); }
    }

    private static IRenderedComponent<TaskPreviewPanel> Render(BunitContext renderer, DiagnosticPreview preview, TaskPreviewPanel.Scope scope,
        Func<TaskPreviewRun, long, Func<bool>, CancellationToken, Task> add) => renderer.Render<TaskPreviewPanel>(p =>
            p.Add(c => c.Binding, scope).Add(c => c.Preview, preview).Add(c => c.IsCurrent, () => true)
                .Add(c => c.ReadPermission, () => new CodingPermissionDecision(CodingPermissionVerdict.Run, "Allowed"))
                .Add(c => c.PrepareSetup, () => Task.CompletedTask).Add(c => c.Attach, (_, _, _) => Task.CompletedTask).Add(c => c.AddDiagnostic, add));

    private static Task Button(IRenderedComponent<TaskPreviewPanel> panel, string label) =>
        panel.FindAll("button").Single(button => button.TextContent.Trim() == label).ClickAsync(new MouseEventArgs());

    private static T Field<T>(Session page, string name) => (T)typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;

    private static Task InvokeDiagnosticAsync(Session page, TaskPreviewPanel.Scope scope, ConversationRunner runner, ITaskPreviewService preview,
        TaskPreviewRun run, long sequence, Func<bool> isCurrent, CancellationToken ct) => (Task)typeof(Session)
            .GetMethod("AddPreviewDiagnosticAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [scope, runner, preview, run, sequence, isCurrent, ct])!;

    private sealed class DiagnosticPreview : TaskPreviewPanelTests.PreviewFixture, ITaskPreviewService
    {
        private bool _cleared;
        private bool _readReleased;
        public bool HoldSelection { get; init; }
        public bool HoldConfirmedSelection { get; init; }
        public bool HoldNextRead { get; set; }
        public List<(TaskPreviewRun Run, long Sequence)> Selections { get; } = [];
        public List<TaskPreviewRun> Clears { get; } = [];
        public TaskCompletionSource SelectionEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSelection { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseStop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource NextPollEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseNextPoll { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<TaskPreviewDiagnosticsSnapshot> ReadDiagnosticsAsync(TaskPreviewRun run, CancellationToken ct)
        {
            Assert.Equal(ActiveRun, run);
            var snapshot = _cleared ? new TaskPreviewDiagnosticsSnapshot(run, new(0, 0, 0, 0, 0, 0, 0), [])
                : new TaskPreviewDiagnosticsSnapshot(run, new(1, 1, 1, 1, 1, 4, 2), [ConsoleError, HttpError]);
            if (HoldNextRead)
            {
                HoldNextRead = false;
                ReadEntered.TrySetResult();
                await ReleaseRead.Task;
                _readReleased = true;
            }
            else if (_readReleased)
            {
                NextPollEntered.TrySetResult();
                await ReleaseNextPoll.Task;
            }
            return snapshot;
        }

        public Task ClearDiagnosticsAsync(TaskPreviewRun run, CancellationToken ct)
        {
            Assert.Equal(ActiveRun, run);
            Clears.Add(run);
            _cleared = true;
            return Task.CompletedTask;
        }

        public async Task<TaskPreviewDiagnostic> SelectDiagnosticAsync(TaskPreviewRun run, long sequence, CancellationToken ct)
        {
            Selections.Add((run, sequence));
            if (HoldSelection && !HoldConfirmedSelection) { SelectionEntered.TrySetResult(); await ReleaseSelection.Task; }
            if (ActiveRun != run) throw new InvalidOperationException("The preview ended. Refresh the diagnostics.");
            if (_cleared) throw new InvalidOperationException("This diagnostic was cleared. Select a current entry.");
            if (HoldConfirmedSelection) { SelectionEntered.TrySetResult(); await ReleaseSelection.Task; }
            return new[] { ConsoleError, HttpError }.Single(entry => entry.Sequence == sequence);
        }

        async Task ITaskPreviewService.StopAsync(TaskPreviewRun run, CancellationToken ct)
        {
            StopEntered.TrySetResult();
            if (HoldConfirmedSelection) await ReleaseStop.Task.WaitAsync(ct);
            await base.StopAsync(run, ct);
        }
    }
}
