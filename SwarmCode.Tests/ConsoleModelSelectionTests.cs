using System.Runtime.CompilerServices;
using SwarmCode.Hosting;
using SwarmCode.Ui;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.Decisions;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Coding;
using SwarmCore.Coding.Extensions;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;
using SwarmCode.Hosting.Goals;

namespace SwarmCode.Tests;

[Collection("Console input")]
public sealed class ConsoleModelSelectionTests
{
    [Fact]
    public async Task Local_only_command_persists_independently_of_model_changes_and_can_be_relaxed()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-cli-local-inference");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var session = await sessions.CreateAsync(scratch.Path);
        var recorder = new Recorder();
        var output = await RunReplAsync(recorder, Runner(recorder, paths, sessions), scratch.Path,
            "/local-only on\n/model custom\nRead one", conversation: session.Id);
        Assert.Contains("Local inference only is on", output);
        Assert.True(Assert.Single(recorder.Requests).LocalInferenceOnly);
        var reopened = new WorkspaceSessionCatalog(paths);
        Assert.True((await reopened.GetAsync(session.Id))!.LocalInferenceOnly);
        await RunReplAsync(recorder, Runner(recorder, paths, reopened), scratch.Path, "/local-only off\nRead two", conversation: session.Id);
        Assert.False(recorder.Requests.Last().LocalInferenceOnly);
        Assert.Equal(2, (await sessions.GetAsync(session.Id))!.DestinationRevision);
    }

    private sealed class Recorder : ICodingTurnOrchestrator
    {
        public IReadOnlyList<CodingLane> Lanes => [new("api", "fixture", "default"), new("other", "fixture", "other-default")];
        public List<CodingTurnRequest> Requests { get; } = [];
        public string DefaultLane { get; init; } = "api";
        public Func<CodingTurnRequest, Task>? BeforeReply { get; init; }
        public CodingLane? ResolveLane(string? name) => Lanes.FirstOrDefault(l => l.Name == (name ?? DefaultLane));
        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Requests.Add(request);
            if (BeforeReply is not null) await BeforeReply(request);
            yield return new TurnCompleted("fixture", "Read complete", TimeSpan.Zero);
            yield return new CodingAcceptanceEvaluated("fixture", CodingAcceptanceResult.Unverified);
        }
    }

    private static TurnRunner Runner(Recorder recorder, SwarmCodeDataPaths paths, WorkspaceSessionCatalog sessions, IServiceProvider? services = null)
        => new(recorder, new ConsoleRenderer(new() { Quiet = true }, new StringWriter(), new StringWriter()), false)
        {
            Sessions = sessions,
            Decisions = new(new(paths), sessions, new ModelDecisionSelector([]), new(paths)), // Automatic selection is disabled.
            RepositoryRoot = paths.RootDirectory,
            Services = services,
        };

    private static async Task<string> RunReplAsync(Recorder recorder, TurnRunner runner, string root, string input,
        string? initialLane = null, string? conversation = null)
    {
        var repl = new Repl(recorder, runner, null!, null!, root, initialLane, "api")
            { InitialConversationId = conversation, Services = runner.Services };
        var originalIn = Console.In;
        var originalOut = Console.Out;
        var originalError = Console.Error;
        using var reader = new StringReader(input + "\n/quit\n");
        using var output = new StringWriter();
        try
        {
            Console.SetIn(reader);
            Console.SetOut(output);
            Console.SetError(output);
            await repl.RunAsync();
        }
        finally
        {
            Console.SetIn(originalIn);
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
        return output.ToString();
    }

    [Fact]
    public async Task Model_commands_reach_requests_and_auto_restores_the_lane_default()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-model-commands");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var recorder = new Recorder();
        await RunReplAsync(recorder, Runner(recorder, paths, sessions), scratch.Path,
            "/lane api\n/model custom\nRead one\n/model next\nRead two\n/model auto\nRead three\nRead four");

        Assert.Equal(new[] { "custom", "next", "default", "default" }, recorder.Requests.Select(r => r.ModelOverride));
        var saved = await sessions.GetAsync(recorder.Requests[0].ConversationId);
        Assert.Equal("default", saved!.Selection!.Model);
        Assert.True(saved.Selection.UserSelected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("api")]
    public async Task Initial_model_override_is_saved_with_the_starting_lane(string? initialLane)
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-model-start");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var recorder = new Recorder();
        var runner = Runner(recorder, paths, sessions);
        runner.ModelOverride = "custom";
        await RunReplAsync(recorder, runner, scratch.Path, "Read one", initialLane);

        var request = Assert.Single(recorder.Requests);
        Assert.Equal("custom", request.ModelOverride);
        Assert.Equal("custom", (await sessions.GetAsync(request.ConversationId))!.Selection!.Model);
    }

    [Fact]
    public async Task Model_auto_uses_the_resumed_route_instead_of_the_stale_console_default()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-model-resume");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var session = await sessions.CreateAsync(scratch.Path);
        await sessions.SetModelAsync(session.Id, "other", "saved-custom");
        var recorder = new Recorder();
        await RunReplAsync(recorder, Runner(recorder, paths, sessions), scratch.Path,
            "/model auto\nRead one", conversation: session.Id);

        var request = Assert.Single(recorder.Requests);
        Assert.Equal("other", request.LaneName);
        Assert.Equal("other-default", request.ModelOverride);
        Assert.Equal("other-default", (await sessions.GetAsync(session.Id))!.Selection!.Model);
    }

    [Fact]
    public async Task Later_saved_choice_wins_over_the_consumed_console_override()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-model-newer-choice");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var recorder = new Recorder
        {
            BeforeReply = async request =>
            {
                var otherWriter = new WorkspaceSessionCatalog(paths);
                await otherWriter.RenameAsync(request.ConversationId, "Keep this title");
                await otherWriter.SetTemporaryAsync(request.ConversationId, true);
                await otherWriter.SetModelAsync(request.ConversationId, "other", "newer-choice");
            },
        };
        var runner = Runner(recorder, paths, sessions);
        runner.ModelOverride = "custom";
        var output = await RunReplAsync(recorder, runner, scratch.Path, "Read one\n/model\nRead two", "api");

        Assert.Equal(new[] { "custom", "newer-choice" }, recorder.Requests.Select(r => r.ModelOverride));
        Assert.Contains("Current model: newer-choice for lane other", output);
        var saved = await sessions.GetAsync(recorder.Requests[0].ConversationId);
        Assert.Equal("newer-choice", saved!.Selection!.Model);
        Assert.Equal("Keep this title", saved.Title);
        Assert.True(saved.Temporary);
    }

    [Fact]
    public async Task Model_change_is_saved_before_confirmation_without_sending_a_request()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-model-save");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var recorder = new Recorder();
        var output = await RunReplAsync(recorder, Runner(recorder, paths, sessions), scratch.Path, "/model custom");
        Assert.Empty(recorder.Requests);
        var saved = Assert.Single(await sessions.ListAsync(scratch.Path));
        Assert.Equal("custom", saved.Selection!.Model);
        Assert.Contains("Model set to custom", output);
    }

    [Fact]
    public async Task Model_status_reports_the_saved_selection_without_repinning_it()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-model-status-resume");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var session = await sessions.CreateAsync(scratch.Path);
        await sessions.SetModelAsync(session.Id, "other", "saved-custom");
        var before = (await sessions.GetAsync(session.Id))!.Selection;
        var recorder = new Recorder();
        var output = await RunReplAsync(recorder, Runner(recorder, paths, sessions), scratch.Path,
            "/model", conversation: session.Id);

        Assert.Contains("Current model: saved-custom for lane other", output);
        Assert.Equal(before, (await sessions.GetAsync(session.Id))!.Selection);
        Assert.Empty(recorder.Requests);
    }

    [Fact]
    public async Task Model_status_before_a_request_does_not_create_a_session()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-model-status-new");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var recorder = new Recorder();
        var output = await RunReplAsync(recorder, Runner(recorder, paths, sessions), scratch.Path, "/model");

        Assert.Contains("Current model: default for lane api", output);
        Assert.Empty(await sessions.ListAsync(scratch.Path));
        Assert.Empty(recorder.Requests);
    }

    [Fact]
    public async Task Model_status_recovers_a_legacy_jobs_model_without_sending_a_request()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-model-status-legacy");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var session = await sessions.CreateAsync(scratch.Path, laneName: "api", model: "default");
        var index = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(paths.SessionIndexPath))!;
        index["sessions"]!.AsArray().Single()!["selection"] = null;
        await File.WriteAllTextAsync(paths.SessionIndexPath, index.ToJsonString());
        new FileConversationJobStore(paths).Save(session.Id, new() { ActiveLane = "other", ActiveModel = "last-executed" });
        var recorder = new Recorder();
        var output = await RunReplAsync(recorder, Runner(recorder, paths, sessions), scratch.Path,
            $"/resume {session.Id}\n/model");

        Assert.Contains("Current model: last-executed for lane other", output);
        var recovered = (await sessions.GetAsync(session.Id))!.Selection!;
        Assert.False(recovered.UserSelected);
        Assert.True(recovered.InitialAssessmentComplete);
        Assert.Empty(recorder.Requests);
    }

    [Fact]
    public async Task Model_status_reports_a_deleted_session_and_keeps_the_repl_running()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-model-status-deleted");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var session = await sessions.CreateAsync(scratch.Path);
        var recorder = new Recorder
        {
            BeforeReply = request => new WorkspaceSessionCatalog(paths).DeleteAsync(request.ConversationId),
        };
        var output = await RunReplAsync(recorder, Runner(recorder, paths, sessions), scratch.Path,
            "Read one\n/model\n/lanes", conversation: session.Id);

        Assert.Contains("session is unavailable", output);
        Assert.Contains("other-default", output); // The following /lanes command still ran.
        Assert.DoesNotContain("Current model:", output);
        Assert.Null(await sessions.GetAsync(session.Id));
        Assert.Single(recorder.Requests);
    }

    [Fact]
    public async Task Selecting_another_lane_does_not_reuse_the_previous_lanes_model()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-model-other-lane");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var recorder = new Recorder();
        var output = await RunReplAsync(recorder, Runner(recorder, paths, sessions), scratch.Path, "/model custom\n/lane other\n/model\nRead one");
        Assert.Contains("Current model: other-default for lane other", output);
        var request = Assert.Single(recorder.Requests);
        Assert.Equal("other", request.LaneName);
        Assert.Equal("other-default", request.ModelOverride);
    }

    [Fact]
    public async Task Initial_model_only_override_keeps_the_resumed_provider()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-model-start-resume");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var session = await sessions.CreateAsync(scratch.Path);
        await sessions.SetModelAsync(session.Id, "other", "saved-custom");
        var recorder = new Recorder();
        var runner = Runner(recorder, paths, sessions);
        runner.ModelOverride = "new-custom";
        await RunReplAsync(recorder, runner, scratch.Path, "Read one", conversation: session.Id);
        var request = Assert.Single(recorder.Requests);
        Assert.Equal("other", request.LaneName);
        Assert.Equal("new-custom", request.ModelOverride);
    }

    [Fact]
    public async Task Model_command_cannot_recreate_a_deleted_resumed_session()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-model-deleted");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var session = await sessions.CreateAsync(scratch.Path);
        await sessions.DeleteAsync(session.Id);
        var recorder = new Recorder();
        var output = await RunReplAsync(recorder, Runner(recorder, paths, sessions), scratch.Path,
            "/model custom", conversation: session.Id);
        Assert.Null(await sessions.GetAsync(session.Id));
        Assert.DoesNotContain("Model set to", output);
        Assert.Contains("session is unavailable", output);
        Assert.Empty(recorder.Requests);
    }

    [Fact]
    public async Task Legacy_model_command_recovers_the_saved_jobs_provider()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-model-legacy");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var session = await sessions.CreateAsync(scratch.Path, laneName: "api", model: "default");
        // Reproduce the old index shape, whose execution route lives in the saved job.
        var index = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(paths.SessionIndexPath))!;
        var row = index["sessions"]!.AsArray().Single(s => s!["id"]!.GetValue<string>() == session.Id)!;
        row["selection"] = null;
        await File.WriteAllTextAsync(paths.SessionIndexPath, index.ToJsonString());
        new FileConversationJobStore(paths).Save(session.Id, new() { ActiveLane = "other", ActiveModel = "last-executed" });
        var recorder = new Recorder();
        await RunReplAsync(recorder, Runner(recorder, paths, sessions), scratch.Path,
            "/model auto\nRead one", conversation: session.Id);
        var request = Assert.Single(recorder.Requests);
        Assert.Equal("other", request.LaneName);
        Assert.Equal("other-default", request.ModelOverride);
    }

    [Fact]
    public async Task Unavailable_goal_resume_does_not_consume_a_pending_lane_change()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-model-no-goal");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var recorder = new Recorder();
        await RunReplAsync(recorder, Runner(recorder, paths, sessions), scratch.Path,
            "/model custom\n/lane other\n/goal resume\nRead one");
        var request = Assert.Single(recorder.Requests);
        Assert.Equal("other", request.LaneName);
        Assert.Equal("other-default", request.ModelOverride);
    }

    [Fact]
    public async Task One_shot_model_uses_configured_default_or_saved_lane_before_the_first_listed_lane()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-model-one-shot");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var recorder = new Recorder { DefaultLane = "other" };
        var runner = Runner(recorder, paths, sessions);
        runner.ModelOverride = "custom";
        var lane = await runner.ResolveModelLaneAsync(null, null);
        Assert.Equal("other", lane!.Name); // The first listed lane is api.
        await runner.RunAsync("one-shot", "Read one", lane.Name, default, explicitLane: true);
        Assert.Equal("custom", Assert.Single(recorder.Requests).ModelOverride);
        await sessions.SetModelAsync("one-shot", "api", "saved");
        Assert.Equal("api", (await runner.ResolveModelLaneAsync(null, "one-shot"))!.Name);
        Assert.Equal("other", (await runner.ResolveModelLaneAsync("other", "one-shot"))!.Name);
        await sessions.DeleteAsync("one-shot");
        Assert.Null(await runner.ResolveModelLaneAsync(null, "one-shot"));
    }

    private sealed class UnexpectedAcceptance : IContinualObjectiveAcceptanceService
    {
        public Task<ContinualAcceptanceVerdict> EvaluateAsync(ContinualAcceptanceRequest request, CancellationToken ct = default)
            => throw new InvalidOperationException("The blocked goal must never reach acceptance.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_prompt_hook_abort_keeps_the_pending_lane_for_the_next_request(bool goal)
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("code-model-hook-abort");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        var sessions = new WorkspaceSessionCatalog(paths);
        var marker = Path.Combine(scratch.Path, "blocked-once");
        var command = OperatingSystem.IsWindows()
            ? $"if not exist \"{marker}\" (type nul > \"{marker}\" & exit /b 2)"
            : $"if [ ! -f '{marker}' ]; then touch '{marker}'; exit 2; fi";
        var services = new ServiceCollection().AddLogging();
        services.Configure<CodingOptions>(o =>
        {
            o.RepositoryRoot = scratch.Path;
            o.Hooks.UserPromptSubmit.Add(new CodingHookDefinition { Command = command });
        });
        services.AddCodingHooks();
        var recorder = new Recorder();
        var goals = new CodingGoalOrchestrator(recorder, new FileCodingGoalStore(paths), new UnexpectedAcceptance());
        services.AddSingleton(goals);
        using var provider = services.BuildServiceProvider();
        var blocked = goal ? "/goal start Blocked reading request" : "Blocked reading request";
        var output = await RunReplAsync(recorder, Runner(recorder, paths, sessions, provider), scratch.Path,
            "/model custom\n/lane other\n" + blocked + "\nAllowed reading request");
        Assert.True(File.Exists(marker));
        Assert.Contains("UserPromptSubmit hook blocked", output);
        var request = Assert.Single(recorder.Requests);
        Assert.Equal("Allowed reading request", request.UserMessage);
        Assert.Equal("other", request.LaneName);
        Assert.Equal("other-default", request.ModelOverride);
        Assert.Null(await goals.GetAsync(request.ConversationId));
    }
}
