using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using SwarmCode.Hosting.Agents;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Routing;

namespace SwarmCode.Hosting.Tests;

public sealed class AgentRuntimeRecoveryHostingTests : TempDirTest
{
    private sealed class Script(IServiceProvider services) : ICodingTurnOrchestrator
    {
        private static readonly CodingLane Lane = new("test", "Test", "test");
        public bool AskApproval;
        public int ParentCalls;
        public IReadOnlyList<CodingLane> Lanes => [Lane];
        public CodingLane? ResolveLane(string? name) => Lane;
        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new CodingLaneSelected("t", Lane, 1);
            if (request.UserMessage.Contains("has finished", StringComparison.Ordinal)) Interlocked.Increment(ref ParentCalls);
            else if (AskApproval)
            {
                var broker = (UiPermissionBroker)services.GetRequiredService<IPermissionBroker>();
                await broker.RequestAsync(UiPermissionBrokerTests.Request(request.ConversationId), ct);
            }
            yield return new TurnCompleted("t", "Verified result", TimeSpan.Zero);
        }
    }

    private sealed class RejectOnce(SwarmCodeAgentHost inner) : IAgentTeamHost
    {
        public int Attempts;
        public Task<string> CreateConversationAsync(string parent, string title, string? lane, string? model, CancellationToken ct)
            => inner.CreateConversationAsync(parent, title, lane, model, ct);
        public Task<bool> StartTurnAsync(string id, string text, string? lane, string? model, CancellationToken ct)
            => inner.StartTurnAsync(id, text, lane, model, ct);
        public void Cancel(string id) => inner.Cancel(id);
        public bool IsBusy(string id) => inner.IsBusy(id);
        public AgentRuntimeObservation? ObserveRuntime(string id) => inner.ObserveRuntime(id);
        public AgentReportReadiness ReportReadiness(string id) => inner.ReportReadiness(id);
        public Task<bool> DeliverAsync(string id, string text, CancellationToken ct)
            => Interlocked.Increment(ref Attempts) == 1 ? Task.FromResult(false) : inner.DeliverAsync(id, text, ct);
    }

    [Fact]
    public async Task Real_runner_approval_is_needs_input_and_rejection_recovers_on_background_tick_once()
    {
        Script? script = null;
        await using var workspace = await WorkspaceHost.CreateAsync(new()
        {
            RepositoryRoot = Tmp, DataPaths = Paths,
            ConfigureServices = services =>
            {
                services.AddSingleton<ICodingTurnOrchestrator>(sp => script = new Script(sp) { AskApproval = true });
                services.Configure<AgentTeamOptions>(o => { o.RecoveryIntervalSeconds = 1; o.HandoffRetrySeconds = 1; });
            },
        });
        var services = workspace.Services;
        ((UiPermissionBroker)services.GetRequiredService<IPermissionBroker>()).AutoApprove = false;
        var team = services.GetRequiredService<AgentTeam>();
        var host = services.GetRequiredService<SwarmCodeAgentHost>();
        var wrapper = new RejectOnce(host);
        team.AttachHost(wrapper);
        var parent = await services.GetRequiredService<WorkspaceSessionCatalog>().CreateAsync(Tmp, "Parent", "test");
        var runners = services.GetRequiredService<IConversationRunnerSource>();
        var parentRunner = (await runners.GetRunnerAsync(parent.Id))!;
        host.Observe(parentRunner);
        var child = await team.SpawnAsync(parent.Id, new("Check approval", Lane: "test"));
        await Until(() => team.Get(child.Id)?.RuntimeStatus?.NeedsInputCount == 1);
        Assert.Equal("Needs your input", team.Get(child.Id)!.RuntimeStatus!.Label);
        Assert.Equal(AgentPresence.Present, team.Get(child.Id)!.RuntimeStatus!.Presence);
        var runner = runners.TryGetRunner(child.Id)!;
        var permission = Assert.Single(runner.Entries.OfType<PermissionEntry>());
        runner.Respond(permission.RequestId, true);
        await Until(() => team.Get(child.Id)?.ResultDelivered == true && script!.ParentCalls == 1);
        Assert.Equal(2, wrapper.Attempts);
        Assert.Equal(AgentHandoffState.Accepted, team.Get(child.Id)!.Handoff!.State);
        var savedInput = Assert.Single(services.GetRequiredService<FileTranscriptJournal>().Load(parent.Id).Entries.OfType<UserEntry>());
        Assert.Contains(team.Get(child.Id)!.Handoff!.Id, savedInput.Text);
        Assert.Equal(1, team.Get(child.Id)!.Turns);
        await team.RecoverAsync();
        Assert.Equal(1, script!.ParentCalls);
        await team.FlushAsync();
        Assert.True(Assert.Single(await new JsonFileAgentTeamStore(Paths.AgentsDirectory).LoadAsync(default)).ResultDelivered);
        team.AttachHost(host);
    }

    [Fact]
    public async Task Failed_parent_journal_never_acknowledges_or_executes_the_report()
    {
        Script? script = null;
        await using var workspace = await WorkspaceHost.CreateAsync(new()
        {
            RepositoryRoot = Tmp, DataPaths = Paths,
            ConfigureServices = services => services.AddSingleton<ICodingTurnOrchestrator>(sp => script = new Script(sp)),
        });
        var services = workspace.Services;
        var team = services.GetRequiredService<AgentTeam>();
        var host = services.GetRequiredService<SwarmCodeAgentHost>();
        var parent = await services.GetRequiredService<WorkspaceSessionCatalog>().CreateAsync(Tmp, "Parent", "test");
        var runners = services.GetRequiredService<IConversationRunnerSource>();
        var parentRunner = (await runners.GetRunnerAsync(parent.Id))!;
        host.Observe(parentRunner);
        var journalPath = Path.Combine(Paths.SessionsDirectory, "presentation", parent.Id + ".jsonl");
        if (File.Exists(journalPath)) File.Delete(journalPath);
        Directory.CreateDirectory(journalPath); // a real storage error at the parent's journal, after history load
        var child = await team.SpawnAsync(parent.Id, new("Check output", Lane: "test"));
        await Until(() => team.Get(child.Id)?.Handoff?.State == AgentHandoffState.Uncertain);
        Assert.False(team.Get(child.Id)!.ResultDelivered);
        Assert.Equal(0, script!.ParentCalls);
        await team.RecoverAsync();
        Assert.Equal(1, team.Get(child.Id)!.Handoff!.Attempts);
        Assert.Equal("Verified result", team.Get(child.Id)!.Result);
    }

    [Fact]
    public async Task Host_reports_stopped_parent_as_deferred_and_closed_runner_as_unknown()
    {
        await using var workspace = await WorkspaceHost.CreateAsync(new() { RepositoryRoot = Tmp, DataPaths = Paths });
        var services = workspace.Services;
        var host = services.GetRequiredService<SwarmCodeAgentHost>();
        var session = await services.GetRequiredService<WorkspaceSessionCatalog>().CreateAsync(Tmp, "Parent");
        Assert.Equal(AgentReportReadiness.Deferred, host.ReportReadiness(session.Id));
        Assert.Equal(AgentActivity.Unknown, host.ObserveRuntime(session.Id).Activity);
        var runner = (await services.GetRequiredService<IConversationRunnerSource>().GetRunnerAsync(session.Id))!;
        host.Observe(runner);
        Assert.Equal(AgentReportReadiness.Ready, host.ReportReadiness(session.Id));
        runner.Cancel();
        Assert.Equal(AgentReportReadiness.Deferred, host.ReportReadiness(session.Id));
        Assert.False(await host.DeliverAsync(session.Id, "A saved report", default));
        Assert.False(runner.IsRunning);
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(condition(), "Expected agent state did not arrive.");
    }
}
