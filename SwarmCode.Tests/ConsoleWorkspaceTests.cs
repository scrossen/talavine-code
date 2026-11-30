using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Extensions;
using SwarmCode.Ui;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Checkpoints;
using SwarmCore.Coding.Extensions;
using SwarmCore.Coding.Review;
using SwarmCore.Coding.Routing;
using SwarmCore.Testing;
using Talavine.TestSupport;

namespace SwarmCode.Tests;

[Collection("Console input")]
public sealed class ConsoleWorkspaceTests
{
    [GitFact]
    public async Task Repl_budget_persists_caller_amount_and_explicit_removal_without_invoking_model()
    {
        await using var scratch = TestTempDirectory.Create("cli-budget");
        var fixture = await CreateTasksAsync(scratch.Path);
        await using var services = CreateServices(fixture);
        var recorder = new Recorder(_ => throw new Exception("An administrative command must not send a prompt."));
        using var runner = CreateRunner(fixture, services, recorder);
        var repl = new Repl(recorder, runner, null!, null!, fixture.Main, null, null)
            { Services = services, DataPaths = fixture.Paths, InitialConversationId = fixture.First.Id };
        var output = await RunReplAsync(repl, "/budget 1.25\n/budget\n/budget off\n/exit\n");
        Assert.Contains("Provider USD cap 1.25", output);
        Assert.Contains("Provider USD cap off", output);
        var saved = await new WorkspaceSessionCatalog(fixture.Paths).ReadBudgetAsync(fixture.First.Id);
        Assert.Equal(2, saved.Revision);
        Assert.Null(saved.LimitUsd);
    }

    [GitFact]
    public async Task Repl_resume_fork_new_undo_and_export_follow_the_selected_checkout()
    {
        await using var scratch = TestTempDirectory.Create("cli-wt");
        var fixture = await CreateTasksAsync(scratch.Path);
        var first = fixture.First.TaskWorktree!.Worktree.WorkingRoot;
        var second = fixture.Second.TaskWorktree!.Worktree.WorkingRoot;
        await using var services = CreateServices(fixture);
        var store = services.GetRequiredService<FileAgentSessionStore>();
        await store.AppendAsync(fixture.First.Id, ChatMessage.Text(ChatRole.User, "First saved transcript"));
        await store.AppendAsync(fixture.Second.Id, ChatMessage.Text(ChatRole.User, "Second saved transcript"));
        await SeedCheckoutAsync(fixture.Main, "main", services);
        await SeedCheckoutAsync(first, "first", services);
        await SeedCheckoutAsync(second, "second", services);

        var recorder = new Recorder(request =>
        {
            if (request.ConversationId == fixture.First.Id)
                File.WriteAllText(Path.Combine(request.Workspace!.FullRoot, "edit.txt"), "Edited by the first turn");
        });
        using var runner = CreateRunner(fixture, services, recorder);
        var repl = new Repl(recorder, runner, null!, null!, fixture.Main, null, null)
        { Services = services, DataPaths = fixture.Paths, InitialConversationId = fixture.First.Id };
        var output = await RunReplAsync(repl, $"""
            /status
            /hooks
            /permissions
            /inspect
            /undo
            y
            /export same-export.md
            /resume {fixture.Second.Id}
            /status
            /permissions
            /inspect
            /export same-export.md
            /export ../parent-export.md
            /fork
            /inspect
            /new
            /status
            /inspect
            /quit
            """);

        Assert.Collection(recorder.Requests,
            request => CheckRequest(request, first, "first"),
            request => CheckRequest(request, second, "second"),
            request => CheckRequest(request, second, "second"),
            request => CheckRequest(request, fixture.Main, "main"));
        var fork = (await fixture.Catalog.GetAsync(recorder.Requests[2].ConversationId))!;
        Assert.Equal(fixture.Second.Id, fork.ForkedFromSessionId);
        Assert.Equal(TaskWorktreeOwnership.Shared, recorder.Requests[2].Workspace!.TaskWorktree!.Ownership);
        Assert.Null(recorder.Requests[3].Workspace!.TaskWorktree);
        Assert.Contains($"Repository:  {first}", output);
        Assert.Contains($"Repository:  {second}", output);
        Assert.Contains($"Repository:  {fixture.Main}", output);
        Assert.Contains("Repository hooks are allowed", output);
        Assert.Contains("Repository deny rules (always applied): fixture-first-tool", output);
        Assert.Contains("Repository deny rules (always applied): fixture-second-tool", output);
        Assert.Contains("Undo these changes?", output);
        Assert.Equal("Base edit target", File.ReadAllText(Path.Combine(first, "edit.txt")));
        Assert.Equal("Base edit target", File.ReadAllText(Path.Combine(second, "edit.txt")));
        Assert.Equal("Base edit target", File.ReadAllText(Path.Combine(fixture.Main, "edit.txt")));
        Assert.Contains("First saved transcript", File.ReadAllText(Path.Combine(first, "same-export.md")));
        Assert.Contains("Second saved transcript", File.ReadAllText(Path.Combine(second, "same-export.md")));
        Assert.Contains("Second saved transcript", File.ReadAllText(Path.GetFullPath("../parent-export.md", second)));
        Assert.False(File.Exists(Path.Combine(fixture.Main, "same-export.md")));
    }

