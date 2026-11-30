using System.Reflection;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using SwarmCode.App.Components.Chat;
using SwarmCode.Hosting.Projects;
using SwarmCore.Abstractions.Computer;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Projects;
using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class TaskPreviewChecksPanelTests
{
    private static readonly DateTimeOffset VerifiedAt = new(2026, 11, 23, 12, 45, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Human_can_verify_run_edit_and_restore_the_exact_saved_check(bool restoreImageFails)
    {
        await using var scratch = TestTempDirectory.Create("preview-check-ui");
        await using var preview = new CheckPreview { HoldRestore = true };
        await using var renderer = new BunitContext();
        var panel = Render(renderer, preview, new("task", scratch.Path, 1));
        await Click(panel, "Preview");
        await Click(panel, "Start preview");
        var run = Assert.IsType<TaskPreviewRun>(preview.ActiveRun);
        await Click(panel, "Saved browser checks");
        Assert.Equal(run, Assert.Single(preview.Lists));
        Assert.True(Button(panel, "New check").HasAttribute("disabled"));
        Assert.Contains("Take control of the preview", CheckSection(panel).TextContent);
        Assert.Empty(preview.Verifications);

        await Click(panel, "Take control");
        await Click(panel, "New check");
        await Fill(panel, "Check title", "Start control");
        await Fill(panel, "Accessibility role", "button");
        await Fill(panel, "Accessible name", "Start");
        await Fill(panel, "Exact visible text (optional)", "Start now");
        await panel.InvokeAsync(() => CheckSection(panel).QuerySelector("select")!.ChangeAsync(new ChangeEventArgs { Value = "Mobile" }));
        await Click(panel, "Verify and save");

        var original = Assert.Single(preview.Verifications);
        Assert.Equal(run, original.Run);
        Assert.Equal(2L, original.Epoch);
        Assert.Equal(0L, original.Version);
        Assert.NotEqual(Guid.Empty, original.Id);
        Assert.Equal(new TaskPreviewCheckDefinition("Start control", TaskPreviewViewport.Mobile, "button", "Start", "Start now"), original.Definition);
        Assert.Contains("Passed in the running preview", Result(panel));
        Assert.Contains("2026-11-23 12:45:00 UTC", Result(panel));
        Assert.Contains("Mobile · 390 × 844", Result(panel));
        Assert.Contains("Evidence", Result(panel));
        Assert.Contains("Start control", CheckSection(panel).TextContent);
        Assert.Equal("390", panel.Find(".sess-preview__image--input").GetAttribute("width"));
        Assert.Equal(2, preview.HumanObservations);
        var originalRevision = preview.Saved!.ActiveRevisionId!.Value;

        preview.NextFailure = true;
        await Click(panel, "Run check");
        var currentRun = Assert.Single(preview.Runs);
        Assert.Equal((run, 2L, original.Id, 1L, null), currentRun);
        Assert.Contains("Check did not pass", Result(panel));
        Assert.Contains("Source changed while checking", Result(panel));
        Assert.Empty(panel.FindAll(".sess-preview__image--input"));
        Assert.Equal(originalRevision, preview.Saved.ActiveRevisionId);

        await Click(panel, "Edit check");
        Assert.Equal("Start now", CheckInput(panel, "Exact visible text (optional)").GetAttribute("value"));
        await Fill(panel, "Check title", "Updated start control");
        preview.NextFailure = true;
        await Click(panel, "Verify and save");
        Assert.Equal("Updated start control", CheckInput(panel, "Check title").GetAttribute("value"));
        Assert.Equal(originalRevision, preview.Saved.ActiveRevisionId);
        Assert.Single(preview.Saved.Revisions);

        await panel.InvokeAsync(() => CheckSection(panel).QuerySelector("select")!.ChangeAsync(new ChangeEventArgs { Value = "Desktop" }));
        await Click(panel, "Verify and save");
        Assert.Equal((run, 2L, original.Id, 1L), (preview.Verifications[^1].Run, preview.Verifications[^1].Epoch,
            preview.Verifications[^1].Id, preview.Verifications[^1].Version));
        Assert.Equal(2, preview.Saved.Revisions.Count);
        Assert.Contains("Updated start control", CheckSection(panel).TextContent);
        Assert.Contains("Verification history", CheckSection(panel).TextContent);

        Assert.Equal("1280", panel.Find(".sess-preview__image--input").GetAttribute("width"));
        var previousObservations = preview.HumanObservations;
        preview.NextObservationFails = restoreImageFails;
        var restoring = Click(panel, "Restore revision");
        try
        {
            await preview.RestoreEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(panel.FindAll(".sess-preview__image--input"));
            Assert.Empty(panel.FindAll("[aria-label='Browser check result']"));
            Assert.Equal(previousObservations, preview.HumanObservations);
        }
        finally
        {
            preview.ReleaseRestore.TrySetResult();
            await restoring.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal((run, 2L, original.Id, 2L, originalRevision), Assert.Single(preview.Restores));
        Assert.Equal(originalRevision, preview.Saved.ActiveRevisionId);
        Assert.Contains("Prior revision restored", CheckSection(panel).TextContent);
        Assert.Empty(panel.FindAll("[aria-label='Browser check result']"));
        if (restoreImageFails)
        {
            Assert.Empty(panel.FindAll(".sess-preview__image--input"));
            Assert.Contains("Refresh preview to get a fresh image", panel.Markup);
            await Click(panel, "Refresh preview");
        }
        Assert.Equal(previousObservations + 1, preview.HumanObservations);
        Assert.Equal("1280", panel.Find(".sess-preview__image--input").GetAttribute("width"));
        Assert.Single(preview.Runs);
        Assert.Empty(preview.Inputs);
    }

    [Fact]
    public async Task Rendered_check_callbacks_cannot_borrow_the_next_human_ownership_epoch()
    {
        await using var scratch = TestTempDirectory.Create("preview-check-old-epoch");
        await using var preview = new CheckPreview();
        await using var renderer = new BunitContext();
        var panel = Render(renderer, preview, new("task", scratch.Path, 1));
        await Click(panel, "Preview");
        await Click(panel, "Start preview");
        var run = Assert.IsType<TaskPreviewRun>(preview.ActiveRun);
        await Click(panel, "Take control");
        await Click(panel, "Saved browser checks");
        await Click(panel, "New check");
        await Fill(panel, "Check title", "First check");
        await Fill(panel, "Accessibility role", "heading");
        await Click(panel, "Verify and save");
        await Click(panel, "Edit check");
        await Fill(panel, "Check title", "Second revision");
        await Click(panel, "Verify and save");
        Assert.Equal(2, preview.Saved!.Revisions.Count);

        var oldRun = CaptureClick(renderer, panel, "Run check");
        var oldRestore = CaptureClick(renderer, panel, "Restore revision");
        var oldEdit = CaptureClick(renderer, panel, "Edit check");
        var oldNew = CaptureClick(renderer, panel, "New check");
        await Click(panel, "Edit check");
        var oldVerify = CaptureClick(renderer, panel, "Verify and save");

        await Click(panel, "Return to agent");
        await Click(panel, "Take control");
        Assert.Equal(run, preview.ActiveRun);
        Assert.Equal(4L, (await preview.StateAsync(run, default)).Epoch);
        await panel.InvokeAsync(oldVerify);
        Assert.Equal(2, preview.Verifications.Count);
        Assert.Equal("Second revision", CheckInput(panel, "Check title").GetAttribute("value"));
        await Click(panel, "Cancel edit");
        await panel.InvokeAsync(oldRun);
        await panel.InvokeAsync(oldRestore);
        await panel.InvokeAsync(oldEdit);
        await panel.InvokeAsync(oldNew);
        Assert.Empty(preview.Runs);
        Assert.Empty(preview.Restores);
        Assert.Empty(panel.FindAll("[aria-label='Browser check fields']"));

        await Click(panel, "Run check");
        Assert.Equal(4L, Assert.Single(preview.Runs).Epoch);
        await Click(panel, "Restore revision");
        Assert.Equal(4L, Assert.Single(preview.Restores).Epoch);
        await Click(panel, "Edit check");
        await Fill(panel, "Check title", "New human revision");
        await Click(panel, "Verify and save");
        Assert.Equal(4L, preview.Verifications[^1].Epoch);
    }

    [Fact]
    public async Task Late_result_from_closed_scope_cannot_repaint_or_observe_the_new_task()
    {
        await using var scratch = TestTempDirectory.Create("preview-check-stale");
        await using var preview = new CheckPreview { HoldVerification = true };
        await using var renderer = new BunitContext();
        var panel = Render(renderer, preview, new("first-task", scratch.Path, 1));
        await Click(panel, "Preview");
        await Click(panel, "Start preview");
        await Click(panel, "Take control");
        var run = Assert.IsType<TaskPreviewRun>(preview.ActiveRun);
        await Click(panel, "Saved browser checks");
        await Click(panel, "New check");
        await Fill(panel, "Check title", "First task check");
        await Fill(panel, "Accessibility role", "heading");
        var verifying = Click(panel, "Verify and save");
        try
        {
            await preview.VerificationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(panel.FindAll(".sess-preview__image--input"));
            Assert.True(Button(panel, "Return to agent").HasAttribute("disabled"));
            panel.Render(p => p.Add(c => c.Binding, new TaskPreviewPanel.Scope("next-task", scratch.Path, 2)));
        }
        finally
        {
            preview.ReleaseVerification.TrySetResult();
            await verifying.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(run, Assert.Single(preview.Verifications).Run);
        Assert.Single(preview.Lists);
        Assert.Equal(1, preview.HumanObservations);
        Assert.DoesNotContain("First task check", panel.Markup);
        Assert.Empty(panel.FindAll("[aria-label='Browser check result']"));
        panel.WaitForAssertion(() => Assert.Contains("Ready to start this task", panel.Markup));
    }

    [Fact]
    public async Task A_failed_image_refresh_preserves_the_verified_receipt_and_offers_recovery()
    {
        await using var scratch = TestTempDirectory.Create("preview-check-recovery");
        await using var preview = new CheckPreview();
        await using var renderer = new BunitContext();
        var panel = Render(renderer, preview, new("task", scratch.Path, 1));
        await Click(panel, "Preview");
        await Click(panel, "Start preview");
        await Click(panel, "Take control");
        await Click(panel, "Saved browser checks");
        await Click(panel, "New check");
        await Fill(panel, "Check title", "Title");
        await Fill(panel, "Accessibility role", "invalid-role");
        await Click(panel, "Verify and save");
        Assert.Contains("Check the title, accessibility role, name and visible text", CheckSection(panel).TextContent);
        Assert.Equal("invalid-role", CheckInput(panel, "Accessibility role").GetAttribute("value"));
        Assert.Null(preview.Saved);
        await Fill(panel, "Accessibility role", "heading");
        preview.NextObservationFails = true;
        await Click(panel, "Verify and save");

        Assert.Contains("Passed in the running preview", Result(panel));
        Assert.Contains("Refresh preview to get a fresh image", panel.Markup);
        Assert.Empty(panel.FindAll(".sess-preview__image--input"));
        Assert.NotNull(preview.Saved);
        await Click(panel, "Refresh preview");
        Assert.Single(panel.FindAll(".sess-preview__image--input"));
        Assert.Single(preview.Verifications);
    }

    private static IRenderedComponent<TaskPreviewPanel> Render(BunitContext renderer, CheckPreview preview, TaskPreviewPanel.Scope scope) =>
        renderer.Render<TaskPreviewPanel>(p => p.Add(c => c.Binding, scope).Add(c => c.Preview, preview).Add(c => c.Control, preview)
            .Add(c => c.IsCurrent, () => true).Add(c => c.ReadPermission, () => new CodingPermissionDecision(CodingPermissionVerdict.Run, "Allowed"))
            .Add(c => c.PrepareSetup, () => throw new InvalidOperationException("A browser check must leave the draft alone."))
            .Add(c => c.Attach, (_, _, _) => throw new InvalidOperationException("A browser check must leave attachments alone.")));

    private static AngleSharp.Dom.IElement CheckSection(IRenderedComponent<TaskPreviewPanel> panel) =>
        panel.Find("section[aria-label='Saved browser checks']");
    private static string Result(IRenderedComponent<TaskPreviewPanel> panel) => panel.Find("[aria-label='Browser check result']").TextContent;
    private static AngleSharp.Dom.IElement Button(IRenderedComponent<TaskPreviewPanel> panel, string name) =>
        panel.FindAll("button").Single(button => button.TextContent.Trim() == name);
    private static Task Click(IRenderedComponent<TaskPreviewPanel> panel, string name) =>
        panel.InvokeAsync(() => Button(panel, name).ClickAsync(new MouseEventArgs()));
    private static Func<Task> CaptureClick(BunitContext renderer, IRenderedComponent<TaskPreviewPanel> panel, string label)
    {
        // Retain the original rendered delegate independently of the renderer's event-handler ID.
        var readFrames = typeof(Renderer).GetMethod("GetCurrentRenderTreeFrames", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var frames = Assert.IsType<ArrayRange<RenderTreeFrame>>(readFrames.Invoke(renderer.Renderer, [panel.ComponentId]));
        var labelIndex = Array.FindIndex(frames.Array, 0, frames.Count, frame =>
            frame.FrameType == RenderTreeFrameType.Text && frame.TextContent == label ||
            frame.FrameType == RenderTreeFrameType.Markup && frame.MarkupContent == label);
        Assert.True(labelIndex > 0);
        var buttonIndex = Array.FindLastIndex(frames.Array, labelIndex - 1, frame =>
            frame.FrameType == RenderTreeFrameType.Element && frame.ElementName == "button");
        Assert.True(buttonIndex >= 0);
        var click = Assert.Single(frames.Array.Skip(buttonIndex + 1).Take(labelIndex - buttonIndex - 1),
            frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "onclick").AttributeValue;
        return click switch
        {
            EventCallback handler => () => handler.InvokeAsync(new MouseEventArgs()),
            EventCallback<MouseEventArgs> handler => () => handler.InvokeAsync(new MouseEventArgs()),
            Func<Task> action => action,
            Action action => () => { action(); return Task.CompletedTask; },
            _ => throw new InvalidOperationException($"The {label} button must render a click callback."),
        };
    }
    private static AngleSharp.Dom.IElement CheckInput(IRenderedComponent<TaskPreviewPanel> panel, string label) =>
        CheckSection(panel).QuerySelectorAll("label").Single(node => node.TextContent.Trim() == label).QuerySelector("input")!;
    private static Task Fill(IRenderedComponent<TaskPreviewPanel> panel, string label, string value) =>
        panel.InvokeAsync(() => CheckInput(panel, label).InputAsync(new ChangeEventArgs { Value = value }));

    private sealed class CheckPreview : TaskPreviewControlPanelTests.ControlledPreview, ITaskPreviewChecks, ITaskPreviewControl
    {
        public TaskPreviewSavedCheck? Saved { get; private set; }
        public bool NextFailure { get; set; }
        public bool NextObservationFails { get; set; }
        public bool HoldVerification { get; init; }
        public bool HoldRestore { get; init; }
        public TaskCompletionSource VerificationEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseVerification { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RestoreEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRestore { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<TaskPreviewRun> Lists { get; } = [];
        public List<(TaskPreviewRun Run, long Epoch, Guid Id, long Version, TaskPreviewCheckDefinition Definition)> Verifications { get; } = [];
        public List<(TaskPreviewRun Run, long Epoch, Guid Id, long Version, TaskPreviewCheckOverrides? Inputs)> Runs { get; } = [];
        public List<(TaskPreviewRun Run, long Epoch, Guid Id, long Version, Guid Revision)> Restores { get; } = [];

        public Task<IReadOnlyList<TaskPreviewSavedCheck>> ListAsync(TaskPreviewRun run, CancellationToken ct)
        {
            Assert.Equal(ActiveRun, run);
            Lists.Add(run);
            return Task.FromResult<IReadOnlyList<TaskPreviewSavedCheck>>(Saved is { } saved ? [saved] : []);
        }

        public async Task<TaskPreviewCheckReceipt> VerifyAndSaveAsync(TaskPreviewRun run, long humanEpoch, Guid checkId, long expectedVersion,
            TaskPreviewCheckDefinition definition, CancellationToken ct)
        {
            if (definition.Role == "invalid-role") throw new ArgumentException("Invalid accessibility role.");
            Verifications.Add((run, humanEpoch, checkId, expectedVersion, definition));
            if (HoldVerification)
            {
                VerificationEntered.TrySetResult();
                await ReleaseVerification.Task;
            }
            var revision = new TaskPreviewCheckRevision(Guid.NewGuid(), definition, VerifiedAt, "saved-evidence", "fixture-source");
            var receipt = Receipt(run, checkId, revision.Id, definition.Viewport);
            if (receipt.Passed)
                Saved = new(checkId, expectedVersion + 1, revision.Id, [.. Saved?.Revisions ?? [], revision]);
            return receipt;
        }

        public Task<TaskPreviewCheckReceipt> RunAsync(TaskPreviewRun run, long humanEpoch, Guid checkId, long expectedVersion,
            TaskPreviewCheckOverrides? inputs, CancellationToken ct)
        {
            Runs.Add((run, humanEpoch, checkId, expectedVersion, inputs));
            var revision = Saved!.Revisions.Single(item => item.Id == Saved.ActiveRevisionId);
            return Task.FromResult(Receipt(run, checkId, revision.Id, revision.Definition.Viewport));
        }

        public async Task RollbackAsync(TaskPreviewRun run, long humanEpoch, Guid checkId, long expectedVersion, Guid revisionId, CancellationToken ct)
        {
            Restores.Add((run, humanEpoch, checkId, expectedVersion, revisionId));
            if (HoldRestore)
            {
                RestoreEntered.TrySetResult();
                await ReleaseRestore.Task.WaitAsync(ct);
            }
            Saved = Saved! with { Version = expectedVersion + 1, ActiveRevisionId = revisionId };
        }

        Task<ComputerObservation> ITaskPreviewControl.ObserveHumanAsync(TaskPreviewRun run, long epoch, TaskPreviewViewport viewport, CancellationToken ct)
        {
            if (!NextObservationFails) return ObserveHumanAsync(run, epoch, viewport, ct);
            NextObservationFails = false;
            return Task.FromException<ComputerObservation>(new TimeoutException("fixture image timed out"));
        }

        private TaskPreviewCheckReceipt Receipt(TaskPreviewRun run, Guid id, Guid revision, TaskPreviewViewport viewport)
        {
            var passed = !NextFailure;
            NextFailure = false;
            var message = passed ? "Matching element is visible." : "Source changed before verification finished.";
            var mobile = viewport == TaskPreviewViewport.Mobile;
            return new(id, revision, run, passed, message,
                new(passed, message, 1, run.Origin + "/app", "path", viewport, mobile ? 390 : 1280, mobile ? 844 : 800, VerifiedAt),
                passed ? TaskPreviewCheckSource.Stable : TaskPreviewCheckSource.Changed, null, null, "launch", "run-evidence");
        }
    }
}
