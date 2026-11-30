using System.Reflection;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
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

public sealed class TaskPreviewPanelTests
{
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl2RsoAAAAASUVORK5CYII=");
    private static readonly DateTimeOffset CaptureTime = new(2026, 11, 23, 14, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task Preview_uses_reviewed_task_and_viewport_and_attaches_checked_evidence_to_the_draft()
    {
        await using var scratch = TestTempDirectory.Create("task-preview-ui");
        await using var host = new SessionComposerDraftHost(new(scratch.Combine("profile")), NullLogger.Instance);
        using var editor = host.Store.Open(new(scratch.Path, Guid.NewGuid(), "first"));
        Assert.True(editor.SetText("Keep this unsent request"));
        await using var preview = new PreviewFixture();
        var permission = new CodingPermissionDecision(CodingPermissionVerdict.Ask, "Review launch");
        await using var context = new BunitContext();
        var scope = new TaskPreviewPanel.Scope("first", scratch.Path, 1);
        var panel = context.Render<TaskPreviewPanel>(p => p.Add(c => c.Binding, scope).Add(c => c.Preview, preview)
            .Add(c => c.IsCurrent, () => true).Add(c => c.ReadPermission, () => permission)
            .Add(c => c.PrepareSetup, () => Task.CompletedTask)
            .Add(c => c.Attach, (frame, element, ct) => TaskPreviewDraft.AddAsync(preview, host, editor, new(), frame, element, () => true, ct)));

        await Button(panel, "Preview");
        await Button(panel, "Start preview");
        Assert.Equal(0, preview.Opens);
        Assert.Contains("verified launch", panel.Markup);
        await Button(panel, "Allow this launch");
        Assert.Equal(1, preview.Opens);
        Assert.StartsWith("data:image/png;base64,", panel.Find("img").GetAttribute("src"));

        await panel.Find("[aria-label='Preview viewport']").ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "Mobile" });
        var mobile = Assert.IsType<TaskPreviewFrame>(preview.LastFrame);
        Assert.Equal(TaskPreviewViewport.Mobile, mobile.Viewport);
        Assert.Equal(scope.WorkingRoot, mobile.Run.Binding.WorkingRoot);
        Assert.DoesNotContain("restricted", panel.Markup);
        await Button(panel, "Attach screenshot");
        var screenshot = editor.Read()!;
        Assert.Equal("Keep this unsent request", screenshot.Text);
        Assert.Collection(screenshot.Files, file => Assert.True(file.IsImage), file => Assert.EndsWith("-reference.json", file.FileName));
        using (var reference = JsonDocument.Parse(await File.ReadAllTextAsync(screenshot.Files[1].LocalPath)))
        {
            var data = reference.RootElement;
            Assert.Equal(mobile.Run.RunId, data.GetProperty("run").GetGuid());
            Assert.Equal(mobile.ObservationId, data.GetProperty("observation").GetString());
            Assert.Equal("Mobile", data.GetProperty("viewport").GetString());
            Assert.Equal(CaptureTime, data.GetProperty("capturedUtc").GetDateTimeOffset());
            Assert.Equal("http://127.0.0.1:4171/component", data.GetProperty("location").GetString());
            Assert.Equal(screenshot.Files[0].Sha256, data.GetProperty("screenshotSha256").GetString());
        }

