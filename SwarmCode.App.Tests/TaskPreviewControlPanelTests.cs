using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Components.Chat;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Projects;
using SwarmCore.Abstractions.Computer;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Projects;
using SwarmCore.LlmRouting.Configuration;
using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class TaskPreviewControlPanelTests
{
    [Fact]
    public async Task Take_and_return_drain_input_and_only_dispatch_fresh_single_human_actions()
    {
        await using var scratch = TestTempDirectory.Create("task-preview-control-ui");
        await using var fixture = new ControlledPreview { HoldTake = true };
        await using var renderer = new BunitContext();
        var view = Render(renderer, fixture, new("task", scratch.Path, 1));
        await Click(view, "Preview");
        await Click(view, "Start preview");
        var originalRun = Assert.IsType<TaskPreviewRun>(fixture.ActiveRun);
        Assert.Contains("Agent controls the preview", Ownership(view));
        Assert.Empty(view.FindAll(".sess-preview__image--input"));

        var take = Click(view, "Take control");
        await fixture.TakeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("Waiting for agent input", view.Find("[role=status]").TextContent);
        Assert.Empty(view.FindAll(".sess-preview__image--input"));
        Assert.Empty(fixture.Inputs);
        fixture.ReleaseTake.TrySetResult();
        await take;
        Assert.Contains("You control the preview", Ownership(view));
        Assert.Single(view.FindAll(".sess-preview__image--input"));

        await Click(view, "Click point");
        await Click(view, "Scroll down");
        await view.Find("[aria-label='Preview key']").ChangeAsync(new ChangeEventArgs { Value = "Enter" });
        await Click(view, "Press key");
        await view.Find("[aria-label='Preview viewport']").ChangeAsync(new ChangeEventArgs { Value = "Mobile" });
        Assert.Equal(390, int.Parse(view.Find(".sess-preview__image--input").GetAttribute("width")!));
        await view.Find(".sess-preview input[type=text]").InputAsync(new ChangeEventArgs { Value = "A literal test" });
        await view.Find(".sess-preview input[type=text]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        Assert.Collection(fixture.Inputs,
            click => { Assert.Equal("click", click.Action.Type); Assert.Equal(0d, click.Action.X); Assert.Equal(0d, click.Action.Y); },
            scroll => { Assert.Equal("scroll", scroll.Action.Type); Assert.True(scroll.Action.ScrollY > 0); },
            key => { Assert.Equal("keypress", key.Action.Type); Assert.Equal("Enter", Assert.Single(key.Action.Keys)); },
            text => { Assert.Equal("type", text.Action.Type); Assert.Equal("A literal test", text.Action.Text); });
        Assert.All(fixture.Inputs, input => { Assert.Equal(originalRun, input.Run); Assert.Equal(2L, input.Epoch); });
        Assert.Equal(4, fixture.Inputs.Select(input => input.Observation).Distinct().Count());

        await Click(view, "Capture for draft");
        Assert.Empty(view.FindAll(".sess-preview__image--input"));
        Assert.Contains("Attach screenshot", view.Markup);
        await Click(view, "Resume preview input");
        Assert.Single(view.FindAll(".sess-preview__image--input"));
        await Click(view, "Return to agent");
        Assert.Contains("Agent controls the preview", Ownership(view));
        Assert.Empty(view.FindAll(".sess-preview__image--input"));
        Assert.Equal(3L, (await fixture.StateAsync(originalRun, default)).Epoch);
        Assert.Equal(originalRun, fixture.ActiveRun);
        Assert.Equal(4, fixture.Inputs.Count);
    }

    [Fact]
    public async Task An_unconfirmed_action_makes_the_image_inert_until_explicit_refresh_and_never_replays()
    {
        await using var scratch = TestTempDirectory.Create("task-preview-uncertain-input");
        await using var fixture = new ControlledPreview { NextUncertain = true };
        await using var renderer = new BunitContext();
        var view = Render(renderer, fixture, new("task", scratch.Path, 1));
        await Click(view, "Preview");
        await Click(view, "Start preview");
        await Click(view, "Take control");
        await Click(view, "Click point");
        var sent = Assert.Single(fixture.Inputs);
        Assert.Contains("input outcome is uncertain", view.Find("[role=status]").TextContent);
        Assert.Empty(view.FindAll(".sess-preview__image--input"));
        Assert.DoesNotContain("Press key", view.Markup);
        await Click(view, "Refresh preview");
        Assert.Single(fixture.Inputs);
        Assert.Single(view.FindAll(".sess-preview__image--input"));
        await Click(view, "Scroll up");
        Assert.NotEqual(sent.Observation, fixture.Inputs[1].Observation);
        Assert.Equal("scroll", fixture.Inputs[1].Action.Type);
    }

    [Fact]
    public async Task Navigation_during_takeover_prevents_old_owner_controls_or_input_in_the_new_task()
    {
        await using var scratch = TestTempDirectory.Create("task-preview-navigate-handoff");
        await using var fixture = new ControlledPreview { HoldTake = true };
        await using var renderer = new BunitContext();
        var view = Render(renderer, fixture, new("first", scratch.Path, 1));
        await Click(view, "Preview");
        await Click(view, "Start preview");
        var take = Click(view, "Take control");
        await fixture.TakeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        view.Render(p => p.Add(c => c.Binding, new TaskPreviewPanel.Scope("second", scratch.Path, 2)));
        view.WaitForAssertion(() => Assert.Contains("Ready to start", view.Markup));
        fixture.ReleaseTake.TrySetResult();
        await take;
        Assert.Empty(view.FindAll(".sess-preview__image--input"));
        Assert.DoesNotContain("Return to agent", view.Markup);
        Assert.Empty(fixture.Inputs);
        Assert.Equal(0, fixture.HumanObservations);
        Assert.Equal("first", fixture.ActiveRun?.Binding.TaskId);
    }

    [Fact]
    public async Task Desktop_source_reload_borrows_the_same_preview_and_keeps_task_draft_model_and_fallback()
    {
        await using var preview = new ControlledPreview();
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync(taskPreviewAgent: preview);
        var app = fixture.State;
        var workspace = app.Workspace!;
        Assert.Same(preview, workspace.Services.GetRequiredService<ITaskPreviewAgent>());
        await app.Sessions.SetModelAsync(fixture.Session.Id, "native", "fixture");
        var model = (await app.Sessions.GetAsync(fixture.Session.Id))!.Selection;
        var fallback = app.Preferences.Current.HandOffOnRefusal;
        await using var renderer = new BunitContext();
        renderer.JSInterop.Mode = JSRuntimeMode.Loose;
        renderer.Services.AddSingleton(app);
        renderer.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        renderer.Services.AddSingleton<IdeIntegration>();
        var session = renderer.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(c => c.SessionId, fixture.Session.Id));
        session.WaitForAssertion(() => Assert.NotNull(Draft(session.Instance)));
        var originalRunner = SessionField<ConversationRunner>(session.Instance, "_runner");
        var text = Draft(session.Instance)!;
        await session.InvokeAsync(() => Assert.True(text.SetText("Keep my chat draft")));
        var view = Render(renderer, preview, new(fixture.Session.Id, fixture.Root, 1));
        await Click(view, "Preview");
        await Click(view, "Start preview");
        await Click(view, "Take control");
        var ownedRun = preview.ActiveRun!;
        var stateBefore = await preview.StateAsync(ownedRun, default);

        var sources = new ModelSourcesStore(app.Paths);
        var savedSources = sources.Read();
        await sources.SaveAsync(savedSources with { Sources = [.. savedSources.Sources,
            new ConfiguredModelSource { Name = "disabled-fixture-source", Kind = "Compatible", Endpoint = "http://127.0.0.1:1/v1", Model = "fixture", Enabled = false }] });
        Assert.True(await app.ReloadWorkspaceAsync());
        await fixture.AppliedAsync();
        Assert.NotSame(workspace, app.Workspace);
        Assert.Same(preview, app.Workspace!.Services.GetRequiredService<ITaskPreviewAgent>());
        Assert.Equal(0, preview.Disposals);
        session.WaitForAssertion(() =>
        {
            Assert.NotSame(originalRunner, SessionField<ConversationRunner>(session.Instance, "_runner"));
            Assert.Equal(app.Workspace!.RuntimeReloadScope, Draft(session.Instance)?.Key.WorkspaceScope);
        });
        view.Render(p => p.Add(c => c.Binding, new TaskPreviewPanel.Scope(fixture.Session.Id, fixture.Root, 2)));
        view.WaitForAssertion(() => Assert.Contains("You control the preview", Ownership(view)));
        Assert.Equal(ownedRun, preview.ActiveRun);
        Assert.Equal(stateBefore.Epoch, (await preview.StateAsync(ownedRun, default)).Epoch);

        await view.Find(".sess-preview input[type=text]").InputAsync(new ChangeEventArgs { Value = "Only the preview" });
        await view.Find(".sess-preview input[type=text]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        Assert.Equal("Only the preview", Assert.Single(preview.Inputs).Action.Text);
        Assert.Equal("Keep my chat draft", Draft(session.Instance)?.Read()?.Text);
        Assert.Equal(model, (await app.Sessions.GetAsync(fixture.Session.Id))?.Selection);
        Assert.Equal(fallback, app.Preferences.Current.HandOffOnRefusal);
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }

    private static T SessionField<T>(SessionRuntimeRebindTests.SessionLifecycleHarness session, string field) =>
        (T)typeof(SwarmCode.App.Components.Pages.Session).GetField(field, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(session)!;

    private static SwarmCore.Coding.Files.SessionComposerDraftStore.Editor? Draft(SessionRuntimeRebindTests.SessionLifecycleHarness session) =>
        SessionField<SwarmCore.Coding.Files.SessionComposerDraftStore.Editor?>(session, "_draftEditor");

    private static IRenderedComponent<TaskPreviewPanel> Render(BunitContext renderer, ControlledPreview preview, TaskPreviewPanel.Scope scope) =>
        renderer.Render<TaskPreviewPanel>(p => p.Add(c => c.Binding, scope).Add(c => c.Preview, preview).Add(c => c.Control, preview)
            .Add(c => c.IsCurrent, () => true).Add(c => c.ReadPermission, () => new CodingPermissionDecision(CodingPermissionVerdict.Run, "Allowed"))
            .Add(c => c.PrepareSetup, () => Task.CompletedTask).Add(c => c.Attach, (_, _, _) => Task.CompletedTask));

    private static string Ownership(IRenderedComponent<TaskPreviewPanel> view) => view.Find("[aria-label='Input ownership']").TextContent;

    private static Task Click(IRenderedComponent<TaskPreviewPanel> view, string text) =>
        view.FindAll("button").Single(button => button.TextContent.Trim() == text).ClickAsync(new MouseEventArgs());

    internal class ControlledPreview : TaskPreviewPanelTests.PreviewFixture, ITaskPreviewControl, ITaskPreviewAgent
    {
        private long _epoch = 1;
        private TaskPreviewOwner _owner = TaskPreviewOwner.Agent;
        private ComputerObservation? _observation;
        private TaskPreviewViewport _viewport;
        public bool HoldTake { get; init; }
        public bool NextUncertain { get; set; }
        public int HumanObservations { get; private set; }
        public int Disposals { get; private set; }
        public TaskCompletionSource TakeEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseTake { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<(TaskPreviewRun Run, long Epoch, string Observation, ComputerAction Action)> Inputs { get; } = [];

        public Task<TaskPreviewControlState> StateAsync(TaskPreviewRun run, CancellationToken ct)
        {
            Assert.Equal(ActiveRun, run);
            return Task.FromResult(new TaskPreviewControlState(run, _epoch, _owner, _owner == TaskPreviewOwner.TakingControl, null));
        }

        public async Task<TaskPreviewControlState> TakeAsync(TaskPreviewRun run, long epoch, CancellationToken ct)
        {
            Assert.Equal(_epoch, epoch);
            Assert.Equal(TaskPreviewOwner.Agent, _owner);
            _owner = TaskPreviewOwner.TakingControl;
            TakeEntered.TrySetResult();
            if (HoldTake) await ReleaseTake.Task;
            _owner = TaskPreviewOwner.Human;
            _observation = null;
            ++_epoch;
            return await StateAsync(run, ct);
        }

        public Task<TaskPreviewControlState> ReturnAsync(TaskPreviewRun run, long epoch, CancellationToken ct)
        {
            Assert.Equal(_epoch, epoch);
            Assert.Equal(TaskPreviewOwner.Human, _owner);
            _owner = TaskPreviewOwner.Agent;
            _observation = null;
            ++_epoch;
            return StateAsync(run, ct);
        }

        public Task<ComputerObservation> ObserveHumanAsync(TaskPreviewRun run, long epoch, TaskPreviewViewport viewport, CancellationToken ct)
        {
            Assert.Equal(ActiveRun, run);
            Assert.Equal(_epoch, epoch);
            Assert.Equal(TaskPreviewOwner.Human, _owner);
            ++HumanObservations;
            _viewport = viewport;
            return Task.FromResult(FreshObservation(run, viewport));
        }

        public Task<ComputerActionResult> ActHumanAsync(TaskPreviewRun run, long epoch, string observationId, IReadOnlyList<ComputerAction> actions, CancellationToken ct)
        {
            Assert.Equal(_epoch, epoch);
            Assert.Equal(TaskPreviewOwner.Human, _owner);
            Assert.Equal(_observation?.ObservationId, observationId);
            Inputs.Add((run, epoch, observationId, Assert.Single(actions)));
            if (NextUncertain)
            {
                _observation = null;
                NextUncertain = false;
                return Task.FromResult(new ComputerActionResult(false, 0, null) { OutcomeUncertain = true });
            }
            return Task.FromResult(new ComputerActionResult(true, 1, FreshObservation(run, _viewport)));
        }

        private ComputerObservation FreshObservation(TaskPreviewRun run, TaskPreviewViewport viewport) => _observation = new(
            run.RunId.ToString("N"), run.TargetId, Guid.NewGuid().ToString("N"), run.Origin + "/page", DateTimeOffset.UtcNow,
            viewport == TaskPreviewViewport.Desktop ? 1280 : 390, viewport == TaskPreviewViewport.Desktop ? 800 : 844, 1)
        {
            PngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl2RsoAAAAASUVORK5CYII=",
        };

        public Task<TaskPreviewAgentObservation> ObserveAsync(string conversationId, string workingRoot, TaskPreviewViewport? viewport, CancellationToken ct, TaskPreviewWaitProgress? waitProgress = null) =>
            throw new InvalidOperationException("The preview UI must not invoke agent tools.");
        public Task<ComputerActionResult> ActAsync(string conversationId, string workingRoot, TaskPreviewAgentAction action, CancellationToken ct) =>
            throw new InvalidOperationException("The preview UI must not invoke agent tools.");
        public override ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }
}
