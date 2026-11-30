using System.Reflection;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwarmCode.App.Components.Chat;
using SwarmCode.App.Components.Pages;
using SwarmCode.App.Components.Shared;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Projects;
using SwarmCode.Hosting.Scheduling;
using SwarmCode.Hosting.Tests;
using SwarmCore.Chat.Components;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Planning;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Tools.BackgroundShell;
using SwarmCore.Testing;
using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class SessionWorkspaceFileTests
{
    private const string SameFile = "same.txt";

    [GitFact]
    public async Task Changes_artifacts_and_editor_links_follow_the_selected_session_worktree()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        await using var worktrees = TestTempDirectory.Create("session-file-worktrees");
        var main = fixture.Root;
        var worktreesRoot = SwarmCore.Missions.SandboxPathResolver.ResolvePhysicalPath(worktrees.Path);
        var first = Path.Combine(worktreesRoot, "first");
        var second = Path.Combine(worktreesRoot, "second");
        TestGit.InitRepository(main);
        await File.WriteAllTextAsync(Path.Combine(main, SameFile), "baseline\n");
        TestGit.RunChecked(main, "add", "--", SameFile);
        TestGit.RunChecked(main, "commit", "-m", "Baseline");
        TestGit.RunChecked(main, "worktree", "add", "-b", "first-branch", first);
        TestGit.RunChecked(main, "worktree", "add", "-b", "second-branch", second);
        await File.WriteAllTextAsync(Path.Combine(main, SameFile), "main checkout content\n");
        await File.WriteAllTextAsync(Path.Combine(first, SameFile), "first worktree content\n");
        await File.WriteAllTextAsync(Path.Combine(second, SameFile), "second worktree content\n");

        var app = fixture.State;
        var firstSession = await app.Sessions.CreateAsync(main, laneName: "native", parentSessionId: fixture.Session.Id, workingRoot: first);
        var secondSession = await app.Sessions.CreateAsync(main, laneName: "native", parentSessionId: fixture.Session.Id, workingRoot: second);

        await using var renderer = new BunitContext();
        renderer.JSInterop.Mode = JSRuntimeMode.Loose;
        renderer.Services.AddSingleton(app);
        renderer.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        renderer.Services.AddSingleton<IdeIntegration>();
        var page = renderer.Render<WorkspaceSessionHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));

        // Keep the same page and foreground workspace while navigating between the sessions.
        var mainBranch = TestGit.RunChecked(main, "branch", "--show-current").Trim();
        await AssertFilesAsync(fixture.Session, main, mainBranch, "main checkout content");
        await AssertFilesAsync(firstSession, first, "first-branch", "first worktree content");
        var (secondChanges, secondEditor) = await AssertFilesAsync(secondSession, second, "second-branch", "second worktree content");

        var displayedCount = -1;
        using var brokenChanges = renderer.Render<ChangesPanel>(p => p.Add(x => x.Source, secondChanges)
            .Add(x => x.OnCountChanged, (int count) => displayedCount = count)
            .Add(x => x.FileActions, _ => builder => builder.AddContent(0, "Open selected file")));
        brokenChanges.WaitForAssertion(() =>
        {
            Assert.Equal("second-branch", brokenChanges.Find(".chat-changes__branch-name").TextContent);
            Assert.Equal(1, displayedCount);
        });
        SelectSameFile(brokenChanges);
        brokenChanges.WaitForAssertion(() => Assert.Contains("Open selected file", brokenChanges.Find(".chat-changes__diff").TextContent));
        using var brokenArtifact = renderer.Render<ArtifactPanel>(p => p.Add(x => x.RepositoryRoot, second).Add(x => x.FilePath, SameFile));
        brokenArtifact.WaitForAssertion(() => Assert.Equal("second worktree content", brokenArtifact.Find(".sess-artifacts__text").TextContent.Trim()));
        using var brokenEditor = renderer.Render<OpenInEditorButton>(p => p.Add(x => x.RepositoryRoot, second).Add(x => x.Targets, new[] { secondEditor }));

        TestGit.RunChecked(main, "worktree", "remove", "--force", second);
        brokenChanges.Find(".chat-changes__head button").Click();
        brokenChanges.WaitForAssertion(() =>
        {
            Assert.Contains("working folder is unavailable", brokenChanges.Find("[role=alert]").TextContent);
            Assert.Equal(0, displayedCount);
        });
        Assert.Empty(brokenChanges.FindAll(".chat-changes__diff"));
        Assert.DoesNotContain("Open selected file", brokenChanges.Markup);
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => secondChanges.GetDiffAsync(new(SameFile, " M"), default));
        brokenArtifact.FindAll(".sess-artifacts__toolbar button").Single(button => button.TextContent == "Refresh").Click();
        brokenArtifact.WaitForAssertion(() => Assert.Contains("working folder is unavailable", brokenArtifact.Find("[role=alert]").TextContent));
        Assert.Empty(brokenArtifact.FindAll(".sess-artifacts__preview"));
        brokenEditor.Find("button").Click();
        brokenEditor.WaitForAssertion(() => Assert.Contains("working folder is unavailable", brokenEditor.Find("[role=alert]").TextContent));

        await AssertFilesAsync(firstSession, first, "first-branch", "first worktree content");
        await AssertFilesAsync(secondSession, second, "second-branch", contents: null);
        Assert.Equal(main, app.Workspace!.RepositoryRoot);
        Assert.False(fixture.Turn.Started.Task.IsCompleted);

        async Task<(IChangesSource Source, EditorTarget Target)> AssertFilesAsync(WorkspaceSessionInfo session, string root, string branch, string? contents)
        {
            if (page.Instance.SessionId != session.Id) page.Render(p => p.Add(x => x.SessionId, session.Id));
            page.WaitForAssertion(() =>
            {
                Assert.False(Field<bool>(page.Instance, "_attaching"));
                Assert.Equal(session.Id, Assert.IsType<ConversationRunner>(Field<object?>(page.Instance, "_runner")).ConversationId);
            });

            var changes = await page.InvokeAsync(() =>
            {
                Invoke(page.Instance, "ToggleChanges");
                return Capture(page.Instance.RenderProduction);
            });
            var source = Parameter<ChangesPanel, IChangesSource>(changes, nameof(ChangesPanel.Source));
            var actions = Parameter<ChangesPanel, RenderFragment<ChangedFile>>(changes, nameof(ChangesPanel.FileActions));
            var editor = Capture(builder => actions(new ChangedFile(SameFile, " M"))(builder));
            var editorRoot = Parameter<OpenInEditorButton, string>(editor, nameof(OpenInEditorButton.RepositoryRoot));
            var target = Assert.Single(Parameter<OpenInEditorButton, IReadOnlyList<EditorTarget>>(editor, nameof(OpenInEditorButton.Targets)));
            Assert.Equal(root, editorRoot);

            var artifacts = await page.InvokeAsync(() =>
            {
                Invoke(page.Instance, "OpenArtifact", SameFile);
                return Capture(page.Instance.RenderProduction);
            });
            var artifactRoot = Parameter<ArtifactPanel, string>(artifacts, nameof(ArtifactPanel.RepositoryRoot));
            var artifactPath = Parameter<ArtifactPanel, string>(artifacts, nameof(ArtifactPanel.FilePath));
            Assert.Equal(root, artifactRoot);
            Assert.Equal(SameFile, artifactPath);

            using var changesPanel = renderer.Render<ChangesPanel>(p => p.Add(x => x.Source, source));
            using var artifactPanel = renderer.Render<ArtifactPanel>(p => p.Add(x => x.RepositoryRoot, artifactRoot).Add(x => x.FilePath, artifactPath));
            if (contents is null)
            {
                changesPanel.WaitForAssertion(() => Assert.Contains("working folder is unavailable", changesPanel.Find("[role=alert]").TextContent));
                artifactPanel.WaitForAssertion(() => Assert.Contains("working folder is unavailable", artifactPanel.Find("[role=alert]").TextContent));
                Assert.Null(EditorPathPolicy.Resolve(target.Path, editorRoot));
            }
            else
            {
                changesPanel.WaitForAssertion(() => Assert.Equal(branch, changesPanel.Find(".chat-changes__branch-name").TextContent));
                SelectSameFile(changesPanel);
                changesPanel.WaitForAssertion(() => Assert.Contains(contents, changesPanel.Find(".chat-changes__diff").TextContent));
                artifactPanel.WaitForAssertion(() => Assert.Equal(contents, artifactPanel.Find(".sess-artifacts__text").TextContent.Trim()));
                Assert.Equal(Path.Combine(root, SameFile), EditorPathPolicy.Resolve(target.Path, editorRoot));
            }
            return (source, target);
        }
    }

    [GitFact]
    public async Task Mounted_task_file_views_hold_when_the_worktree_switches_to_an_unrecorded_branch()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var main = fixture.Root;
        TestGit.InitRepository(main);
        await File.WriteAllTextAsync(Path.Combine(main, SameFile), "baseline\n");
        TestGit.RunChecked(main, "add", "--", SameFile);
        TestGit.RunChecked(main, "commit", "-m", "Baseline");
        var app = fixture.State;
        var choices = await app.ReadTaskWorktreeChoicesAsync();
        var task = await app.NewWorktreeTaskAsync(choices, Assert.Single(choices.Branches), null);
        var root = Assert.IsType<TaskWorktreeBinding>(task.TaskWorktree).Worktree.WorkingRoot;
        var path = Path.Combine(root, SameFile);
        await File.WriteAllTextAsync(path, "recorded task content\n");

        await using var taskPreview = new TaskPreviewPanelTests.PreviewFixture();
        await using var renderer = new BunitContext();
        renderer.JSInterop.Mode = JSRuntimeMode.Loose;
        renderer.Services.AddSingleton(app);
        renderer.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        renderer.Services.AddSingleton<IdeIntegration>();
        renderer.Services.AddSingleton<ITaskPreviewService>(taskPreview);
        var page = renderer.Render<WorkspaceSessionHarness>(p => p.Add(x => x.SessionId, task.Id));
        page.WaitForAssertion(() =>
        {
            Assert.False(Field<bool>(page.Instance, "_attaching"));
            Assert.Equal(root, Field<string>(page.Instance, "_workingRoot"));
        }, TimeSpan.FromSeconds(15));
        var taskFrames = await page.InvokeAsync(() => Capture(page.Instance.RenderProduction));
        var previewPanel = Assert.Single(taskFrames, frame => frame.FrameType == RenderTreeFrameType.Component && frame.ComponentType == typeof(TaskPreviewPanel));
        var worktreePanel = Assert.Single(taskFrames, frame => frame.FrameType == RenderTreeFrameType.Component && frame.ComponentType == typeof(TaskWorktreePanel));
        Assert.NotNull(previewPanel.ComponentKey);
        Assert.NotNull(worktreePanel.ComponentKey);
        Assert.NotEqual(worktreePanel.ComponentKey, previewPanel.ComponentKey);
        var previewScope = Parameter<TaskPreviewPanel, TaskPreviewPanel.Scope>(taskFrames, nameof(TaskPreviewPanel.Binding));
        Assert.Equal(task.Id, previewScope.TaskId);
        Assert.Equal(root, previewScope.WorkingRoot);

        var changesFrames = await page.InvokeAsync(() =>
        {
            Invoke(page.Instance, "ToggleChanges");
            return Capture(page.Instance.RenderProduction);
        });
        var source = Parameter<ChangesPanel, IChangesSource>(changesFrames, nameof(ChangesPanel.Source));
        var fileActions = Parameter<ChangesPanel, RenderFragment<ChangedFile>>(changesFrames, nameof(ChangesPanel.FileActions));
        var editorFrames = Capture(builder => fileActions(new ChangedFile("missing-fixture-file.txt", " M"))(builder));
        var editorValidate = Parameter<OpenInEditorButton, Func<CancellationToken, Task>>(editorFrames, nameof(OpenInEditorButton.ValidateWorkspace));
        var targets = Parameter<OpenInEditorButton, IReadOnlyList<EditorTarget>>(editorFrames, nameof(OpenInEditorButton.Targets));
        var previewFrames = await page.InvokeAsync(() =>
        {
            Invoke(page.Instance, "OpenArtifact", SameFile);
            return Capture(page.Instance.RenderProduction);
        });
        var previewValidate = Parameter<ArtifactPanel, Func<CancellationToken, Task>>(previewFrames, nameof(ArtifactPanel.ValidateWorkspace));

        using var changes = renderer.Render<ChangesPanel>(p => p.Add(x => x.Source, source));
        using var preview = renderer.Render<ArtifactPanel>(p => p.Add(x => x.RepositoryRoot, root).Add(x => x.FilePath, SameFile)
            .Add(x => x.ValidateWorkspace, previewValidate));
        using var editor = renderer.Render<OpenInEditorButton>(p => p.Add(x => x.RepositoryRoot, root).Add(x => x.Targets, targets)
            .Add(x => x.ValidateWorkspace, editorValidate));
        changes.WaitForAssertion(() => Assert.Single(changes.FindAll(".chat-changes__file")));
        preview.WaitForAssertion(() => Assert.Contains("recorded task content", preview.Markup));

        TestGit.RunChecked(root, "switch", "-c", "unrecorded-branch");
        await File.WriteAllTextAsync(path, "unrecorded branch content\n");
        changes.Find(".chat-changes__head button").Click();
        preview.FindAll(".sess-artifacts__toolbar button").Single(button => button.TextContent == "Refresh").Click();
        editor.Find("button").Click();
        changes.WaitForAssertion(() => Assert.Contains("checkout or branch changed", changes.Find("[role=alert]").TextContent));
        preview.WaitForAssertion(() => Assert.Contains("checkout or branch changed", preview.Find("[role=alert]").TextContent));
        editor.WaitForAssertion(() => Assert.Contains("checkout or branch changed", editor.Find("[role=alert]").TextContent));
        Assert.Empty(changes.FindAll(".chat-changes__file"));
        Assert.Empty(preview.FindAll(".sess-artifacts__preview"));
        Assert.DoesNotContain("unrecorded branch content", preview.Markup);
    }

    [Fact]
    public async Task Background_runner_registration_during_workspace_resolution_is_reconciled()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var scratch = TestTempDirectory.Create("session-background-workspace-race");
        var backgroundRoot = SwarmCore.Missions.SandboxPathResolver.ResolvePhysicalPath(scratch.Path);
        var delayOnce = 0;
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync(services =>
            services.AddSingleton<ICodingWorkspaceResolver>(sp =>
            {
                var options = sp.GetRequiredService<IOptions<CodingOptions>>();
                var inner = new SessionCodingWorkspaceResolver(sp.GetRequiredService<WorkspaceSessionCatalog>(), options);
                return new FixtureWorkspaceResolver(async (conversationId, ct) =>
                {
                    if (string.Equals(options.Value.RepositoryRoot, backgroundRoot, StringComparison.OrdinalIgnoreCase))
                        return new CodingWorkspace { RepositoryRoot = backgroundRoot };
                    if (Interlocked.Exchange(ref delayOnce, 0) != 0)
                    {
                        entered.TrySetResult();
                        await release.Task.WaitAsync(ct);
                    }
                    return await inner.ResolveAsync(conversationId, ct);
                });
            }));
        var app = fixture.State;
        var sessionId = fixture.Session.Id;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var foreground = Assert.IsType<ConversationRunner>(await app.GetRunnerAsync(sessionId).WaitAsync(timeout.Token));
        await using var renderer = new BunitContext();
        renderer.JSInterop.Mode = JSRuntimeMode.Loose;
        renderer.Services.AddSingleton(app);
        renderer.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        renderer.Services.AddSingleton<IdeIntegration>();
        ScheduledRunnerLease? background = null;
        try
        {
            // Delay the page's file-view lookup, after the foreground runner's owner recovery has finished.
            Interlocked.Exchange(ref delayOnce, 1);
            var page = renderer.Render<WorkspaceSessionHarness>(p => p.Add(x => x.SessionId, sessionId));
            await entered.Task.WaitAsync(timeout.Token);
            // Release the foreground owner while its read-only lookup is suspended. The scheduled lease
            // can then acquire the task without two runners holding durable ownership at the same time.
            var closeRunners = typeof(AppState).GetMethod("CloseRunnersAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await ((Task)closeRunners.Invoke(app, [Type.Missing])!).WaitAsync(timeout.Token);
            background = await app.ScheduledRuns.AcquireAsync(backgroundRoot, sessionId, timeout.Token);
            Assert.NotSame(foreground, background.Runner);
            await page.InvokeAsync(() => Assert.True(Field<bool>(page.Instance, "_attaching")));
            release.TrySetResult();

            page.WaitForAssertion(() =>
            {
                Assert.False(Field<bool>(page.Instance, "_attaching"));
                Assert.Same(background.Runner, Field<object?>(page.Instance, "_runner"));
                Assert.Equal(backgroundRoot, Field<string>(page.Instance, "_workingRoot"));
            });

            await background.ReleaseAsync();
            page.WaitForAssertion(() =>
            {
                Assert.False(Field<bool>(page.Instance, "_attaching"));
                var reopened = Assert.IsType<ConversationRunner>(app.TryGetRunner(sessionId));
                Assert.NotSame(foreground, reopened);
                Assert.NotSame(background.Runner, reopened);
                Assert.Same(reopened, Field<object?>(page.Instance, "_runner"));
                Assert.Equal(fixture.Root, Field<string>(page.Instance, "_workingRoot"));
            });
            Assert.False(fixture.Turn.Started.Task.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            if (background is not null) await background.ReleaseAsync();
        }
    }

    [Fact]
    public async Task Mounted_saved_session_attaches_when_its_editor_owner_publishes_without_a_foreground_workspace()
    {
        await using var scratch = TestTempDirectory.Create("session-editor-owner-publish");
        var paths = new SwarmCodeDataPaths(scratch.Combine("profile"));
        var repository = SwarmCore.Missions.SandboxPathResolver.ResolvePhysicalPath(
            Directory.CreateDirectory(scratch.Combine("repository")).FullName);
        await File.WriteAllTextAsync(paths.UserConfigPath, """
            {"Coding":{"SelfImprovement":{"Enabled":false},"Schedules":{"StartupDelay":"01:00:00"}},"CodingLanes":{"Lanes":[{"Name":"native","Provider":"CodexNative","Model":"fixture"}]}}
            """);
        await new SwarmCore.HarnessLearning.FileHarnessLearningState(Path.Combine(paths.RootDirectory, "harness-learning")).SetPausedAsync(true);
        var planRead = new HeldPlanRead();
        var turns = new RuntimeSettingsLifecycleTests.ControlledTurn();
        await using var app = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance,
            new EncryptedTestKeyStore(), configureWorkspaceServices: services =>
            {
                services.AddSingleton<IConversationPlanStore>(planRead);
                services.AddSingleton<ICodingTurnOrchestrator>(turns);
                services.AddSingleton(new CodingModelCatalog(new SwarmCore.LlmRouting.LlmProviderRegistry([]), []));
            }, editorDiscoveryDirectory: scratch.Combine("editor-discovery"));
        var session = await app.Sessions.CreateAsync(repository, laneName: "native");
        var unrelated = await app.Sessions.CreateAsync(repository, laneName: "native");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var editorTask = Assert.IsType<IdeCompanionTask>(
            await new IdeCompanionTasks(app.Sessions, paths, app.TryGetRunner).FindAsync(repository, session.Id, timeout.Token));

        await using var renderer = new BunitContext();
        renderer.JSInterop.Mode = JSRuntimeMode.Loose;
        renderer.Services.AddSingleton(app);
        renderer.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        renderer.Services.AddSingleton<IdeIntegration>();
        var page = renderer.Render<WorkspaceSessionHarness>(p => p.Add(c => c.SessionId, session.Id));
        page.WaitForAssertion(() =>
        {
            Assert.False(Field<bool>(page.Instance, "_attaching"));
            Assert.Null(Field<ConversationRunner?>(page.Instance, "_runner"));
        });
        var publish = app.EditorOwners.OpenAsync(editorTask, app.TryGetRunner, timeout.Token);
        try
        {
            await planRead.Entered.Task.WaitAsync(timeout.Token);
            Assert.Null(app.EditorOwners.Find(session.Id));
            Assert.Null(app.Workspace);
            Assert.Null(Field<ConversationRunner?>(page.Instance, "_runner"));
        }
        finally { planRead.Release.TrySetResult(); }
        await publish.WaitAsync(timeout.Token);
        var owner = Assert.IsType<ConversationRunner>(app.EditorOwners.Find(session.Id));
        Assert.True(owner.HasPublishedDesktopControl);
        page.WaitForAssertion(() =>
        {
            Assert.False(Field<bool>(page.Instance, "_attaching"));
            Assert.Same(owner, Field<ConversationRunner?>(page.Instance, "_runner"));
        }, TimeSpan.FromSeconds(10));
        var canUse = await page.InvokeAsync(() =>
        {
            var frames = Capture(page.Instance.RenderProduction);
            Assert.Same(owner.CommandControl, Parameter<BackgroundShellStrip, ITaskCommandControl>(frames, nameof(BackgroundShellStrip.Control)));
            var current = Parameter<BackgroundShellStrip, Func<bool>>(frames, nameof(BackgroundShellStrip.IsCurrent));
            Assert.True(current());
            return current;
        });
        page.Render(p => p.Add(c => c.SessionId, unrelated.Id));
        await page.InvokeAsync(() => Assert.False(canUse()));
        Assert.False(turns.Started.Task.IsCompleted);
        Assert.Null(app.Workspace);
    }

    private sealed class HeldPlanRead : IConversationPlanStore
    {
        private readonly InMemoryConversationPlanStore _inner = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event Action<string, ConversationPlan>? Changed
        {
            add => _inner.Changed += value;
            remove => _inner.Changed -= value;
        }
        public async ValueTask<ConversationPlan> GetAsync(string conversationId, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return await _inner.GetAsync(conversationId, ct);
        }
        public ValueTask<ConversationPlan> SetAsync(string conversationId, IReadOnlyList<PlanItem> items, CancellationToken ct = default)
            => _inner.SetAsync(conversationId, items, ct);
        public ValueTask DeleteAsync(string conversationId, CancellationToken ct = default) => _inner.DeleteAsync(conversationId, ct);
    }

    private sealed class FixtureWorkspaceResolver(Func<string, CancellationToken, Task<CodingWorkspace?>> resolve) : ICodingWorkspaceResolver
    {
        public Task<CodingWorkspace?> ResolveAsync(string conversationId, CancellationToken ct = default) => resolve(conversationId, ct);
    }

    private static void SelectSameFile(IRenderedComponent<ChangesPanel> panel)
        => panel.FindAll(".chat-changes__file").Single(button => button.QuerySelector(".chat-changes__path")?.GetAttribute("title") == SameFile).Click();

    private static RenderTreeFrame[] Capture(Action<RenderTreeBuilder> render)
    {
        using var builder = new RenderTreeBuilder();
        render(builder);
        var frames = builder.GetFrames();
        return frames.Array.Take(frames.Count).ToArray();
    }

    private static TValue Parameter<TComponent, TValue>(RenderTreeFrame[] frames, string name)
    {
        var componentIndex = Array.FindIndex(frames, frame => frame.FrameType == RenderTreeFrameType.Component && frame.ComponentType == typeof(TComponent));
        Assert.True(componentIndex >= 0, $"Missing {typeof(TComponent).Name}.");
        var attribute = Assert.Single(frames.Skip(componentIndex + 1).TakeWhile(frame => frame.FrameType == RenderTreeFrameType.Attribute), frame => frame.AttributeName == name);
        return Assert.IsAssignableFrom<TValue>(attribute.AttributeValue);
    }

    private static T Field<T>(Session page, string name)
        => (T)typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;

    private static void Invoke(Session page, string name, params object[] args)
        => typeof(Session).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, args);

    public sealed class WorkspaceSessionHarness : Session
    {
        // The .NET 11 RC bUnit renderer has a full-page render-diff issue. Render the production frame tree
        // separately, and use the live renderer for session lifecycle and the actual file-view components.
        protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, "Session file views fixture");
        public void RenderProduction(RenderTreeBuilder builder) => base.BuildRenderTree(builder);
    }
}
