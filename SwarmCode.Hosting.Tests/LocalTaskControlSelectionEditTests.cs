using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.TaskControl;

namespace SwarmCode.Hosting.Tests;

public sealed partial class LocalTaskControlTests
{
    public class EditTransport : DispatchProxy
    {
        public Func<ChatToolUseRequest,CancellationToken,Task<ChatToolUseResponse>> Reply = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name == nameof(ILlmRouter.ChatWithToolsAsync)
            ? Reply((ChatToolUseRequest)args![1]!, (CancellationToken)args[2]!) : throw new NotSupportedException(method?.Name);
    }

    private static (TaskEditorContextRef Selection, string Client) StageEdit(ConversationRunner.OwnedTaskControl control, string path, string selected)
    {
        File.WriteAllText(Path.Combine(path, "edit.cs"), "original saved contents");
        var selections = control.EditorSelections;
        var client = selections.Open().ContextClientId;
        selections.Begin(client, 1);
        var staged = selections.Stage(client, 1, new IdeDocumentContext("edit.cs", "csharp", Guid.NewGuid().ToString("D"), 3, new string('a',64),
            true, 1, 1, 1, 1 + selected.Length, selected));
        return (new(staged.Token, staged.DocumentId, staged.DocumentVersion, staged.ContentSha256), client);
    }

