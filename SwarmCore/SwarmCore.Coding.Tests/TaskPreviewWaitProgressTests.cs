using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCore.Abstractions.Computer;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding.Projects;

namespace SwarmCore.Coding.Tests;

public sealed class TaskPreviewWaitProgressTests
{
    [Theory]
    [InlineData("return")]
    [InlineData("cancel")]
    [InlineData("stop turn")]
    [InlineData("silent browser")]
    [InlineData("stalled return")]
    public async Task Only_the_human_ownership_wait_renews_the_running_engine_call(string finish)
    {
        var budget = TimeSpan.FromMilliseconds(500);
        var interval = TimeSpan.FromMilliseconds(40);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var turnStop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var preview = new Preview(finish == "silent browser");
        var held = await preview.Control.TransferAsync(TaskPreviewOwner.Agent, preview.Control.State.Epoch, deadline.Token);
        var turns = new AsyncLocalCurrentTurnContextAccessor();
        var progress = new InMemoryAgentToolProgressBroker();
        var reports = new ConcurrentQueue<ToolProgressUpdate>();
        var firstReport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        progress.Updated += update =>
        {
            if (update.Status != "Waiting for you to return preview control.") return;
            reports.Enqueue(update);
            firstReport.TrySetResult();
        };
        var router = DispatchProxy.Create<ILlmRouter, ObserveRouter>();
        var script = (ObserveRouter)(object)router;
        var engine = new ToolUseAgentEngine(router, NullLogger<ToolUseAgentEngine>.Instance, turnContext: turns, toolProgress: progress);
        // Accelerate the engine's existing internal watchdog test setting.
        typeof(ToolUseAgentEngine).GetProperty("ToolSilenceBudget", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(engine, budget);
        var tools = TaskPreviewTools.Create(preview, turns, progress, interval);
        var profile = new AgentProfileSnapshot { Id = Guid.NewGuid(), Name = "preview", SystemPrompt = "Observe the preview.", EnabledToolIds = ["preview.observe"] };
        var session = new AgentSession
        {
            ConversationId = "task", Profile = profile, Transcript = [], Tools = tools, UserRequestAuthorized = true,
            TurnContext = new("task", Guid.NewGuid(), profile.Id) { WorkspaceRoot = "root" }
        };
        async Task<List<AgentChatEvent>> RunAsync()
        {
            var events = new List<AgentChatEvent>();
            await foreach (var item in engine.RunAsync(session, "Observe my preview.", turnStop.Token))
                events.Add(item);
            return events;
        }

        var run = RunAsync();
        TaskPreviewInputOwnership.Lease? heldInput = null;
        Task<TaskPreviewControlState>? returning = null;
        try
        {
            await firstReport.Task.WaitAsync(deadline.Token);
            await Task.Delay(budget * 2, deadline.Token);
            Assert.False(run.IsCompleted);
            Assert.Equal(1, script.Rounds);
            Assert.Equal(1, preview.Calls);
            Assert.False(preview.InBrowser.Task.IsCompleted);
            Assert.True(reports.Count >= 3);
            Assert.All(reports, u => { Assert.Equal("observe-call", u.ToolCallId); Assert.Equal("preview.observe", u.ToolName); });

            if (finish == "stop turn")
                turnStop.Cancel();
            else if (finish == "cancel")
                Assert.True(progress.Cancel("observe-call"));
            else if (finish == "stalled return")
            {
                heldInput = preview.Control.Begin(TaskPreviewOwner.Human, held.Epoch);
                returning = preview.Control.TransferAsync(TaskPreviewOwner.Human, held.Epoch, deadline.Token);
                Assert.Equal(TaskPreviewOwner.Returning, preview.Control.State.Owner);
            }
            else
            {
                await preview.Control.TransferAsync(TaskPreviewOwner.Human, held.Epoch, deadline.Token);
                await preview.InBrowser.Task.WaitAsync(deadline.Token);
            }
            var count = reports.Count;
            if (finish == "stop turn")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(deadline.Token));
                await Task.Delay(interval * 3, deadline.Token);
                Assert.Equal(count, reports.Count);
                Assert.Equal(1, script.Rounds);
                Assert.False(preview.InBrowser.Task.IsCompleted);
                return;
            }
            var events = await run.WaitAsync(deadline.Token);
            await Task.Delay(interval * 3, deadline.Token);
            Assert.Equal(count, reports.Count);
            Assert.Equal(1, preview.Calls);
            if (finish is "silent browser" or "stalled return")
            {
                Assert.Equal(1, script.Rounds);
                Assert.Equal(finish == "silent browser", preview.InBrowser.Task.IsCompleted);
                Assert.Contains("produced no liveness progress", Assert.Single(events.OfType<ErroredEvent>()).Message);
                return;
            }
            Assert.Equal(2, script.Rounds);
            var completed = Assert.Single(events.OfType<ToolCallCompletedEvent>());
            if (finish == "return")
            {
                Assert.False(completed.IsError, completed.Result);
                Assert.Contains(preview.Control.State.Run.RunId.ToString(), completed.Result);
                Assert.Equal(preview.Control.State.Epoch, preview.GrantedEpoch);
            }
            else
            {
                Assert.True(completed.IsError);
                Assert.True(progress.WasCancelledByUser("observe-call"));
                Assert.False(preview.InBrowser.Task.IsCompleted);
            }
        }
        finally
        {
            heldInput?.Dispose();
            if (returning != null) await returning;
            deadline.Cancel();
            try { await run; } catch (OperationCanceledException) { }
        }
    }

    private sealed class Preview(bool hangBrowser) : ITaskPreviewAgent
    {
        public TaskPreviewInputOwnership Control { get; } = new(new(new("profile", "task", "binding", "root", "physical"),
            Guid.NewGuid(), 1, DateTime.UnixEpoch, "http://127.0.0.1", "target"));
        public TaskCompletionSource InBrowser { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public long GrantedEpoch;
        public async Task<TaskPreviewAgentObservation> ObserveAsync(string conversationId, string workingRoot, TaskPreviewViewport? viewport, CancellationToken ct, TaskPreviewWaitProgress? waitProgress = null)
        {
            Assert.Equal("task", conversationId);
            Assert.Equal("root", workingRoot);
            Interlocked.Increment(ref Calls);
            GrantedEpoch = await Control.WaitForAgentAsync(ct, waitProgress);
            InBrowser.SetResult();
            if (hangBrowser) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            var run = Control.State.Run;
            return new(run.RunId, GrantedEpoch, new("session", "target", "fresh", run.Origin, DateTimeOffset.UtcNow, 100, 100, 1));
        }
        public Task<ComputerActionResult> ActAsync(string conversationId, string workingRoot, TaskPreviewAgentAction action, CancellationToken ct)
            => throw new NotSupportedException();
    }

    public class ObserveRouter : DispatchProxy
    {
        public int Rounds;
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method?.Name == nameof(ILlmRouter.StreamChatWithToolsAsync) ? Stream() : throw new NotSupportedException(method?.Name);
        private async IAsyncEnumerable<ToolUseStreamEvent> Stream()
        {
            await Task.Yield();
            ToolUsePart[] calls = Interlocked.Increment(ref Rounds) == 1 ? [new("observe-call", "preview.observe", new JsonObject())] : [];
            foreach (var call in calls)
            {
                yield return new ToolUseStartedEvent(call.Id, call.Name);
                yield return new ToolUseFinishedEvent(call);
            }
            yield return new MessageStoppedEvent(new() {
                Provider = "fixture", Model = "fixture", ToolCalls = calls,
                StopReason = calls.Length > 0 ? ChatStopReason.ToolUse : ChatStopReason.EndTurn,
                Text = calls.Length > 0 ? null : "Finished."
            });
        }
    }
}