        await Button(panel, "Inspect point");
        Assert.Equal(new TaskPreviewPoint(mobile.ObservationId, 0, 0), preview.LastPoint);
        Assert.Contains("Selected element", panel.Markup);
        await Button(panel, "Attach element");
        var draft = editor.Read()!;
        Assert.Equal(screenshot.Text, draft.Text);
        Assert.Equal(screenshot.Files, draft.Files.Take(2));
        var elementFile = Assert.Single(draft.Files.Skip(2));
        using var elementReference = JsonDocument.Parse(await File.ReadAllTextAsync(elementFile.LocalPath));
        Assert.Equal("Untrusted button", elementReference.RootElement.GetProperty("element").GetProperty("Label").GetString());
        Assert.Contains("untrusted source material", elementReference.RootElement.GetProperty("note").GetString());
        Assert.True(preview.Validations >= 4);
        await Button(panel, "Stop preview");
        Assert.Empty(panel.FindAll("img"));
        Assert.Equal(3, editor.Read()!.Files.Count);
    }

    [Fact]
    public async Task Two_captures_at_one_viewport_have_distinct_names_and_exact_png_references()
    {
        await using var scratch = TestTempDirectory.Create("task-preview-provenance");
        await using var host = new SessionComposerDraftHost(new(scratch.Combine("profile")), NullLogger.Instance);
        using var editor = host.Store.Open(new(scratch.Path, Guid.NewGuid(), "first"));
        await using var preview = new PreviewFixture();
        var plan = await preview.ReviewAsync("first", scratch.Path, default);
        var run = await preview.OpenAsync(plan, _ => Task.CompletedTask, default);
        var captures = new List<TaskPreviewFrame>();
        for (var i = 0; i < 2; i++)
        {
            var capture = await preview.CaptureAsync(run, TaskPreviewViewport.Desktop, null, default);
            if (i == 1) capture = capture with { Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR42mNgAAAAAgABSK+kcQAAAABJRU5ErkJggg==") };
            captures.Add(capture);
            await TaskPreviewDraft.AddAsync(preview, host, editor, new(), capture, false, () => true, default);
        }
        var files = editor.Read()!.Files;
        Assert.Equal(4, files.Count);
        Assert.NotEqual(files[0].FileName, files[2].FileName);
        Assert.NotEqual(files[0].Sha256, files[2].Sha256);
        for (var i = 0; i < 2; i++)
        {
            var image = files[i * 2];
            using var reference = JsonDocument.Parse(await File.ReadAllTextAsync(files[(i * 2) + 1].LocalPath));
            Assert.Equal(image.FileName, reference.RootElement.GetProperty("screenshot").GetString());
            Assert.Equal(image.Sha256, reference.RootElement.GetProperty("screenshotSha256").GetString());
            Assert.Equal(captures[i].ObservationId, reference.RootElement.GetProperty("observation").GetString());
        }
    }

    [Fact]
    public async Task A_late_capture_from_the_old_task_cannot_replace_the_current_image_or_controls()
    {
        await using var scratch = TestTempDirectory.Create("task-preview-stale-ui");
        var first = new TaskPreviewPanel.Scope("first", scratch.Path, 1);
        var second = new TaskPreviewPanel.Scope("second", scratch.Path, 2);
        await using var preview = new PreviewFixture { HoldCapture = true };
        await using var context = new BunitContext();
        var panel = context.Render<TaskPreviewPanel>(p => p.Add(c => c.Binding, first).Add(c => c.Preview, preview)
            .Add(c => c.IsCurrent, () => true).Add(c => c.ReadPermission, () => new CodingPermissionDecision(CodingPermissionVerdict.Run, "Allowed"))
            .Add(c => c.PrepareSetup, () => Task.CompletedTask).Add(c => c.Attach, (_, _, _) => throw new InvalidOperationException("Unexpected attachment")));
        await Button(panel, "Preview");
        var old = Button(panel, "Start preview");
        await preview.CaptureEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        panel.Render(p => p.Add(c => c.Binding, second));
        panel.WaitForAssertion(() => Assert.Contains("Ready to start", panel.Markup));
        Assert.Empty(panel.FindAll("img"));
        preview.ReleaseCapture.TrySetResult();
        await old;
        Assert.Empty(panel.FindAll("img"));
        Assert.Contains("Ready to start", panel.Markup);
        Assert.DoesNotContain("Attach screenshot", panel.Markup);
    }

    [Fact]
    public async Task Target_loss_during_import_abandons_the_pair_and_keeps_existing_text()
    {
        await using var scratch = TestTempDirectory.Create("task-preview-draft-rollback");
        await using var host = new SessionComposerDraftHost(new(scratch.Combine("profile")), NullLogger.Instance);
        using var editor = host.Store.Open(new(scratch.Path, Guid.NewGuid(), "first"));
        Assert.True(editor.SetText("Unsent"));
        await using var preview = new PreviewFixture { FailValidation = 2 };
        var plan = await preview.ReviewAsync("first", scratch.Path, default);
        var run = await preview.OpenAsync(plan, _ => Task.CompletedTask, default);
        var frame = await preview.CaptureAsync(run, TaskPreviewViewport.Desktop, null, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => TaskPreviewDraft.AddAsync(preview, host, editor, new(), frame, false, () => true, default));
        await host.DrainCleanupAsync();
        Assert.Equal("Unsent", editor.Read()!.Text);
        Assert.Empty(editor.Read()!.Files);
        Assert.Empty(Directory.EnumerateFiles(scratch.Path, "app-preview-*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Screenshot_over_the_attachment_limit_keeps_the_draft_and_preview_recovery_available()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var host = fixture.State.ComposerDrafts;
        var task = fixture.Session.Id;
        using var editor = host.Store.Open(new(fixture.Root, Guid.NewGuid(), task));
        Assert.True(editor.SetText("Keep this draft"));
        var draft = editor.Read();
        await using var preview = new PreviewFixture();
        await using var context = new BunitContext();
        var limits = new CodingAttachmentOptions { MaxFiles = 1 };
        var panel = context.Render<TaskPreviewPanel>(p => p.Add(c => c.Binding, new TaskPreviewPanel.Scope(task, fixture.Root, 1))
            .Add(c => c.Preview, preview).Add(c => c.IsCurrent, () => true)
            .Add(c => c.ReadPermission, () => new CodingPermissionDecision(CodingPermissionVerdict.Run, "Allowed"))
            .Add(c => c.PrepareSetup, () => Task.CompletedTask)
            .Add(c => c.Attach, (frame, element, ct) => TaskPreviewDraft.AddAsync(preview, host, editor, limits, frame, element, () => true, ct)));

        await Button(panel, "Preview");
        await Button(panel, "Start preview");
        await Button(panel, "Attach screenshot");
        Assert.Contains("Settings → Attachments", panel.Find("[role=alert]").TextContent);
        var unchanged = editor.Read();
        Assert.Equal(draft!.Text, unchanged!.Text);
        Assert.Equal(draft.FilesRevision, unchanged.FilesRevision);
        Assert.Empty(unchanged.Files);
        Assert.False(fixture.Turn.Started.Task.IsCompleted);

        await Button(panel, "Refresh preview");
        Assert.Single(panel.FindAll("img"));
        await Button(panel, "Stop preview");
        Assert.Contains("Preview stopped", panel.Markup);
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }

    [Fact]
    public async Task Real_session_appends_preview_setup_without_sending_or_replacing_the_existing_draft()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton(fixture.State);
        context.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        context.Services.AddSingleton<IdeIntegration>();
        var page = context.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(c => c.SessionId, fixture.Session.Id));
        page.WaitForAssertion(() => Assert.NotNull(Field<ConversationRunner?>(page.Instance, "_runner")));
        var runner = Field<ConversationRunner>(page.Instance, "_runner");
        var scope = new TaskPreviewPanel.Scope(fixture.Session.Id, Field<string>(page.Instance, "_workingRoot"), Field<int>(page.Instance, "_attachGeneration"));
        await page.InvokeAsync(() => CallAsync(page.Instance, "OnDraftChanged", "Keep my draft"));
        await page.InvokeAsync(() => CallAsync(page.Instance, "PreparePreviewSetupAsync", scope, runner));
        await page.InvokeAsync(() => CallAsync(page.Instance, "PreparePreviewSetupAsync", scope, runner));
        var draft = Field<string>(page.Instance, "_draft");
        Assert.StartsWith("Keep my draft", draft);
        Assert.Contains(".swarmcode/app-run.json", draft);
        Assert.Single(draft.Split("Set up Run app", StringSplitOptions.None).Skip(1));
        var previousEditor = Field<SessionComposerDraftStore.Editor>(page.Instance, "_draftEditor");
        using var replacement = fixture.State.ComposerDrafts.Store.Open(previousEditor.Key);
        Assert.True(replacement.SetText("New editor’s draft"));
        var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() => page.InvokeAsync(() => CallAsync(page.Instance, "PreparePreviewSetupAsync", scope, runner)));
        Assert.Contains("Reopen", blocked.Message);
        Assert.Equal("New editor’s draft", replacement.Read()!.Text);
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }

    [Fact]
    public async Task Capture_and_liveness_timeouts_clear_stale_evidence_and_keep_recovery_available()
    {
        await using var scratch = TestTempDirectory.Create("task-preview-timeout");
        await using var preview = new PreviewFixture();
        await using var context = new BunitContext();
        var panel = context.Render<TaskPreviewPanel>(p => p.Add(c => c.Binding, new TaskPreviewPanel.Scope("first", scratch.Path, 1))
            .Add(c => c.Preview, preview).Add(c => c.IsCurrent, () => true)
            .Add(c => c.ReadPermission, () => new CodingPermissionDecision(CodingPermissionVerdict.Run, "Allowed"))
            .Add(c => c.PrepareSetup, () => Task.CompletedTask).Add(c => c.Attach, (_, _, _) => throw new InvalidOperationException("Unexpected attachment")));
        await Button(panel, "Preview");
        await Button(panel, "Start preview");
        Assert.Single(panel.FindAll("img"));
        preview.CaptureTimeout = true;
        await Button(panel, "Refresh preview");
        Assert.Contains("timed out", panel.Markup);
        Assert.Empty(panel.FindAll("img"));
        Assert.DoesNotContain("Attach screenshot", panel.Markup);
        preview.CaptureTimeout = false;
        await Button(panel, "Refresh preview");
        preview.CurrentTimeout = true;
        panel.WaitForAssertion(() =>
        {
            Assert.Empty(panel.FindAll("img"));
            Assert.Contains("Refresh to get", panel.Markup);
        }, TimeSpan.FromSeconds(15));
        preview.CurrentTimeout = false;
        await InvokePreviewAction(panel, "RefreshAsync", preview.ActiveRun!);
        Assert.Single(panel.FindAll("img"));
        await InvokePreviewAction(panel, "StopAsync", preview.ActiveRun!);
        Assert.Contains("Preview stopped", panel.Markup);
    }

    // The poller can rerender between bUnit reading and dispatching a DOM event ID.
    // Exercise the same Blazor callbacks to verify recovery from the liveness update.
    private static Task InvokePreviewAction(IRenderedComponent<TaskPreviewPanel> panel, string name, TaskPreviewRun run)
    {
        var method = typeof(TaskPreviewPanel).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
        var callback = new EventCallbackWorkItem((Func<Task>)(() => (Task)method.Invoke(panel.Instance, [run])!));
        return panel.InvokeAsync(() => ((IHandleEvent)panel.Instance).HandleEventAsync(callback, null));
    }

    private static Task Button(IRenderedComponent<TaskPreviewPanel> panel, string label) =>
        panel.InvokeAsync(() => panel.FindAll("button").Single(button => button.TextContent.Trim() == label).ClickAsync(new MouseEventArgs()));

    private static T Field<T>(Session page, string name) => (T)typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
    private static Task CallAsync(Session page, string name, params object[] args) =>
        (Task)typeof(Session).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, args)!;

    internal class PreviewFixture : ITaskPreviewService
    {
        private TaskPreviewRun? _run;
        private int _nextObservation, _validations;
        public int Opens { get; private set; }
        public TaskPreviewRun? ActiveRun => _run;
        public int Validations => Volatile.Read(ref _validations);
        public int? FailValidation { get; init; }
        public bool HoldCapture { get; init; }
        public bool CaptureTimeout { get; set; }
        public bool CurrentTimeout { get; set; }
        public TaskCompletionSource CaptureEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCapture { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskPreviewFrame? LastFrame { get; private set; }
        public TaskPreviewPoint? LastPoint { get; private set; }

        public Task<TaskPreviewPlan> ReviewAsync(string taskId, string workingRoot, CancellationToken ct) =>
            Task.FromResult(new TaskPreviewPlan(new("profile", taskId, "binding-" + taskId, workingRoot, "checkout"), "{\"program\":\"verified launch\"}"));

        public async Task<TaskPreviewRun> OpenAsync(TaskPreviewPlan plan, Func<CancellationToken, Task> authorize, CancellationToken ct)
        {
            await authorize(ct);
            Opens++;
            return _run = new TaskPreviewRun(plan.Binding, Guid.NewGuid(), 17, CaptureTime.UtcDateTime, "http://127.0.0.1:4171", "target");
        }

        public Task<TaskPreviewRun?> CurrentAsync(TaskPreviewBinding binding, CancellationToken ct) => CurrentTimeout
            ? Task.FromException<TaskPreviewRun?>(new TimeoutException("target timed out")) : Task.FromResult(_run?.Binding == binding ? _run : null);

        public async Task<TaskPreviewFrame> CaptureAsync(TaskPreviewRun run, TaskPreviewViewport viewport, TaskPreviewPoint? point, CancellationToken ct)
        {
            if (HoldCapture) { CaptureEntered.TrySetResult(); await ReleaseCapture.Task; }
            if (CaptureTimeout) throw new TimeoutException("capture timed out");
            LastPoint = point;
            return LastFrame = new TaskPreviewFrame(run, viewport, (++_nextObservation).ToString(), CaptureTime,
                "http://restricted:restricted@127.0.0.1:4171/component?key=restricted#restricted", 100, 100, Png,
                point is null ? null : new("button", "button", "Untrusted button", 0, 0, 10, 10));
        }

        public Task ValidateAsync(TaskPreviewFrame frame, CancellationToken ct) => Interlocked.Increment(ref _validations) == FailValidation
            ? Task.FromException(new InvalidOperationException("The target changed.")) : Task.CompletedTask;

        public Task StopAsync(TaskPreviewRun run, CancellationToken ct) { Assert.Equal(_run, run); _run = null; return Task.CompletedTask; }
        public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