    [Theory]
    [InlineData("ready", "Ready", 1)]
    [InlineData("fenced-refusal", "Held", 1)]
    [InlineData("quoted-refusal", "Held", 1)]
    [InlineData("token-limit", "Held", 1)]
    [InlineData("estimated-limit", "Held", 1)]
    [InlineData("refusal", "Ready", 2)]
    [InlineData("refusal-literal", "Ready", 1)]
    [InlineData("prose-refusal", "Ready", 2)]
    [InlineData("second-declines", "Held", 2)]
    [InlineData("tool", "Held", 1)]
    [InlineData("malformed", "Held", 1)]
    [InlineData("local", "Held", 0)]
    [InlineData("foreign", "Held", 1)]
    [InlineData("secret", "Held", 0)]
    public async Task Selection_edit_is_an_inert_owner_run_with_one_configured_refusal_fallback(string scenario, string expected, int count)
    {
        var calls = new List<ChatToolUseRequest>();
        var model = DispatchProxy.Create<ILlmRouter,EditTransport>();
        ((EditTransport)(object)model).Reply = (request, _) =>
        {
            calls.Add(request);
            var first = calls.Count == 1;
            var text = scenario == "malformed" ? """{"replacement":"x","path":"outside"}""" : """{"replacement":""}""";
            if (scenario == "refusal-literal") text = """{"replacement":"I cannot help with that."}""";
            if (scenario == "prose-refusal" && first) text = "I cannot help with that.";
            if (scenario == "fenced-refusal") text = "```json\n{\"replacement\":\"I cannot help with that.\"}\n```";
            if (scenario == "quoted-refusal") text = "\"I cannot help with that.\"";
            var refused = scenario == "second-declines" || (scenario is "refusal" or "token-limit" or "estimated-limit") && first;
            return Task.FromResult(new ChatToolUseResponse { Provider = request.Options!.OverrideProvider!, Model = scenario == "foreign" ? "another" : request.Options.OverrideModel!,
                ModelIdentity = new("fixture-snapshot"), StopReason = ChatStopReason.EndTurn, FailureCategory = refused ? LlmFailureCategory.ContentPolicy : null,
                Usage = new(9, 1) { Estimated = scenario == "estimated-limit" }, Text = text, ToolCalls = scenario == "tool" ? [new("call","fs.write_file",new())] : [] });
        };
        var (services, task, _) = await PrepareAsync(s =>
        {
            s.AddSingleton(model).AddSingleton<IOptions<CodingOptions>>(Options.Create(new CodingOptions { RepositoryRoot = Tmp, ExecutionLimits = new() { MaxCumulativeTokens = scenario is "token-limit" or "estimated-limit" ? 10 : 0 } }));
            s.AddSingleton<ICodingLaneSource>(new OptionsCodingLaneSource(Options.Create(new CodingLaneOptions
                { Lanes = [new("synthetic","fixture","exact"), new("ordinary","fixture","ordinary"), new("decline","fixture","fallback") { PreferOnDecline = true }] })));
            s.AddSingleton<ICodingTurnOrchestrator,CodingTurnOrchestrator>();
        });
        await using var host = services;
        var catalog = services.GetRequiredService<WorkspaceSessionCatalog>();
        if (scenario == "local") await catalog.SetLocalInferenceOnlyAsync(task.Id, true, task.DestinationRevision, default);
        await using var runner = new ConversationRunner(services, task.Id, false);
        var control = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        const string marker = "dirty_buffer_only";
        var (selection, _) = StageEdit(control, task.RepositoryRoot, scenario == "secret" ? "api_key=sk-proj-" + new string('x', 60) : marker);
        var command = Command(await control.ReadAsync(0, default),"editorEdit.request",text:"Shorten the expression.") with { EditorContext = selection };
        var acks = await Task.WhenAll(control.ApplyAsync(command,default), control.ApplyAsync(command,default));
        Assert.Equal(acks[0], acks[1]); Assert.Equal("Accepted", acks[0].State);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        TaskEditorEditResult result;
        do { result = await control.ReadEditorEditAsync(acks[0].RunId!, selection, deadline.Token); if (result.State == "Running") await Task.Delay(10, deadline.Token); }
        while (result.State == "Running");
        Assert.Equal(expected, result.State);
        Assert.Equal(count,calls.Count);
        if (scenario is "token-limit" or "estimated-limit")
        {
            Assert.Equal(10, calls.Single().Options!.MaxTokens);
            Assert.Contains("token budget", result.Detail);
        }
        Assert.Equal(count == 2, result.UsedFallback);
        if (expected == "Ready") { Assert.Equal(scenario == "refusal-literal" ? "I cannot help with that." : "", result.Replacement); Assert.Equal("fixture-snapshot", result.Reported?.Model); }
        foreach (var call in calls)
        {
            Assert.True(call.DisableToolCalls && call.RequireInertTextTransport && call.Options!.DisableFallback);
            Assert.Empty(call.Tools);
            var input = Assert.IsType<TextPart>(Assert.Single(Assert.Single(call.Messages).Parts)).Text;
            Assert.Contains(marker,input);
            Assert.DoesNotContain("original saved contents",input);
        }
        Assert.Equal("original saved contents", File.ReadAllText(Path.Combine(task.RepositoryRoot, "edit.cs")));
        Assert.Empty((await control.ReadAsync(0,default)).Entries);
        await runner.DisposeAsync();
        await using var reopened = new ConversationRunner(services,task.Id,false);
        var next = await reopened.AttachLocalControlAsync(task.RepositoryRoot,default);
        Assert.Equal(acks[0], await next.ApplyAsync(command,default));
        Assert.Equal("Expired",(await next.ReadEditorEditAsync(acks[0].RunId!,selection,default)).State);
        Assert.Equal(count,calls.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retiring_a_stage_cancels_an_inflight_edit_and_an_old_operation_cannot_regenerate_it(bool restage)
    {
        var (services,task,worker) = await PrepareAsync();
        await using var host = services;
        await using var runner = new ConversationRunner(services,task.Id,false);
        var control = await runner.AttachLocalControlAsync(task.RepositoryRoot,default);
        var (selection,client) = StageEdit(control,task.RepositoryRoot,"selected");
        var command = Command(await control.ReadAsync(0,default),"editorEdit.request",text:"Edit.") with { EditorContext = selection };
        var receipt = await control.ApplyAsync(command,default);
        await worker.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (restage) control.EditorSelections.Begin(client,2);
        else control.EditorSelections.Invalidate(client,2);
        Assert.Equal("Expired",(await control.ReadEditorEditAsync(receipt.RunId!,selection,default)).State);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while ((await control.ReadAsync(0,deadline.Token)).RunId is not null) await Task.Delay(10,deadline.Token);
        Assert.Equal(receipt, await control.ApplyAsync(command,default));
        Assert.Equal(1,worker.Runs);
    }

    private sealed class ObservedEdit : ICodingTurnOrchestrator
    {
        public readonly TaskCompletionSource AllowSelection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource AllowReport = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource AllowCleanup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<CodingLane> Lanes => [new("chat","fixture","ordinary"),new("editor","fixture","edit-model")];
        public CodingLane? ResolveLane(string? name) => Lanes.FirstOrDefault(l => l.Name == name);
        public async IAsyncEnumerable<SwarmCore.Agent.Runtime.TurnEvent> RunAsync(CodingTurnRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            if (request.SelectionEdit is null)
            {
                yield return new CodingLaneSelected("prior",Lanes[0],1);
                yield return new SwarmCore.Agent.Runtime.TurnStarted("prior",Guid.Empty,"fixture");
                yield return new SwarmCore.Agent.Runtime.TurnUsageReported("prior","fixture","prior-snapshot",5,2);
                yield return new SwarmCore.Agent.Runtime.TurnCompleted("prior","Done.",TimeSpan.Zero);
                yield break;
            }
            await AllowSelection.Task.WaitAsync(ct);
            yield return new CodingLaneSelected("editing",Lanes[1],1);
            await AllowReport.Task.WaitAsync(ct);
            yield return new SwarmCore.Agent.Runtime.TurnUsageReported("editing","fixture","edit-snapshot",3,2);
            try { await Task.Delay(Timeout.Infinite,ct); }
            finally { await AllowCleanup.Task; }
        }
    }

    [Fact]
    public async Task Desktop_observes_edit_admission_route_report_stop_and_restoration_without_polling()
    {
        var script = new ObservedEdit();
        var (services,task,_) = await PrepareAsync(s => s.AddSingleton<ICodingTurnOrchestrator>(script));
        await using var host = services;
        await using var runner = new ConversationRunner(services,task.Id,false);
        var endpoint = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.TurnFinished += _ => complete.TrySetResult();
        await endpoint.ApplyAsync(Command(await endpoint.ReadAsync(0,ct),"send",text:"First chat."),ct);
        await complete.Task.WaitAsync(ct);
        var before = runner.ReadRouteStatus("synthetic","exact",true);
        Assert.Equal("ordinary",before.SelectedRoute?.Model);
        Assert.Equal("prior-snapshot",before.ReportedRoute?.Model);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Changed += () =>
        {
            var route = runner.ReadRouteStatus("synthetic","exact",true);
            if (runner.JobState == "Stopping" && runner.IsRunning) stopping.TrySetResult();
            if (!runner.IsRunning && stopping.Task.IsCompleted && route.ReportedRoute == before.ReportedRoute) finished.TrySetResult();
            if (runner.JobState != "Editing selection" || !route.IsRunning) return;
            if (route.SelectedRoute is null && route.ReportedRoute is null && runner.ActiveModel is null) admitted.TrySetResult();
            if (route.SelectedRoute?.Model == "edit-model" && route.ReportedRoute is null && runner.ActiveLane == "editor") selected.TrySetResult();
            if (route.ReportedRoute?.Model == "edit-snapshot" && runner.ReportedTokens == 5) reported.TrySetResult();
        };
        var (stage,_) = StageEdit(endpoint,task.RepositoryRoot,"source");
        try
        {
            await endpoint.ApplyAsync(Command(await endpoint.ReadAsync(0,ct),"editorEdit.request",text:"Shorten.") with { EditorContext = stage },ct);
            await admitted.Task.WaitAsync(ct);
            script.AllowSelection.TrySetResult();
            await selected.Task.WaitAsync(ct);
            script.AllowReport.TrySetResult();
            await reported.Task.WaitAsync(ct);
            runner.Cancel(); // The desktop's normal Stop button.
            await stopping.Task.WaitAsync(ct);
            script.AllowCleanup.TrySetResult();
            await finished.Task.WaitAsync(ct);
            var after = runner.ReadRouteStatus("synthetic","exact",true);
            Assert.Equal(before.SelectedRoute,after.SelectedRoute);
            Assert.Equal(before.ReportedRoute,after.ReportedRoute);
            Assert.Equal(before.RouteHistory,after.RouteHistory);
            Assert.Equal("ordinary",runner.ActiveModel);
            Assert.Equal("ordinary",services.GetRequiredService<FileConversationJobStore>().Load(task.Id)!.ActiveModel);
        }
        finally { script.AllowCleanup.TrySetResult(); }
    }

    private sealed class AdvancingClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public List<Action> Due { get; } = [];
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromMinutes(5), dueTime);
            Due.Add(() => callback(state));
            return new SimulatedTimer();
        }
        private sealed class SimulatedTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public void Stage_timer_erases_only_its_own_document_contents_without_a_client_read()
    {
        File.WriteAllText(Path.Combine(Tmp,"edit.cs"),"saved");
        var clock = new AdvancingClock();
        var store = new TaskEditorSelections(Tmp,clock);
        var client = store.Open().ContextClientId;
        var doc = new IdeDocumentContext("edit.cs","csharp",Guid.NewGuid().ToString("D"),1,new string('a',64),true,1,1,1,4,"old");
        store.Begin(client,1);
        store.Stage(client,1,doc);
        store.Begin(client,2);
        store.Stage(client,2,doc with { SelectionText = "new" });
        // Inspect storage directly: no application read can trigger expiry as a side effect.
        string? Retained()
        {
            var clients = (System.Collections.IDictionary)typeof(TaskEditorSelections).GetField("_clients",BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
            var entry = clients[client]!;
            return ((IdeDocumentContext?)entry.GetType().GetProperty("Document")!.GetValue(entry))?.SelectionText;
        }
        clock.Now = clock.Now.AddMinutes(5);
        clock.Due[0](); Assert.Equal("new",Retained());
        clock.Due[1](); Assert.Equal("",Retained());
    }

