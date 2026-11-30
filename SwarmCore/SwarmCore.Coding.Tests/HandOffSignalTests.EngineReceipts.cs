using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding.Native;
using SwarmCore.Coding.Routing;
using SwarmCore.Missions;
using SwarmCore.Skills.Models;
using Talavine.TestSupport;

namespace SwarmCore.Coding.Tests;

public sealed partial class HandOffSignalTests
{
    [Fact]
    public async Task Completed_direct_native_command_reaches_verification_without_repeating_the_edit()
    {
        using var repo = TestTempDirectory.Create("native-command-completion");
        var services = new ServiceCollection().AddSingleton<INativeLaneRunner>(new DirectNativeCommand());
        var orchestrator = TestOrchestrator.Create(services, new() { Lanes = [new("native", CodexNativeLaneRunner.ProviderId, "fixture")] },
            new(), out var provider);
        using (provider)
        {
            var events = await Collect(orchestrator, Request("native") with {
                Workspace = new() { RepositoryRoot = repo.Path }, RequireWorkspaceChange = true, SelectionPinned = true,
                CommunicationScope = AgentCommunicationScope.UserRequested("fixture"),
            });
            Assert.Single(events.OfType<ToolCallCompleted>());
            Assert.Equal(CodingAcceptanceStatus.Unverified, Assert.Single(events.OfType<CodingAcceptanceEvaluated>()).Result.Status);
            Assert.Equal(["edited"], File.ReadAllLines(Path.Combine(repo.Path, "change.txt")));
        }
    }

