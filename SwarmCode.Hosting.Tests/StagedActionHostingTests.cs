using System.Collections.Concurrent;
using System.Threading.Channels;
using SwarmCode.Hosting.Actions;
using SwarmCore.Coding.Actions;
using SwarmCore.Coding.Agents;
using Xunit;

namespace SwarmCode.Hosting.Tests;

public class StagedActionHostingTests
{
    private sealed class FakeTeamHost : IAgentTeamHost
    {
        private int _next;
        public ConcurrentQueue<(string Id, string Message)> Started { get; } = new();
        public ConcurrentBag<string> Cancelled { get; } = [];
        public ConcurrentDictionary<string, bool> Busy { get; } = new();
        private readonly Channel<string> _startedIds = Channel.CreateUnbounded<string>();

        public Task<string> WaitForStartedIdAsync(TimeSpan timeout)
            => _startedIds.Reader.ReadAsync().AsTask().WaitAsync(timeout);

        public Task<string> CreateConversationAsync(string parentConversationId, string title, string? lane, string? model, CancellationToken ct)
            => Task.FromResult($"agent-{Interlocked.Increment(ref _next)}");

        public async Task<AgentConversation> CreateAgentConversationAsync(AgentConversationRequest request, CancellationToken ct)
        {
            var id = await CreateConversationAsync(request.ParentConversationId, request.Title, request.Lane, request.Model, ct);
            var worktree = request.Isolation == "worktree"
                ? new AgentWorktree
                {
                    Path = "/tmp/wt/" + id,
                    WorkingRoot = "/tmp/wt/" + id,
                    Branch = "swarmcode/" + id,
                    RepositoryRoot = "/tmp/repo",
                    BaseCommit = "abc1234",
                }
                : null;
            return new AgentConversation(id, worktree, request.Lane, request.Model);
        }

        public Task<bool> StartTurnAsync(string conversationId, string message, string? lane, string? model, CancellationToken ct)
        {
            Started.Enqueue((conversationId, message));
            Busy[conversationId] = true;
            _startedIds.Writer.TryWrite(conversationId);
            return Task.FromResult(true);
        }

        public void Cancel(string conversationId) => Cancelled.Add(conversationId);
        public bool IsBusy(string conversationId) => Busy.GetValueOrDefault(conversationId);
        public Task<bool> DeliverAsync(string conversationId, string message, CancellationToken ct) => Task.FromResult(true);
    }

    [Fact]
    public async Task SwarmCodeActionAgentCallback_SpawnsWaitsMapsWorktree_AndCancelsOnAbort()
    {
        var opts = new AgentTeamOptions { Enabled = true, MaxWaitSeconds = 30 };
        await using var team = new AgentTeam(new InMemoryAgentTeamStore(), () => opts);
        var host = new FakeTeamHost();
        team.AttachHost(host);

        var callback = new SwarmCodeActionAgentCallback(() => team);

        // 1. Successful spawn + wait + result/worktree mapping.
        var runTask = callback.RunAgentAsync(new CodingActionAgentRequest(
            Task: "Implement feature X",
            Title: "Feature X",
            Isolation: "worktree",
            SessionId: "session-parent-1"));

        var startedId = await host.WaitForStartedIdAsync(TimeSpan.FromSeconds(5));
        host.Busy[startedId] = false;
        await team.ReportTurnFinishedAsync(startedId, new AgentTurnOutcome(true, false, null, "Implemented X cleanly", 2));

        var result = await runTask;
        Assert.True(result.Succeeded);
        Assert.Equal(startedId, result.AgentId);
        Assert.Equal("idle", result.State);
        Assert.Equal("Implemented X cleanly", result.Output);
        Assert.Equal("swarmcode/" + startedId, result.Branch);
        Assert.Equal("/tmp/wt/" + startedId, result.WorktreePath);
        Assert.Equal(2, result.ToolCalls);

        // 2. Cancellation propagates to team.CancelAsync.
        using var cts = new CancellationTokenSource();
        var cancelRun = callback.RunAgentAsync(new CodingActionAgentRequest(
            Task: "Long task",
            SessionId: "session-parent-1"), cts.Token);

        var secondId = await host.WaitForStartedIdAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelRun);
        Assert.Contains(secondId, host.Cancelled);
    }

    [Fact]
    public async Task SwarmCodeActionAgentCallback_RequiresSessionId()
    {
        var opts = new AgentTeamOptions { Enabled = true };
        await using var team = new AgentTeam(new InMemoryAgentTeamStore(), () => opts);
        var callback = new SwarmCodeActionAgentCallback(() => team);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            callback.RunAgentAsync(new CodingActionAgentRequest("Do work", SessionId: null)));
    }

    [Fact]
    public async Task SwarmCodeActionAgentCallback_CancelsSubAgentWhenWaitTimesOut()
    {
        var opts = new AgentTeamOptions { Enabled = true, MaxWaitSeconds = 30 };
        await using var team = new AgentTeam(new InMemoryAgentTeamStore(), () => opts);
        var host = new FakeTeamHost();
        team.AttachHost(host);

        var callback = new SwarmCodeActionAgentCallback(() => team, TimeSpan.FromMilliseconds(80));
        var runTask = callback.RunAgentAsync(new CodingActionAgentRequest(
            Task: "Never finishes in time",
            SessionId: "session-parent-timeout"));

        var agentId = await host.WaitForStartedIdAsync(TimeSpan.FromSeconds(5));
        var result = await runTask;

        Assert.False(result.Succeeded);
        Assert.Contains("timed out", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(agentId, host.Cancelled);
    }
}
