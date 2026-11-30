using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SwarmCode.Hosting.Projects;
using SwarmCore.Abstractions.Computer;
using SwarmCore.Coding.Native;
using SwarmCore.Coding.Projects;

namespace SwarmCode.Hosting.Tests;

public sealed partial class MyAppsTests
{
    private sealed class LostInputAcknowledgement : ITaskPreviewBrowser, ITaskPreviewInputBrowser
    {
        public int Posts;
        public volatile bool Available = true;
        public Task<string> OpenAsync(Uri url, CancellationToken ct) => Task.FromResult(Guid.NewGuid().ToString("N"));
        public Task CheckAsync(TaskPreviewRun run, CancellationToken ct) => Available ? Task.CompletedTask
            : throw new InvalidOperationException("The preview target closed.");
        public Task CheckObservationAsync(TaskPreviewFrame frame, CancellationToken ct) => throw new NotSupportedException();
        public Task<TaskPreviewFrame> CaptureAsync(TaskPreviewRun run, TaskPreviewViewport vp, TaskPreviewPoint? point,
            TaskPreviewFrame? previous, CancellationToken ct) => throw new NotSupportedException();
        public async Task<ComputerObservation> ObserveInputAsync(TaskPreviewRun run, TaskPreviewViewport vp, Func<CancellationToken, Task> authorize, CancellationToken ct)
        {
            await authorize(ct);
            return new("session", run.TargetId, Guid.NewGuid().ToString("N"), run.Origin, DateTimeOffset.UtcNow, 390, 844, 1);
        }
        public async Task<ComputerActionResult> ActInputAsync(TaskPreviewRun run, ComputerActionBatch batch,
            Func<CancellationToken, Task> authorize, Action<ComputerAction> beforeInput, CancellationToken ct)
        {
            await authorize(ct); beforeInput(batch.Actions[0]); Posts++;
            throw new IOException("The transport closed after posting.");
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Preview_control_preserves_unknown_dispatch_and_refuses_its_original_observation_after_handoff()
    {
        var app = App();
        var port = Port();
        var url = new Uri($"http://127.0.0.1:{port}/");
        Manifest(app, Worker("http", port.ToString(), "0") with { Url = url.AbsoluteUri });
        var sessions = new WorkspaceSessionCatalog(Paths);
        var task = await sessions.CreateAsync(app.Root);
        var browsers = new List<LostInputAcknowledgement>();
        await using var service = new TaskPreviewService(sessions, Paths, () => true,
            async (project, plan, authorize, ct) =>
            {
                await authorize(ct);
                var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return new(Guid.NewGuid(), url, 1, DateTime.UnixEpoch, 1, DateTime.UnixEpoch, () => { },
                    () => { exited.TrySetResult(); return Task.CompletedTask; }, exited.Task);
            }, () => { var browser = new LostInputAcknowledgement(); browsers.Add(browser); return browser; });
        var reviewed = await service.ReviewAsync(task.Id, app.Root, default);
        var run = await service.OpenAsync(reviewed, _ => Task.CompletedTask, default);
        var agent = (ITaskPreviewAgent)service;
        var held = await agent.ObserveAsync(task.Id, app.Root, null, default);
        var action = new TaskPreviewAgentAction(run.RunId, held.Epoch, held.Observation.ObservationId, [new("click") { X = 10, Y = 10 }]);
        var neighbor = await sessions.CreateAsync(app.Root);
        var otherPlan = await service.ReviewAsync(neighbor.Id, app.Root, default);
        var otherRun = await service.OpenAsync(otherPlan, _ => Task.CompletedTask, default);
        Assert.NotEqual(run.RunId, otherRun.RunId);
        Assert.NotEqual(run.TargetId, otherRun.TargetId);
        var wrongTask = await agent.ActAsync(neighbor.Id, app.Root, action, default);
        Assert.False(wrongTask.Succeeded);
        Assert.True(wrongTask.NoPhysicalAction);
        var wrongRoot = Directory.CreateDirectory(Path.Combine(Tmp, "another-checkout")).FullName;
        await Assert.ThrowsAsync<SwarmCore.Agent.Catalog.ToolCallNotDispatchedException>(() => agent.ActAsync(task.Id, wrongRoot, action, default));
        var uncertain = await agent.ActAsync(task.Id, app.Root, action, default);
        Assert.True(uncertain.OutcomeUncertain);
        Assert.False(uncertain.NoPhysicalAction);
        var repeated = await agent.ActAsync(task.Id, app.Root, action, default);
        Assert.True(repeated.NoPhysicalAction);
        var person = await service.TakeAsync(run, held.Epoch, default);
        Assert.True(person.LastAction?.OutcomeUncertain);
        var returned = await service.ReturnAsync(run, person.Epoch, default);
        var oldFrame = await agent.ActAsync(task.Id, app.Root, action with { Epoch = returned.Epoch }, default);
        Assert.True(oldFrame.NoPhysicalAction);
        Assert.Equal([1, 0], browsers.Select(browser => browser.Posts).ToArray());
        await service.TakeAsync(run, returned.Epoch, default);
        var waiting = agent.ObserveAsync(task.Id, app.Root, null, default);
        browsers[0].Available = false;
        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(otherRun, await service.CurrentAsync(otherPlan.Binding, default));
    }

    [InstalledPreviewChromeFact]
    public async Task Preview_control_drains_a_posted_agent_click_then_returns_the_same_target_to_its_authenticated_turn()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        var app = App();
        var sessions = new WorkspaceSessionCatalog(Paths);
        var task = await sessions.CreateAsync(app.Root);
        var other = await sessions.CreateAsync(app.Root);
        using var receiver = new HttpListener();
        var endpoint = $"http://127.0.0.1:{Port()}/";
        receiver.Prefixes.Add(endpoint);
        receiver.Start();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visits = new ConcurrentQueue<string>();
        using var shutdown = new CancellationTokenSource();
        var serve = Task.Run(async () =>
        {
            try
            {
                while (receiver.IsListening)
                {
                    var hit = await receiver.GetContextAsync().WaitAsync(ct);
                    var path = hit.Request.Url!.AbsolutePath;
                    if (hit.Request.HttpMethod == "GET" && path == "/v1/models")
                    {
                        hit.Response.StatusCode = 404;
                        hit.Response.Close();
                        continue;
                    }
                    visits.Enqueue(path);
                    if (path == "/held") { entered.TrySetResult(); await resume.Task.WaitAsync(ct); }
                    hit.Response.Headers["Access-Control-Allow-Origin"] = "*";
                    hit.Response.ContentLength64 = 0;
                    hit.Response.Close();
                }
            }
            catch (Exception ex) when (shutdown.IsCancellationRequested && (ex is HttpListenerException or ObjectDisposedException)
                || ex is OperationCanceledException && ct.IsCancellationRequested) { }
        });
        File.WriteAllText(Path.Combine(app.Root, "page.html"), $$"""
            <style>*{margin:0}button{position:fixed;top:0;width:90px;height:50px}</style>
            <script>function hit(path){const x=new XMLHttpRequest();x.open('GET','{{endpoint}}'+path,false);x.send()}</script>
            <button style="left:0" onclick="hit('held')">Agent</button><button style="left:100px" onclick="hit('human')">Human</button>
            <button style="left:200px" onclick="hit('resumed')">Continue</button>
            """);
        var port = Port();
        Manifest(app, Worker("http", port.ToString(), "0", "page.html") with { Url = $"http://127.0.0.1:{port}/" });
        await using var runtime = Runtime();
        await using var preview = new TaskPreviewService(runtime, sessions, Paths, () => true);
        var plan = await preview.ReviewAsync(task.Id, app.Root, ct);
        var run = await preview.OpenAsync(plan, _ => Task.CompletedTask, ct);
        async Task<BridgedWorkspace> Workspace() => await BridgedWorkspace.StartAsync(Paths, app.Root,
            new Dictionary<string,string?> { ["Coding:Permissions:Allow:0"] = "preview.act" },
            services => services.AddSingleton<ITaskPreviewAgent>(preview));
        static ComputerAction Click(int x) => new("click") { X = x, Y = 20 };
        async Task<TaskPreviewAgentObservation> Observe(HostToolBridgeProxy bridge)
        {
            var reply = await bridge.CallAsync("preview_observe", BridgedWorkspace.Args(new { }), ct);
            Assert.False(reply.IsError, reply.Text);
            Assert.Single(reply.Images);
            return JsonSerializer.Deserialize<TaskPreviewAgentObservation>(reply.Text, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        }
        try
        {
            long returnedEpoch;
            await using (var firstWorkspace = await Workspace())
            {
                var bridge = firstWorkspace.Turn(task.Id);
                var names = await bridge.ListAsync(ct);
                Assert.Contains(names, x => x.Name == "preview_act");
                var obs = await Observe(bridge);
                Assert.Equal(run.RunId, obs.RunId);
                var args = new TaskPreviewAgentAction(run.RunId, obs.Epoch, obs.Observation.ObservationId, [Click(20), Click(220)]);
                var stranger = await firstWorkspace.Turn(other.Id).CallAsync("preview_act", BridgedWorkspace.Args(args), ct);
                Assert.True(stranger.IsError);
                Assert.False(stranger.WasDispatched);
                var sending = bridge.CallAsync("preview_act", BridgedWorkspace.Args(args), ct);
                await entered.Task.WaitAsync(ct);
                var handoff = preview.TakeAsync(run, obs.Epoch, ct);
                Assert.False(handoff.IsCompleted);
                var pending = await preview.StateAsync(run, ct);
                Assert.Equal(TaskPreviewOwner.TakingControl, pending.Owner);
                Assert.True(pending.ActionInFlight);
                var premature = await preview.ActHumanAsync(run, pending.Epoch, obs.Observation.ObservationId, [Click(120)], ct);
                Assert.True(premature.NoPhysicalAction);
                resume.TrySetResult();
                var stopped = await sending;
                Assert.True(stopped.IsError, stopped.Text);
                Assert.True(stopped.WasDispatched);
                var person = await handoff;
                Assert.Equal(TaskPreviewOwner.Human, person.Owner);
                Assert.Equal(1, person.LastAction?.CompletedActions);
                Assert.False(person.LastAction?.OutcomeUncertain);
                var waiting = Observe(bridge);
                Assert.False(waiting.IsCompleted);
                var frame = await preview.ObserveHumanAsync(run, person.Epoch, TaskPreviewViewport.Mobile, ct);
                var clicked = await preview.ActHumanAsync(run, person.Epoch, frame.ObservationId, [Click(120)], ct);
                Assert.True(clicked.Succeeded, clicked.Error);
                await preview.ReturnAsync(run, person.Epoch, ct);
                var next = await waiting;
                Assert.Equal(run.RunId, next.RunId);
                Assert.NotEqual(obs.Epoch, next.Epoch);
                var stale = await bridge.CallAsync("preview_act", BridgedWorkspace.Args(args), ct);
                Assert.True(stale.IsError);
                Assert.False(stale.WasDispatched);
                var action = await bridge.CallAsync("preview_act", BridgedWorkspace.Args(
                    new TaskPreviewAgentAction(run.RunId, next.Epoch, next.Observation.ObservationId, [Click(220)])), ct);
                Assert.False(action.IsError, action.Text);
                Assert.Equal(["/held", "/human", "/resumed"], visits.ToArray());
                returnedEpoch = next.Epoch;
            }
            await using var newWorkspace = await Workspace();
            var reloaded = await Observe(newWorkspace.Turn(task.Id));
            Assert.Equal((run.RunId, returnedEpoch), (reloaded.RunId, reloaded.Epoch));
            Assert.Equal(run.TargetId, (await preview.StateAsync(run, ct)).Run.TargetId);
            await preview.TakeAsync(run, reloaded.Epoch, ct);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var waitingForStop = ((ITaskPreviewAgent)preview).ObserveAsync(task.Id, app.Root, null, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingForStop);
            var waitingForClose = ((ITaskPreviewAgent)preview).ObserveAsync(task.Id, app.Root, null, ct);
            await preview.StopAsync(run, ct);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => waitingForClose);
            Assert.Equal(["/held", "/human", "/resumed"], visits.ToArray());
        }
        finally { shutdown.Cancel(); resume.TrySetResult(); receiver.Stop(); await serve; }
    }
}