    private sealed class DirectNativeCommand : INativeLaneRunner
    {
        public bool Supports(CodingLane lane) => lane.Provider == CodexNativeLaneRunner.ProviderId;
        public async IAsyncEnumerable<TurnEvent> RunAsync(NativeLaneTurn turn, [EnumeratorCancellation] CancellationToken ct)
        {
            await File.AppendAllLinesAsync(Path.Combine(turn.RepositoryRoot, "change.txt"), ["edited"], ct);
            yield return new ToolCallCompleted("native", "command", CodexNativeLaneRunner.CommandToolName, "exit 0", false, TimeSpan.Zero)
                { SideEffect = ToolSideEffect.Exec };
            yield return new TurnCompleted("native", "Edited the file.", TimeSpan.Zero);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Engine_shell_receipt_carries_observed_edits_through_an_outage(bool write, bool scheduled)
    {
        using var repo = TestTempDirectory.Create("engine-shell-receipt");
        var receipt = await RunShell(repo.Path, write ? "echo saved>>change.txt" : "echo inspected", deny: false, scheduled);
        Assert.True(receipt.WasDispatched, receipt.Result);
        Assert.False(receipt.IsError, receipt.Result);
        Assert.Equal(write, receipt.WorkspaceChangeObserved);
        var h = Build([
            _ => [receipt, new TurnErrored("t1", "HTTP 503 Service Unavailable")],
            _ => [new TurnCompleted("t2", "Checked the file.", TimeSpan.Zero)],
            _ => [new TurnCompleted("t3", "No changes.", TimeSpan.Zero)],
        ], lanes => lanes.MaxLanesPerRequest = 2);
        var events = await Collect(h.Orchestrator, Request() with {
            Workspace = new() { RepositoryRoot = repo.Path }, RequireWorkspaceChange = true,
        });
        Assert.Equal(write ? 2 : 3, h.Seen.Count);
        Assert.Equal(write, events.Any(e => e is CodingAcceptanceEvaluated));
        Assert.Equal(write, File.Exists(Path.Combine(repo.Path, "change.txt")));
        if (write) Assert.Equal(["saved"], File.ReadAllLines(Path.Combine(repo.Path, "change.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Denied_api_shell_and_a_prose_explanation_preserve_the_denial(bool scheduled)
    {
        using var repo = TestTempDirectory.Create("engine-shell-denied");
        var receipt = await RunShell(repo.Path, "echo unexpected>>change.txt", deny: true, scheduled);
        Assert.True(receipt.PermissionDeniedByUser);
        Assert.False(receipt.WasDispatched);
        Assert.False(receipt.WorkspaceChangeObserved);
        var h = Build([_ => [receipt, new TurnCompleted("t1", "I won't edit this file because you denied the tool request.", TimeSpan.Zero)]]);
        var events = await Collect(h.Orchestrator, Request() with {
            Workspace = new() { RepositoryRoot = repo.Path }, RequireWorkspaceChange = true,
        });
        Assert.Single(h.Seen);
        Assert.Empty(h.Rewriter.Calls);
        Assert.Empty(events.OfType<CodingLaneHandOff>());
        Assert.False(Assert.Single(events.OfType<CodingLanesExhausted>()).ReassessModel);
        Assert.False(File.Exists(Path.Combine(repo.Path, "change.txt")));
    }

    [Theory]
    [InlineData(LlmFailureCategory.RateLimit, "HTTP 429", "429")]
    [InlineData(LlmFailureCategory.ContentPolicy, "Provider stopped the request.", "stopped without completing")]
    public async Task Typed_provider_failure_after_denial_retains_the_separate_route_diagnostic(
        LlmFailureCategory category, string error, string expected)
    {
        var h = Build([_ => [
            new ToolCallCompleted("t1", "shell", "shell.exec", "Permission denied.", true, TimeSpan.Zero)
                { PermissionDeniedByUser = true, WasDispatched = false },
            new TurnErrored("t1", error) { FailureCategory = category },
        ]]);
        var events = await Collect(h.Orchestrator, Request());
        var stopped = Assert.Single(events.OfType<CodingLanesExhausted>());
        Assert.Contains(expected, stopped.Reason);
        Assert.False(stopped.ReassessModel);
        Assert.Single(h.Seen);
    }

    [Fact]
    public async Task Workspace_observation_failure_keeps_the_successful_shell_receipt()
    {
        using var repo = TestTempDirectory.Create("shell-observation-failure");
        var receipt = await RunShell(repo.Path, "echo saved>>change.txt", deny: false, scheduled: false, new BrokenObserver());
        Assert.True(receipt.WasDispatched);
        Assert.False(receipt.IsError, receipt.Result);
        Assert.False(receipt.WorkspaceChangeObserved);
        Assert.Equal(["saved"], File.ReadAllLines(Path.Combine(repo.Path, "change.txt")));
    }

    private sealed class BrokenObserver : IToolWorkspaceObserver, IToolWorkspaceObservation
    {
        public Task<IToolWorkspaceObservation?> BeginAsync(string? workspaceRoot, string toolId, ToolSideEffect effect, CancellationToken ct)
            => Task.FromResult<IToolWorkspaceObservation?>(this);
        public Task<bool> HasChangedAsync(CancellationToken ct) => throw new IOException("After-state unavailable");
        public void Dispose() { }
    }

    private static async Task<ToolCallCompleted> RunShell(string root, string command, bool deny, bool scheduled, IToolWorkspaceObserver? observer = null)
    {
        var services = new ServiceCollection();
        services.AddSwarmCoreCodingHarness();
        using var provider = services.BuildServiceProvider();
        var shell = new ShellExecTool(new SandboxPathResolver(Options.Create(new SandboxOptions { Root = root })), provider).Descriptor;
        var router = DispatchProxy.Create<ILlmRouter, ShellRouter>();
        ((ShellRouter)(object)router).Command = command;
        using var journal = TestTempDirectory.Create("engine-shell-journal");
        var scheduler = scheduled ? new FileToolSchedulerFactory(_ => journal.Path, new FixtureProtector()) : null;
        var engine = new ToolUseAgentEngine(router, NullLogger<ToolUseAgentEngine>.Instance,
            permissions: new DenyTool(), workspaceObserver: observer ?? provider.GetRequiredService<IToolWorkspaceObserver>(), schedulerFactory: scheduler);
        var profile = new AgentProfileSnapshot { Id = Guid.NewGuid(), Name = "fixture", SystemPrompt = "Use the supplied tool.", EnabledToolIds = [shell.ToolId] };
        var session = new AgentSession {
            ConversationId = "shell-fixture", TurnId = Guid.NewGuid().ToString("N"), Profile = profile, Transcript = [], Tools = [shell],
            UserRequestAuthorized = !deny, TurnContext = new("shell-fixture", Guid.NewGuid(), profile.Id) { WorkspaceRoot = root },
        };
        var events = new List<TurnEvent>();
        var mapper = new TurnEventMapper();
        var context = new TurnMappingContext(session.TurnId, profile.Id, profile.Name, DateTime.UtcNow);
        await foreach (var item in engine.RunAsync(session, "Check the workspace."))
            events.AddRange(mapper.Map(item, context));
        return Assert.Single(events.OfType<ToolCallCompleted>());
    }

    private sealed class FixtureProtector : IToolJournalProtector
    {
        public string Protect(string value) => value;
        public string Unprotect(string value) => value;
    }

    private sealed class DenyTool : IPermissionBroker
    {
        public Task<PermissionConsentResult> RequestAsync(PermissionConsentRequest request, CancellationToken ct)
            => Task.FromResult(new PermissionConsentResult { Approved = false, Scope = PermissionGrantScope.Once });
        public IDisposable Subscribe(Action<PendingPermissionRequest> onRequest) => throw new NotSupportedException();
        public void Respond(string requestId, bool approved, PermissionGrantScope scope) => throw new NotSupportedException();
    }

    public class ShellRouter : DispatchProxy
    {
        public string Command { get; set; } = "";
        private int calls;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => method?.Name == nameof(ILlmRouter.StreamChatWithToolsAsync) ? Stream() : throw new NotSupportedException(method?.Name);
        private async IAsyncEnumerable<ToolUseStreamEvent> Stream()
        {
            await Task.Yield();
            ToolUsePart[] tools = calls++ == 0 ? [new("shell", "shell.exec", new JsonObject { ["command"] = Command })] : [];
            foreach (var tool in tools)
            {
                yield return new ToolUseStartedEvent(tool.Id, tool.Name);
                yield return new ToolUseFinishedEvent(tool);
            }
            yield return new MessageStoppedEvent(new() {
                Provider = "fixture", Model = "fixture", ToolCalls = tools,
                StopReason = tools.Length > 0 ? ChatStopReason.ToolUse : ChatStopReason.EndTurn,
                Text = tools.Length > 0 ? null : "Checked.",
            });
        }
    }
}