    [GitFact]
    public async Task A_moved_resume_or_stale_selection_cannot_dispatch_in_another_checkout()
    {
        await using var scratch = TestTempDirectory.Create("cli-wt-hold");
        var fixture = await CreateTasksAsync(scratch.Path);
        var first = fixture.First.TaskWorktree!.Worktree.WorkingRoot;
        var second = fixture.Second.TaskWorktree!.Worktree.WorkingRoot;
        await using var services = CreateServices(fixture);
        await SeedCheckoutAsync(fixture.Main, "main", services);
        await SeedCheckoutAsync(first, "first", services);
        await SeedCheckoutAsync(second, "second", services);
        var recorder = new Recorder(_ => File.WriteAllText(Path.Combine(first, "edit.txt"), "Changed by turn"));
        using var runner = CreateRunner(fixture, services, recorder);
        await runner.SelectTaskAsync(fixture.First.Id, requireSaved: true);
        Assert.Equal(first, (await runner.ReadSelectedWorkspaceAsync(fixture.First.Id))!.FullRoot);

        var stale = fixture.Second with { CreatedUtc = fixture.Second.CreatedUtc.AddSeconds(1) };
        await Assert.ThrowsAsync<TaskRecoveryRequiredException>(() => runner.SelectTaskAsync(stale.Id, expectedSession: stale));
        Assert.Equal(first, (await runner.ReadSelectedWorkspaceAsync(fixture.First.Id))!.FullRoot);
        Directory.Move(second, Path.Combine(scratch.Path, "moved"));
        var missing = await Assert.ThrowsAsync<TaskRecoveryRequiredException>(() => runner.SelectTaskAsync(fixture.Second.Id, requireSaved: true));
        Assert.Contains("working folder is unavailable", missing.Message);
        var deleted = await fixture.Catalog.CreateAsync(fixture.Main);
        await fixture.Catalog.DeleteAsync(deleted.Id);
        var tombstoned = await Assert.ThrowsAsync<TaskRecoveryRequiredException>(() => runner.SelectTaskAsync(deleted.Id, requireSaved: true));
        Assert.Contains("deleted", tombstoned.Message);

        await runner.RunAsync(fixture.First.Id, "Read @same.txt", null, default);
        var checkpoint = Assert.IsType<TurnCheckpointRecord>(runner.LastUndoable(fixture.First.Id));
        TestGit.RunChecked(first, "switch", "-c", "repurposed");
        var repurposed = await Assert.ThrowsAsync<TaskWorktreeUnavailableException>(() => runner.ReadSelectedWorkspaceAsync(fixture.First.Id));
        Assert.Contains("checkout or branch changed", repurposed.Message);
        await Assert.ThrowsAsync<TaskWorktreeUnavailableException>(() => runner.UndoAsync(fixture.First.Id, checkpoint, TurnUndoConflictMode.Refuse));
        Assert.Equal(TurnOutcome.Errored, await runner.RunAsync(fixture.First.Id, "Read @same.txt again", null, default));
        var hook = await SwarmCodeTurnHooks.BeforePromptAsync(services, fixture.First.Id, "test", default);
        Assert.True(hook.Blocked);
        Assert.Equal("test", hook.LaneMessage);
        Assert.DoesNotContain("hook cwd main", hook.LaneMessage);
        Assert.Single(recorder.Requests);
        Assert.Equal("Changed by turn", File.ReadAllText(Path.Combine(first, "edit.txt")));
        Assert.Equal("Base edit target", File.ReadAllText(Path.Combine(fixture.Main, "edit.txt")));
    }

