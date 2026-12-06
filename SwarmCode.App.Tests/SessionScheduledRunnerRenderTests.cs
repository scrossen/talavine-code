using System.Reflection;
using System.Runtime.CompilerServices;
using Bunit;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Components.Chat;
using SwarmCode.App.Components.Pages;
using SwarmCode.App.Components.Shared;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Tests;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Tools.BackgroundShell;
using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class SessionScheduledRunnerRenderTests
{
    [Fact]
    public async Task Another_owner_opens_saved_read_only_view_without_recovering_or_sending()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var app = fixture.State;
        var task = await app.Sessions.CreateAsync(fixture.Session.RepositoryRoot, "Other host");
        var owners = new FileTaskOwnership(app.Paths);
        using var owner = owners.Acquire(task.Id);
        using (owners.Bind(owner))
        {
            new FileConversationJobStore(app.Paths).Save(task.Id, new() { State = "Running" });
            new FileTranscriptJournal(app.Paths).Append(task.Id, new NoticeEntry { Kind = NoticeKind.Info, Text = "Finished the first file." });
        }
        await using var renderer = new BunitContext();
        renderer.JSInterop.Mode = JSRuntimeMode.Loose;
        renderer.Services.AddSingleton(app);
        renderer.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        renderer.Services.AddSingleton<IdeIntegration>();
        var page = renderer.Render<BackgroundSessionHarness>(p => p.Add(x => x.SessionId, task.Id));
        page.WaitForAssertion(() => Assert.IsType<TaskObservation>(Field(page.Instance, "_observation")));
        await page.InvokeAsync(() =>
        {
            var text = Text(RenderProduction(page.Instance));
            Assert.Contains("Last saved while running", text);
            Assert.Contains("Finished the first file.", text);
            Assert.DoesNotContain("Continue interrupted work", text);
        });
        Assert.Null(app.TryGetRunner(task.Id));
        Assert.Equal("Running", new FileConversationJobStore(app.Paths).Load(task.Id)!.State);
    }

    [Fact]
    public async Task Stale_same_provider_picker_callback_cannot_overwrite_newer_editor_choice()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        await using var renderer = new BunitContext();
        renderer.JSInterop.Mode = JSRuntimeMode.Loose;
        renderer.Services.AddSingleton(fixture.State);
        renderer.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        renderer.Services.AddSingleton<IdeIntegration>();
        var page = renderer.Render<BackgroundSessionHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        page.WaitForAssertion(() => Assert.False((bool)Field(page.Instance, "_attaching")!));
        await page.InvokeAsync(async () =>
        {
            var frames = Expand(RenderProduction(page.Instance)).ToArray();
            var picker = Array.FindIndex(frames, f => f.FrameType == RenderTreeFrameType.Component && f.ComponentType.Name == "ChatModelPickerSurface");
            var changed = Assert.IsType<EventCallback<string>>(Assert.Single(frames.Skip(picker + 1).Take(frames[picker].ComponentSubtreeLength - 1),
                f => f.FrameType == RenderTreeFrameType.Attribute && f.AttributeName == "OnSelect").AttributeValue);
            var task = (await fixture.State.Sessions.GetAsync(fixture.Session.Id))!;
            await fixture.State.Sessions.SetStartingChoiceAsync(task.Id,task.StartingPreferenceRevision,"native","editor-choice");
            var refresh = typeof(Session).GetMethod("RefreshSessionRecordAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            await (Task<bool>)refresh.Invoke(page.Instance,[task.Id])!;
            await changed.InvokeAsync("native|older-desktop-choice");
            Assert.Equal("editor-choice",(await fixture.State.Sessions.GetAsync(task.Id))!.Selection!.Model);
        });
    }

    [Fact]
    public async Task Current_run_switch_is_explicit_and_queues_the_exact_preferred_route()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        await using var renderer = new BunitContext();
        renderer.JSInterop.Mode = JSRuntimeMode.Loose;
        renderer.Services.AddSingleton(fixture.State);
        renderer.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        renderer.Services.AddSingleton<IdeIntegration>();
        var page = renderer.Render<BackgroundSessionHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        page.WaitForAssertion(() => Assert.False((bool)Field(page.Instance, "_attaching")!));
        var runner = Assert.IsType<ConversationRunner>(Field(page.Instance, "_runner"));
        Assert.True(runner.TrySend("Hold the original turn", laneName: "native"));
        try
        {
            await fixture.Turn.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var turnId = Assert.IsType<string>(runner.ActiveRouteSwitchTurnId);
            await page.InvokeAsync(async () =>
            {
                var frames = Expand(RenderProduction(page.Instance)).ToArray();
                var modelPicker = Array.FindIndex(frames, frame => frame.FrameType == RenderTreeFrameType.Component
                    && frame.ComponentType.Name == "ChatModelPickerSurface");
                Assert.True(modelPicker >= 0, "The toolbar must render the model picker.");
                var modelChanged = Assert.IsType<EventCallback<string>>(Assert.Single(
                    frames.Skip(modelPicker + 1).Take(frames[modelPicker].ComponentSubtreeLength - 1),
                    frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "OnSelect").AttributeValue);
                await modelChanged.InvokeAsync("native|alternate-model");
                Assert.Empty(runner.RouteSwitches);

                var picker = Expand(RenderProduction(page.Instance)).ToArray();
                var label = Array.FindIndex(picker, frame => frame.FrameType == RenderTreeFrameType.Text && frame.TextContent == "Switch current run"
                    || frame.FrameType == RenderTreeFrameType.Markup && frame.MarkupContent == "Switch current run");
                Assert.True(label > 0, "The active model picker must expose the switch action.");
                var button = Array.FindLastIndex(picker, label - 1, frame => frame.FrameType == RenderTreeFrameType.Element && frame.ElementName == "button");
                Assert.True(button >= 0);
                var click = Assert.Single(picker[(button + 1)..label], frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "onclick").AttributeValue;
                await DispatchClickAsync(click);
                await DispatchClickAsync(click); // stale markup must not submit the same pending target twice
            });

            var receipt = Assert.Single(runner.RouteSwitches);
            Assert.Equal(turnId, receipt.TurnId);
            Assert.Equal(RouteSwitchStatus.Queued, receipt.Status);
            Assert.Equal("native", receipt.LaneName);
            Assert.Equal("CodexNative", receipt.Provider);
            Assert.Equal("alternate-model", receipt.Model);
            Assert.Equal("alternate-model", (await fixture.State.Sessions.GetAsync(fixture.Session.Id))!.ModelChoices["native"]);
            Assert.True(runner.IsRunning);
            Assert.Empty(runner.QueuedMessages);

            var unrecorded = receipt with { RequestId = "fixture-held", Status = RouteSwitchStatus.Held, Reason = "The switch was held before it was recorded." };
            var firstCompleted = NextCompletion(runner);
            fixture.Turn.Release.TrySetResult();
            await firstCompleted.WaitAsync(TimeSpan.FromSeconds(10));
            await page.InvokeAsync(() =>
            {
                CompleteUnrecordedSwitch(page.Instance, runner, unrecorded);
                Assert.Contains(unrecorded, DisplayedSwitches(page.Instance));
            });

            var nextCompleted = NextCompletion(runner);
            Assert.True(runner.TrySend("A newer turn without a switch", laneName: "native"));
            await nextCompleted.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(runner.ActiveRouteSwitchTurnId);
            var newTurnId = Assert.IsType<string>(runner.LastRouteSwitchTurnId);
            Assert.NotEqual(turnId, newTurnId);
            Assert.DoesNotContain(runner.RouteSwitches, saved => saved.TurnId == newTurnId);

            await page.InvokeAsync(() =>
            {
                Assert.DoesNotContain(unrecorded, DisplayedSwitches(page.Instance));
                var currentFeedback = unrecorded with { TurnId = newTurnId, RequestId = "newer-held" };
                CompleteUnrecordedSwitch(page.Instance, runner, currentFeedback);
                CompleteUnrecordedSwitch(page.Instance, runner, unrecorded with { RequestId = "late-old-held" });
                var displayed = DisplayedSwitches(page.Instance);
                Assert.Contains(currentFeedback, displayed);
                Assert.DoesNotContain(displayed, item => item.RequestId == "late-old-held");
            });
        }
        finally { fixture.Turn.Release.TrySetResult(); }

        static Task DispatchClickAsync(object callback) => callback switch
        {
            EventCallback handler => handler.InvokeAsync(new MouseEventArgs()),
            EventCallback<MouseEventArgs> handler => handler.InvokeAsync(new MouseEventArgs()),
            Func<Task> action => action(),
            _ => throw new InvalidOperationException("The switch button did not render a click callback."),
        };

        static Task NextCompletion(ConversationRunner runner)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnFinished(TurnResult _)
            {
                runner.TurnFinished -= OnFinished;
                completion.TrySetResult();
            }
            runner.TurnFinished += OnFinished;
            return completion.Task;
        }

        static void CompleteUnrecordedSwitch(Session page, ConversationRunner runner, RouteSwitchReceipt receipt)
        {
            var method = typeof(Session).GetMethod("RecordTransientRouteSwitchFeedback", BindingFlags.Instance | BindingFlags.NonPublic)!;
            method.Invoke(page, [runner, Field(page, "_attachGeneration"), receipt]);
        }

        static IReadOnlyList<RouteSwitchReceipt> DisplayedSwitches(BackgroundSessionHarness page)
            => Assert.IsAssignableFrom<IReadOnlyList<RouteSwitchReceipt>>(Assert.Single(RenderProduction(page),
                frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == nameof(CodingRouteStatus.RouteSwitches)).AttributeValue);
    }

    [Fact]
    public async Task Background_session_renders_its_existing_runner_without_opening_a_foreground_repository()
    {
        await using var scratch = TestTempDirectory.Create("scheduled-session-render");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        var repository = Path.Combine(scratch.Path, "background-repository");
        Directory.CreateDirectory(repository);
        await File.WriteAllTextAsync(paths.UserConfigPath, """
            {"Coding":{"SelfImprovement":{"Enabled":false},"Schedules":{"StartupDelay":"01:00:00"}},"CodingLanes":{"DefaultLane":"fixture","Lanes":[{"Name":"fixture","Provider":"CodexNative","Model":"fixture"}]}}
            """);
        await new SwarmCore.HarnessLearning.FileHarnessLearningState(Path.Combine(paths.RootDirectory, "harness-learning")).SetPausedAsync(true);
        var turns = new NoTurns();
        var workspaceBuilds = 0;
        await using var app = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance,
            new EncryptedTestKeyStore(), configureWorkspaceServices: services =>
            {
                Interlocked.Increment(ref workspaceBuilds);
                services.AddSingleton<ICodingTurnOrchestrator>(turns);
                services.AddSingleton(new CodingModelCatalog(new SwarmCore.LlmRouting.LlmProviderRegistry([]), []));
            });
        var session = await app.Sessions.CreateAsync(repository, laneName: "fixture");
        var lease = await app.ScheduledRuns.AcquireAsync(repository, session.Id, default);
        await using var leaseLifetime = new LeaseLifetime(lease);
        var original = lease.Runner;
        Assert.Same(original, app.ScheduledRuns.TryGetRunner(session.Id));
        Assert.Null(app.Workspace);
        var builds = workspaceBuilds;

        await using var renderer = new BunitContext();
        renderer.JSInterop.Mode = JSRuntimeMode.Loose;
        renderer.Services.AddSingleton(app);
        renderer.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        renderer.Services.AddSingleton<IdeIntegration>();
        // The .NET 11 RC renderer has a known full-page diff issue. Actual
        // production attachment executes; the parent render is captured separately.
        var page = renderer.Render<BackgroundSessionHarness>(p => p.Add(x => x.SessionId, session.Id));
        page.WaitForAssertion(() => Assert.Same(original, Field(page.Instance, "_runner")));
        page.WaitForAssertion(() => Assert.False((bool)Field(page.Instance, "_attaching")!));

        Func<string, Action<bool>?>? beginDestinationSave = null;
        EventCallback<string> submit = default;
        EventCallback<ModelCompareStart> compare = default;
        // Execute the REAL parent render method once after attachment, inspecting its
        // render frames rather than replacing the conditional with a test predicate.
        await page.InvokeAsync(() =>
        {
            using var builder = new RenderTreeBuilder();
            page.Instance.RenderProduction(builder);
            var output = builder.GetFrames();
            var frames = output.Array.Take(output.Count).ToArray();
            Assert.Contains(frames, frame => frame.FrameType == RenderTreeFrameType.Attribute
                && frame.AttributeName == "class" && (frame.AttributeValue as string)?.StartsWith("sess-page", StringComparison.Ordinal) == true);
            Assert.DoesNotContain(frames, frame => frame.FrameType == RenderTreeFrameType.Text && frame.TextContent == "Open a repository");
            Assert.Contains(frames, frame => frame.FrameType == RenderTreeFrameType.Component
                && frame.ComponentType == typeof(SessionHeader));
            var queue = Assert.Single(frames, frame => frame.FrameType == RenderTreeFrameType.Component
                && frame.ComponentType == typeof(LocalRuntimeQueue));
            var routes = Assert.Single(frames, frame => frame.FrameType == RenderTreeFrameType.Component
                && frame.ComponentType == typeof(CodingRouteStatus));
            Assert.NotNull(queue.ComponentKey);
            Assert.NotNull(routes.ComponentKey);
            Assert.NotEqual(queue.ComponentKey, routes.ComponentKey);
            beginDestinationSave = Assert.IsType<Func<string, Action<bool>?>>(Assert.Single(frames,
                frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == nameof(CodingRouteStatus.BeginDestinationSave)).AttributeValue);
            // AttachmentIntake renders the actual composer and its callback through child content.
            submit = Assert.IsType<EventCallback<string>>(Assert.Single(Expand(frames),
                frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "OnSend").AttributeValue);
            compare = Assert.IsType<EventCallback<ModelCompareStart>>(Assert.Single(frames,
                frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == nameof(ModelCompareDialog.OnStart)).AttributeValue);
        });

        // The real index lease delays the writer while the production parent receives a stale
        // delivery event, as it can when Send or Enter is pressed before the new render arrives.
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var route = renderer.Render<CodingRouteStatus>(p => p
            .Add(c => c.Status, original.ReadRouteStatus("fixture", "fixture", false))
            .Add(c => c.TaskSession, session).Add(c => c.SessionCatalog, app.Sessions)
            .Add(c => c.BeginDestinationSave, id =>
            {
                var finish = beginDestinationSave!(id);
                Assert.NotNull(finish);
                saving.TrySetResult();
                return finish;
            }));
        Task edit;
        using (new FileStream(paths.SessionIndexPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            edit = route.Find("input[type=checkbox]").ChangeAsync(true);
            await saving.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await page.InvokeAsync(async () =>
            {
                var frames = RenderProduction(page.Instance);
                Assert.Contains("Saving inference setting…", Text(frames));
                Assert.Contains(frames, frame => frame.FrameType == RenderTreeFrameType.Attribute
                    && frame.AttributeName == nameof(PlanChecklist.ApprovalDisabled) && frame.AttributeValue is true);
                Assert.Contains(frames, frame => frame.FrameType == RenderTreeFrameType.Attribute
                    && frame.AttributeName == nameof(ModelCompareDialog.StartBlockedReason)
                    && Equals(frame.AttributeValue, "Wait for the inference setting to be confirmed."));
                await submit.InvokeAsync("Do not deliver while the inference setting is saving.");
                await compare.InvokeAsync(new("Do not compare while the inference setting is saving.",
                    [new("fixture", "a"), new("fixture", "b")], new("fixture", "a")));
                Assert.DoesNotContain("Comparing models is unavailable", Text(RenderProduction(page.Instance)));
            });
            Assert.Empty(original.Entries.OfType<UserEntry>());
            Assert.False((await new WorkspaceSessionCatalog(paths).GetAsync(session.Id))!.LocalInferenceOnly);
            Assert.Equal(0, turns.Calls);
        }
        await edit.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True((await app.Sessions.GetAsync(session.Id))!.LocalInferenceOnly);
        await page.InvokeAsync(() => Assert.DoesNotContain("Saving inference setting…", Text(RenderProduction(page.Instance))));

        // Render the actual command strip using the control supplied by the real Session.
        ITaskCommandControl? commandControl = null;
        Func<bool>? canUseCommands = null;
        const string unsentDraft = "Keep this draft when running a command.";
        var modelBeforeCommand = Field(page.Instance, "_model");
        var savedBeforeCommand = (await app.Sessions.GetAsync(session.Id))!;
        await page.InvokeAsync(() =>
        {
            typeof(Session).GetMethod("SetComposerText", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(page.Instance, [unsentDraft, true]);
            var frames = RenderProduction(page.Instance);
            var index = Array.FindIndex(frames, frame => frame.FrameType == RenderTreeFrameType.Component
                && frame.ComponentType == typeof(BackgroundShellStrip));
            Assert.True(index >= 0);
            var attributes = frames.Skip(index + 1).Take(frames[index].ComponentSubtreeLength - 1)
                .Where(frame => frame.FrameType == RenderTreeFrameType.Attribute).ToDictionary(frame => frame.AttributeName);
            commandControl = Assert.IsAssignableFrom<ITaskCommandControl>(attributes[nameof(BackgroundShellStrip.Control)].AttributeValue);
            canUseCommands = Assert.IsType<Func<bool>>(attributes[nameof(BackgroundShellStrip.IsCurrent)].AttributeValue);
            Assert.Same(original.CommandControl, commandControl);
        });
        var commandPanel = renderer.Render<BackgroundShellStrip>(p => p.Add(c => c.Control, commandControl)
            .Add(c => c.SessionId, session.Id).Add(c => c.IsCurrent, canUseCommands));
        await CommandButton("Run command").ClickAsync(new MouseEventArgs());
        await commandPanel.Find("[aria-label='Command']").InputAsync(new ChangeEventArgs
        {
            Value = OperatingSystem.IsWindows() ? "cd & exit /b 7" : "pwd; exit 7"
        });
        if (OperatingSystem.IsWindows())
        {
            commandPanel.WaitForAssertion(() => Assert.False(CommandButton("Run").HasAttribute("disabled")), TimeSpan.FromSeconds(10));
            Assert.Contains(repository, commandPanel.Find(".sess-command__folder").TextContent, StringComparison.OrdinalIgnoreCase);
            await CommandButton("Run").ClickAsync(new MouseEventArgs());
            commandPanel.WaitForAssertion(() =>
            {
                Assert.Contains(repository, commandPanel.Find("pre").TextContent, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("Exit code 7", commandPanel.Markup);
                Assert.Contains("User", commandPanel.Markup);
            }, TimeSpan.FromSeconds(10));
        }
        else
        {
            commandPanel.WaitForAssertion(() =>
            {
                Assert.True(CommandButton("Run").HasAttribute("disabled"));
                Assert.Contains("child processes stop with the task", commandPanel.Markup);
            });
        }
        if (SwarmCore.Abstractions.Processes.WindowsPseudoConsole.IsSupported)
        {
            Assert.IsAssignableFrom<ITaskTerminalControl>(commandControl);
            await CommandButton("Terminal").ClickAsync(new MouseEventArgs());
            commandPanel.WaitForAssertion(() => Assert.False(CommandButton("New terminal").HasAttribute("disabled")), TimeSpan.FromSeconds(10));
            Assert.Empty(commandPanel.FindAll("[data-terminal-session]"));
            Assert.Empty(commandPanel.FindAll("input[aria-label='Command']"));
        }
        AngleSharp.Dom.IElement CommandButton(string label) =>
            Assert.Single(commandPanel.FindAll("button"), button => button.TextContent.Trim() == label);
        var savedAfterCommand = (await app.Sessions.GetAsync(session.Id))!;
        Assert.Equal(unsentDraft, Field(page.Instance, "_draft"));
        Assert.Equal(modelBeforeCommand, Field(page.Instance, "_model"));
        Assert.Equal(savedBeforeCommand.StartingPreferenceRevision, savedAfterCommand.StartingPreferenceRevision);
        Assert.Equal(savedBeforeCommand.LocalInferenceOnly, savedAfterCommand.LocalInferenceOnly);
        Assert.Empty(original.Entries.OfType<UserEntry>());
        Assert.Equal(0, turns.Calls);

        // Exercise the actual goal-control fragment, including a retained 8k request.
        var objective = "Retained instructions " + new string('x', 8000);
        var goal = await app.Goals.CreateOrJoinAsync(new() { Surface = "coding", PartitionKey = CodingGoalOrchestrator.Partition,
            ConversationId = session.Id, IdempotencyKey = session.Id, ExecutorKey = CodingGoalOrchestrator.ExecutorKey,
            ObjectiveText = objective, ObjectiveSummary = "Saved goal", Authority = ContinualObjectiveAuthority.UserRequested("Fixture") }, DateTimeOffset.UtcNow);
        void RunnerField(string name, object? value) => typeof(ConversationRunner).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(original, value);
        RunnerField("_goal", goal); RunnerField("_jobState", "Interrupted"); RunnerField("_jobRequest", objective);
        await page.InvokeAsync(() =>
        {
            var frames = RenderProduction(page.Instance);
            var controls = Assert.Single(frames, frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "Controls");
            using var builder = new RenderTreeBuilder(); ((RenderFragment)controls.AttributeValue)(builder);
            var content = Text(builder.GetFrames().Array.Take(builder.GetFrames().Count));
            Assert.True(content.IndexOf("Cancel goal", StringComparison.Ordinal) < content.IndexOf(objective, StringComparison.Ordinal));
            Assert.Contains(objective, content);
            Assert.Contains("Continue interrupted work", Text(frames));
            RunnerField("_goal", goal with { Status = ContinualObjectiveStatus.Cancelled });
            Assert.DoesNotContain("Continue interrupted work", Text(RenderProduction(page.Instance)));
            RunnerField("_goal", null);
            Assert.Contains("Continue interrupted work", Text(RenderProduction(page.Instance)));
        });

        Assert.Null(app.Workspace);
        Assert.False(app.IsOpeningWorkspace);
        Assert.Same(original, app.ScheduledRuns.TryGetRunner(session.Id));
        Assert.Same(original, Field(page.Instance, "_runner"));
        Assert.Equal(builds, workspaceBuilds);
        Assert.Equal(1, app.ScheduledRuns.BackgroundWorkspaceCount);
        Assert.Equal(0, turns.Calls);
    }

    private static object? Field(Session page, string name)
        => typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page);

    private static RenderTreeFrame[] RenderProduction(BackgroundSessionHarness page)
    { using var builder = new RenderTreeBuilder(); page.RenderProduction(builder); return builder.GetFrames().Array.Take(builder.GetFrames().Count).ToArray(); }
    private static string Text(IEnumerable<RenderTreeFrame> frames) => string.Concat(Expand(frames).Select(frame => frame.FrameType switch
    { RenderTreeFrameType.Text => frame.TextContent, RenderTreeFrameType.Markup => frame.MarkupContent, _ => "" }));
    private static IEnumerable<RenderTreeFrame> Expand(IEnumerable<RenderTreeFrame> frames, int depth = 0)
    {
        foreach (var frame in frames)
        {
            yield return frame;
            if (depth >= 12 || frame.FrameType != RenderTreeFrameType.Attribute || frame.AttributeValue is not RenderFragment fragment) continue;
            using var builder = new RenderTreeBuilder(); fragment(builder);
            foreach (var child in Expand(builder.GetFrames().Array.Take(builder.GetFrames().Count).ToArray(), depth + 1)) yield return child;
        }
    }

    public sealed class BackgroundSessionHarness : Session
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, "Session lifecycle fixture");
        // A base call deliberately bypasses the test render override. Reflection
        // Invoke would virtual-dispatch back to that override and miss the branch.
        public void RenderProduction(RenderTreeBuilder builder) => base.BuildRenderTree(builder);
    }

    private sealed class LeaseLifetime(SwarmCode.Hosting.Scheduling.ScheduledRunnerLease lease) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => lease.ReleaseAsync();
    }

    private sealed class NoTurns : ICodingTurnOrchestrator
    {
        public int Calls;
        private static readonly CodingLane Lane = new("fixture", "CodexNative", "fixture");
        public IReadOnlyList<CodingLane> Lanes => [Lane];
        public CodingLane? ResolveLane(string? name) => Lane;
        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            await Task.Yield();
            throw new InvalidOperationException("Opening a background session must not start a model turn.");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }
}
