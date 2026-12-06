using System.Runtime.CompilerServices;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Components.Pages;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCore.Agent.Runtime;
using SwarmCore.Chat.Components;
using SwarmCore.Coding.Routing;

namespace SwarmCode.App.Tests;

public sealed class ContextInspectorTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const string Prompt = "@sample.txt Explain this file. \n";

    [Fact]
    public async Task Task_context_keeps_draft_model_and_fallback_controls_and_rejects_a_changed_draft()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "sample.txt"), "sample evidence\n");
        await using var renderer = CreateRenderer(fixture.State);
        var page = renderer.Render<Session>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await StageOmissionAsync(page);

        var toggle = page.Find(".context-inspector > button");
        Assert.Equal("true", toggle.GetAttribute("aria-expanded"));
        Assert.Equal("0", page.Find("#" + toggle.GetAttribute("aria-controls")).GetAttribute("tabindex"));
        var fallback = Assert.Single(page.FindAll(".sess-route-status > summary"),
            summary => summary.TextContent.Contains("Abliterated fallback", StringComparison.Ordinal));
        Assert.NotNull(fallback.ParentElement);
        var trigger = page.Find("button[aria-label='Provider, model and reasoning effort']");
        Assert.Null(trigger.GetAttribute("tabindex"));
        await trigger.ClickAsync(new MouseEventArgs());
        var model = page.Find("input[aria-label='Search available AI models']");
        await model.InputAsync(new ChangeEventArgs { Value = "fixture-next" });
        var selectModel = Assert.Single(page.FindAll(".chat-model-picker__row"),
            option => option.TextContent.Contains("Use model ID: fixture-next", StringComparison.Ordinal));
        await selectModel.ClickAsync(new MouseEventArgs());
        page.WaitForAssertion(() =>
        {
            Assert.Contains("fixture-next", page.Find(".context-inspector__body").TextContent);
            Assert.Equal(Prompt, Draft(page).GetAttribute("value"));
            Assert.Contains("1 omitted", page.Find(".context-inspector > button").TextContent);
        }, Timeout);

        const string changed = Prompt + " ";
        await Draft(page).InputAsync(new ChangeEventArgs { Value = changed });
        Assert.Contains("Review source choices", page.Find(".context-inspector > button").TextContent);
        await page.Find("button[aria-label='Send']").ClickAsync(new MouseEventArgs());
        Assert.Equal(changed, Draft(page).GetAttribute("value"));
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
        Assert.Empty(fixture.State.TryGetRunner(fixture.Session.Id)!.QueuedMessages);

        var another = await fixture.State.Sessions.CreateAsync(fixture.Root, "Second task");
        page.Render(p => p.Add(x => x.SessionId, another.Id));
        page.WaitForAssertion(() =>
        {
            Assert.NotEqual(changed, Draft(page).GetAttribute("value"));
            Assert.DoesNotContain("Review source choices", page.Find(".context-inspector > button").TextContent);
        }, Timeout);
        await StageOmissionAsync(page);
        page.Render(p => p.Add(x => x.SessionId, fixture.Session.Id));
        page.WaitForAssertion(() =>
        {
            Assert.Equal(changed, Draft(page).GetAttribute("value"));
            Assert.Contains("fixture-next", page.Find(".composer-model__name").TextContent);
            Assert.Contains("Review source choices", page.Find(".context-inspector > button").TextContent);
        }, Timeout);
        await page.Find("button[aria-label='Send']").ClickAsync(new MouseEventArgs());
        Assert.Equal(changed, Draft(page).GetAttribute("value"));
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }

    [Theory]
    [InlineData(true, Prompt)]
    [InlineData(false, Prompt)]
    [InlineData(true, "@sample.txt")]
    [InlineData(false, "@sample.txt")]
    [InlineData(false, "@sample.txt. Explain this file.")]
    public async Task Send_of_a_leading_file_reference_records_the_choice_and_clears_only_the_admitted_draft(bool omit, string prompt)
    {
        var turn = new ObservedTurn();
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync(services =>
            services.AddSingleton<ICodingTurnOrchestrator>(turn));
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "sample.txt"), "sample evidence\n");
        await using var renderer = CreateRenderer(fixture.State);
        var page = renderer.Render<Session>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        if (omit)
            await StageOmissionAsync(page, prompt);
        else
            await OpenDraftContextAsync(page, prompt);
        await page.Find("button[aria-label='Send']").ClickAsync(new MouseEventArgs());
        try
        {
            CodingTurnRequest request;
            try { request = await turn.Started.Task.WaitAsync(Timeout); }
            catch (TimeoutException)
            {
                throw new InvalidOperationException("The fixture turn was not admitted. " + page.Find(".sess-body").TextContent);
            }
            Assert.Equal(omit ? prompt : prompt.Trim(), request.AuthenticatedOriginalUserMessage ?? request.UserMessage);
            Assert.Equal(!omit, request.UserMessage.Contains("sample evidence", StringComparison.Ordinal));
            page.WaitForAssertion(() =>
            {
                Assert.True(string.IsNullOrEmpty(Draft(page).GetAttribute("value")));
                Assert.Contains("The CLI’s internal context", page.Find(".context-inspector__body").TextContent);
                var evidence = page.Find("ol[aria-label='Observed source decisions in assembly order']").TextContent;
                Assert.Contains("sample.txt", evidence);
                Assert.Contains(omit ? "Excluded" : "Included", evidence);
                Assert.DoesNotContain("sample evidence", evidence);
                Assert.DoesNotContain("Estimated 0 tokens", page.Find(".context-inspector__body").TextContent);
            }, Timeout);
        }
        finally { turn.Release.TrySetResult(); }
    }

    [Fact]
    public async Task Remounting_a_task_keeps_an_unsent_omission_visible_and_holds_send_for_review()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "sample.txt"), "sample evidence\n");
        await using var renderer = CreateRenderer(fixture.State);
        var original = renderer.Render<Session>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await StageOmissionAsync(original);
        original.Dispose();

        var reopened = renderer.Render<Session>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        reopened.WaitForAssertion(() =>
        {
            Assert.Equal(Prompt, Draft(reopened).GetAttribute("value"));
            Assert.Contains("Review source choices", reopened.Find(".context-inspector > button").TextContent);
        }, Timeout);
        await reopened.Find("button[aria-label='Send']").ClickAsync(new MouseEventArgs());
        Assert.Equal(Prompt, Draft(reopened).GetAttribute("value"));
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }

    [Fact]
    public async Task Late_read_from_the_old_source_cannot_replace_the_current_source_or_its_attempt()
    {
        await using var renderer = new BunitContext();
        var release = new TaskCompletionSource<ContextDraftView>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new Source("first", release.Task);
        var current = new Source("second");
        var panel = renderer.Render<ContextInspectorPanel>(p => p.Add(x => x.Source, old)
            .Add(x => x.DraftText, "Inspect @first.txt").Add(x => x.CanChoose, true).Add(x => x.IsCurrent, () => true));
        Assert.False(old.ReadStarted.Task.IsCompleted);
        await panel.Find(".context-inspector > button").ClickAsync(new MouseEventArgs());
        var canceledRead = await old.ReadStarted.Task.WaitAsync(Timeout);
        var attempt = new ContextAttemptView(Guid.NewGuid(), "second", 3, 2, "Local lane", false,
            [new("Instruction", null, "repo guide", "Included", 50, 1, 2), new("File", null, null, "Withheld", 0)],
            [new("registration-id", "actual-model", 120, 400, "Ready")],
            [new("Budget", 3000, 1200, 5) { Applied = true }])
        {
            State = "Preflight checked",
            Reductions = [new("Narrowed history", null, 7)]
        };
        panel.Render(p => p.Add(x => x.Source, current).Add(x => x.DraftText, "Inspect @second.txt")
            .Add(x => x.Attempts, [attempt]).Add(x => x.SelectedModel, "preferred-model"));
        Assert.True(canceledRead.IsCancellationRequested);
        release.SetResult(old.View);
        panel.WaitForAssertion(() =>
        {
            var body = panel.Find(".context-inspector__body").TextContent;
            Assert.DoesNotContain("first.txt", body);
            var technical = Assert.Single(panel.FindAll("details"),
                details => details.QuerySelector("summary")?.TextContent == "Technical route details");
            Assert.False(technical.HasAttribute("open"));
            Assert.Contains("registration-id", technical.TextContent);
            Assert.All(panel.FindAll(".context-inspector__body p"),
                paragraph => Assert.DoesNotContain("registration-id", paragraph.TextContent));
            Assert.Contains("second.txt", body);
            Assert.Contains("preferred-model", body);
            Assert.Contains("actual-model", body);
            Assert.Contains("Estimated 120 tokens", body);
            Assert.Contains("400 token window", body);
            Assert.Contains("Preflight checked", body);
            Assert.Contains("Context compacted", body);
            Assert.Contains("7 message limit", body);
            var observed = panel.FindAll("ol[aria-label='Observed source decisions in assembly order'] li");
            Assert.Collection(observed, row => Assert.Contains("repo guide", row.TextContent),
                row => Assert.Contains("Withheld", row.TextContent));
        }, Timeout);
    }

    [Fact]
    public async Task Choice_for_an_unavailable_source_remains_visible_and_can_be_cleared()
    {
        await using var renderer = new BunitContext();
        var source = new Source("task");
        var choice = new ContextInspectorSelection(source, Prompt, source.View, ["test-key"]);
        var cleared = new TaskCompletionSource<ContextInspectorSelection?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var panel = renderer.Render<ContextInspectorPanel>(p => p.Add(x => x.Source, source)
            .Add(x => x.DraftText, Prompt).Add(x => x.Selection, choice).Add(x => x.IsCurrent, () => false)
            .Add(x => x.SelectionChanged, new Action<ContextInspectorSelection?>(selection => cleared.TrySetResult(selection))));
        Assert.Contains("Review source choices", panel.Find(".context-inspector > button").TextContent);
        await panel.Find(".context-inspector > button").ClickAsync(new MouseEventArgs());
        var clear = Assert.Single(panel.FindAll("button"), button => button.TextContent.Trim() == "Clear omissions and recheck");
        Assert.DoesNotContain("task.txt", panel.Find(".context-inspector__body").TextContent);
        await clear.ClickAsync(new MouseEventArgs());
        Assert.Null(await cleared.Task.WaitAsync(Timeout));
        Assert.False(source.ReadStarted.Task.IsCompleted);
    }

    private static BunitContext CreateRenderer(AppState app)
    {
        var renderer = new BunitContext();
        renderer.JSInterop.Mode = JSRuntimeMode.Loose;
        renderer.JSInterop.SetupModule("./js/modelPicker.js");
        renderer.JSInterop.SetupModule("./_content/SwarmCore.Chat.Components/composerModelPicker.js");
        renderer.Services.AddSingleton(app);
        renderer.Services.AddSingleton(new StarInvitationStore(app.Preferences));
        renderer.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        renderer.Services.AddSingleton<IdeIntegration>();
        return renderer;
    }

    private static IElement Draft(IRenderedComponent<Session> page) => page.Find("textarea.chat-composer__input");

    private static async Task StageOmissionAsync(IRenderedComponent<Session> page, string prompt = Prompt)
    {
        await OpenDraftContextAsync(page, prompt);
        await page.Find("ul[aria-label='Draft sources'] input[type='checkbox']").ChangeAsync(new ChangeEventArgs { Value = false });
        Assert.Contains("1 omitted", page.Find(".context-inspector > button").TextContent);
    }

    private static async Task OpenDraftContextAsync(IRenderedComponent<Session> page, string prompt = Prompt)
    {
        page.WaitForAssertion(() => Assert.False(Draft(page).HasAttribute("disabled")), Timeout);
        await Draft(page).InputAsync(new ChangeEventArgs { Value = prompt });
        await page.Find(".context-inspector > button").ClickAsync(new MouseEventArgs());
        page.WaitForAssertion(() => page.Find("ul[aria-label='Draft sources'] input[type='checkbox']"), Timeout);
    }

    private sealed class Source(string task, Task<ContextDraftView>? pending = null) : IContextInspectorSource
    {
        public TaskCompletionSource<CancellationToken> ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ContextDraftView View { get; } = new(Guid.NewGuid(), task, 1,
            [new("File", "test-key", task + ".txt", "Included", 20, 1, 2)]);

        public Task<ContextDraftView> ReadDraftAsync(string text, CancellationToken ct)
        {
            ReadStarted.TrySetResult(ct);
            return pending ?? Task.FromResult(View);
        }
    }

    private sealed class ObservedTurn : ICodingTurnOrchestrator
    {
        private static readonly CodingLane Lane = new("native", "CodexNative", "fixture");
        public IReadOnlyList<CodingLane> Lanes => [Lane];
        public CodingLane? ResolveLane(string? name) => Lane;
        public TaskCompletionSource<CodingTurnRequest> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            request.ContextObservation?.Begin(1, Lane.Name, native: true, request.SuppliedContext);
            Started.TrySetResult(request);
            await Release.Task.WaitAsync(ct);
            yield return new TurnCompleted("fixture-context-turn", "fixture finished", TimeSpan.Zero);
        }
    }
}