    [GitFact]
    public async Task A_repurposed_checkout_holds_comparison_and_relative_export_but_keeps_explicit_exports_available()
    {
        await using var scratch = TestTempDirectory.Create("cli-wt-race");
        var fixture = await CreateTasksAsync(scratch.Path);
        var first = fixture.First.TaskWorktree!.Worktree.WorkingRoot;
        var comparison = new RecordedPanel();
        await using var services = CreateServices(fixture, comparison);
        await SeedCheckoutAsync(first, "first", services);
        await services.GetRequiredService<FileAgentSessionStore>().AppendAsync(fixture.First.Id,
            ChatMessage.Text(ChatRole.User, "Saved worktree transcript"));
        var recorder = new Recorder(_ => TestGit.RunChecked(first, "switch", "-c", "repurposed"));
        using var runner = CreateRunner(fixture, services, recorder);
        var repl = new Repl(recorder, runner, null!, null!, fixture.Main, null, null)
        { Services = services, DataPaths = fixture.Paths, InitialConversationId = fixture.First.Id };
        var absolute = Path.Combine(scratch.Path, "absolute.md");
        var output = await RunReplAsync(repl, $"""
            Read @same.txt before changing branches
            /compare Compare this
            /review Review this
            /export relative.md
            /export "{absolute}"
            /export
            /quit
            """);

        Assert.Single(recorder.Requests);
        Assert.Equal(0, comparison.Calls);
        Assert.Contains("[compare] The task's checkout or branch changed", output);
        Assert.Contains("Could not write the export: The task's checkout or branch changed", output);
        Assert.False(File.Exists(Path.Combine(first, "relative.md")));
        Assert.False(File.Exists(Path.Combine(fixture.Main, "relative.md")));
        Assert.Contains("Saved worktree transcript", File.ReadAllText(absolute));
        var defaultExport = Assert.Single(Directory.GetFiles(Path.Combine(fixture.Paths.RootDirectory, "exports"), "*.md"));
        Assert.Contains("Saved worktree transcript", File.ReadAllText(defaultExport));
    }

    [Fact]
    public async Task A_hook_given_a_disappeared_directory_never_runs_in_process_cwd()
    {
        await using var scratch = TestTempDirectory.Create("hook-cwd");
        var marker = Path.Combine(scratch.Path, "executed.txt");
        var hook = new CodingHook(CodingHookEvent.UserPromptSubmit, null, $"echo Wrong workspace > \"{marker}\"",
            TimeSpan.FromSeconds(5), ExtensionSource.User, "fixture");
        var execution = await new CodingHookRunner().RunOneAsync(hook, "{}", Path.Combine(scratch.Path, "missing"));
        Assert.NotNull(execution.StartError);
        Assert.False(File.Exists(marker));
    }

    private static void CheckRequest(CodingTurnRequest request, string root, string name)
    {
        Assert.Equal(root, request.Workspace!.FullRoot);
        Assert.Contains($"command from {name}", request.UserMessage);
        Assert.Contains($"file content from {name}", request.UserMessage);
        Assert.Contains($"hook cwd {name}", request.UserMessage);
        Assert.Contains($"repository-hook-{name}", request.UserMessage);
        Assert.Equal(new[] { $"fixture-{name}-tool" }, request.Permissions!.Deny);
    }

    private static async Task SeedCheckoutAsync(string root, string name, IServiceProvider services)
    {
        await File.WriteAllTextAsync(Path.Combine(root, "same.txt"), $"file content from {name}");
        await File.WriteAllTextAsync(Path.Combine(root, "hook-cwd.txt"), $"hook cwd {name}");
        var extensionDir = Path.Combine(root, ".swarmcode");
        var commandsDir = Directory.CreateDirectory(Path.Combine(extensionDir, "commands")).FullName;
        await File.WriteAllTextAsync(Path.Combine(commandsDir, "inspect.md"), $"Read @same.txt using the command from {name}.");
        await File.WriteAllTextAsync(Path.Combine(extensionDir, "settings.json"),
            JsonSerializer.Serialize(new { permissions = new { deny = new[] { $"fixture-{name}-tool" } } }));
        await File.WriteAllTextAsync(Path.Combine(extensionDir, "hooks.json"),
            JsonSerializer.Serialize(new { UserPromptSubmit = new[] { new { Command = $"echo repository-hook-{name}" } } }));
        var inspection = (await services.GetRequiredService<ICodingHookSource>().InspectRepositoryAsync(root))!;
        await services.GetRequiredService<ICodingHookApprovalStore>().ApproveAsync(root, inspection.Sha256!);
    }