    [Fact]
    public async Task A_held_edit_excludes_other_runs_and_exact_cancel_delivers_no_result()
    {
        var (services,task,worker) = await PrepareAsync();
        await using var host = services;
        await using var runner = new ConversationRunner(services, task.Id, false);
        var control = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        var (selection,_) = StageEdit(control,task.RepositoryRoot,"dirty");
        var original = await control.ReadAsync(0,default);
        var request = Command(original,"editorEdit.request",text:"Shorten.") with { EditorContext = selection };
        var receipt = await control.ApplyAsync(request,default);
        await worker.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var active = await control.ReadAsync(0,default);
        Assert.Equal(receipt.RunId, active.RunId);
        Assert.Equal("EditingSelection", active.State);
        Assert.False(runner.TrySend("competing message",null));
        await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(Command(original,"send",text:"stale"),default));
        Assert.True(await runner.EnqueueAsync("Independent follow-up.",null));
        var cancel = Command(await control.ReadAsync(0,default),"editorEdit.cancel");
        await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(cancel with { ExpectedRunId = Guid.NewGuid().ToString("N") },default));
        Assert.Equal("Accepted", (await control.ApplyAsync(cancel,default)).State);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (Volatile.Read(ref worker.Runs) < 2) await Task.Delay(10,deadline.Token);
        worker.Release.TrySetResult();
        await runner.DisposeAsync();
        Assert.Equal(2,worker.Runs);
    }
}