    private static ServiceProvider CreateServices(Fixture fixture, RecordedPanel? comparison = null)
    {
        var shellRead = OperatingSystem.IsWindows() ? "type hook-cwd.txt" : "cat hook-cwd.txt";
        var services = new ServiceCollection().AddLogging()
            .AddSingleton(fixture.Catalog)
            .AddSingleton(fixture.Paths)
            .AddSingleton<FileTaskOwnership>()
            .AddSingleton(Options.Create(new CodingOptions
            {
                RepositoryRoot = fixture.Main,
                Hooks = new() { UserPromptSubmit = [new() { Command = shellRead }], SessionStart = [new() { Command = shellRead }] },
            }))
            .AddScoped<ICodingWorkspaceResolver, SessionCodingWorkspaceResolver>()
            .AddSingleton<FileAgentSessionStore>()
            .AddSingleton<IAgentSessionStore>(sp => sp.GetRequiredService<FileAgentSessionStore>())
            .AddSingleton<IConversationStore, FileConversationStore>()
            .AddSingleton<FileTranscriptJournal>()
            .AddSingleton<FileConversationJobStore>()
            .AddSingleton<ConversationForkService>()
            .AddSwarmCodeExtensionStores(fixture.Paths)
            .AddSingleton<ICodingHookSource, CodingHookSource>()
            .AddSingleton<CodingHookRunner>()
            .AddSingleton<CodingHooks>();
        if (comparison is not null)
            services.AddSingleton<IModelPanelCompletion>(comparison)
                .AddSingleton(Options.Create(new ModelPanelReviewOptions()))
                .AddSingleton<ICodingLaneSource>(new OptionsCodingLaneSource(Options.Create(new CodingLaneOptions
                { Lanes = [new("first", "provider-a", "model-a"), new("second", "provider-b", "model-b")] })))
                .AddSingleton<ModelPanelReviewService>();
        return services.BuildServiceProvider();
    }

    private static TurnRunner CreateRunner(Fixture fixture, IServiceProvider services, Recorder recorder)
        => new(recorder, new ConsoleRenderer(new() { Quiet = true }, TextWriter.Null, TextWriter.Null), false)
        { Services = services, Sessions = fixture.Catalog, RepositoryRoot = fixture.Main, Checkpoints = new(new TurnCheckpointOptions()) };

    private sealed record Fixture(string Main, SwarmCodeDataPaths Paths, WorkspaceSessionCatalog Catalog, WorkspaceSessionInfo First, WorkspaceSessionInfo Second);

    private static async Task<Fixture> CreateTasksAsync(string scratch)
    {
        var main = Directory.CreateDirectory(Path.Combine(scratch, "main")).FullName;
        TestGit.InitRepository(main);
        await File.WriteAllTextAsync(Path.Combine(main, "edit.txt"), "Base edit target");
        TestGit.RunChecked(main, "add", "edit.txt");
        TestGit.RunChecked(main, "commit", "-m", "Baseline");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch, "p"));
        var catalog = new WorkspaceSessionCatalog(paths);
        var service = new TaskWorkspaceService(catalog, paths);
        var choices = await service.ReadChoicesAsync(main);
        var branch = Assert.Single(choices.Branches);
        var first = await service.CreateAsync(choices, branch, null, null, null, false);
        var second = await service.CreateAsync(choices, branch, null, null, null, false);
        return new(main, paths, catalog, first, second);
    }

    private static async Task<string> RunReplAsync(Repl repl, string script)
    {
        var originalIn = Console.In;
        var originalOut = Console.Out;
        var originalError = Console.Error;
        using var input = new StringReader(script);
        using var output = new StringWriter();
        try
        {
            Console.SetIn(input);
            Console.SetOut(output);
            Console.SetError(output);
            await repl.RunAsync();
            return output.ToString();
        }
        finally
        {
            Console.SetIn(originalIn);
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    private sealed class Recorder(Action<CodingTurnRequest> onTurn) : ICodingTurnOrchestrator
    {
        public readonly List<CodingTurnRequest> Requests = [];
        public IReadOnlyList<CodingLane> Lanes => [];
        public CodingLane? ResolveLane(string? name) => null;

        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Requests.Add(request);
            onTurn(request);
            await Task.Yield();
            yield return new TurnCompleted("fixture", "Completed", TimeSpan.Zero);
            yield return new CodingAcceptanceEvaluated("fixture", CodingAcceptanceResult.Unverified);
        }
    }

    private sealed class RecordedPanel : IModelPanelCompletion
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<string> CompleteAsync(CodingLane lane, string prompt, int maxTokens, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult("This fixture should not be called.");
        }
    }
}
