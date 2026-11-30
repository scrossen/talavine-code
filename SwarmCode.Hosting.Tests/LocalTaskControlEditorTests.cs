using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Interaction;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.TaskControl;

namespace SwarmCode.Hosting.Tests;

public sealed partial class LocalTaskControlTests
{
    private static TaskControlCommand Command(TaskControlStatus status, string op, TaskControlValue? value = null, string? text = null)
        => new(2, op, status.Binding, status.RunId, status.Revision, LocalTaskControlServer.NewOperationId(status.Revision),
            status.LastRunId, text, status.SettingsStamp, value);

    private sealed class TwoRoutes : ICodingLaneSource
    {
        public CodingLaneSet GetLanes() => new() { Lanes = [new("synthetic","fixture","exact"), new("second","fixture","alternate")] };
    }

    [Fact]
    public async Task Editor_route_and_send_check_competing_desktop_policy_with_intentional_default_and_deletion()
    {
        var (services, task, worker) = await PrepareAsync(s => s.AddSingleton<ICodingLaneSource,TwoRoutes>());
        await using var host = services;
        var other = new WorkspaceSessionCatalog(Paths);
        await using var runner = new ConversationRunner(services, task.Id, false);
        var control = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        var initial = await control.ReadAsync(0, default);
        var select = Command(initial,"route.setStarting",new(Lane:"second",Provider:"fixture",Model:null));
        await other.SetModelAsync(task.Id,"synthetic","edited-on-desktop");
        await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(select, default));
        var current = await control.ReadAsync(0, default);
        var fresh = Command(current,"route.setStarting",select.Value);
        var results = await Task.WhenAll(control.ApplyAsync(fresh,default),control.ApplyAsync(fresh,default));
        Assert.Equal(results[0],results[1]);
        using (SwarmCode.Hosting.Settings.SettingsJsonFile.Lease(Paths.PreferencesPath))
            Assert.Equal(results[0], await control.ApplyAsync(fresh,default).WaitAsync(TimeSpan.FromSeconds(2)));
        var session = await other.ObserveAsync(task.Id);
        Assert.Equal("second", session!.Selection!.Route);
        Assert.Null(session.Selection.Model);
        Assert.Equal("edited-on-desktop",session.ModelChoices["synthetic"]);
        current = await control.ReadAsync(0,default);
        Assert.Equal("alternate", current.Starting.Model);
        var send = Command(current,"send",text:"private work");
        await other.SetLocalInferenceOnlyAsync(task.Id,true,task.DestinationRevision);
        await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(send,default));
        current = await control.ReadAsync(0,default);
        Assert.All(current.Routes, r => Assert.False(r.CanStart));
        await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(Command(current,"route.setStarting",select.Value),default));
        var prefs = new AppPreferencesStore(Paths);
        prefs.Update(p => p.SetMode(CodingPermissionMode.Ask));
        prefs.Update(p => p.SetMode(CodingPermissionMode.Auto));
        await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(Command(current,"send",text:"stale after ABA"),default));
        using (runner.BeginTaskMaintenance()) await other.DeleteAsync(task.Id);
        await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(fresh,default));
        Assert.Null(await other.ObserveAsync(task.Id));
        Assert.Equal(0,worker.Runs);
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    [InlineData(true,true)]
    public async Task Plan_commit_fences_desktop_and_editor_until_durable_and_keeps_old_choice_on_failure(bool editor, bool fail)
    {
        var (services,task,worker) = await PrepareAsync();
        await using var host = services;
        await using var runner = new ConversationRunner(services,task.Id,false);
        var control = await runner.AttachLocalControlAsync(task.RepositoryRoot,default);
        var before = await control.ReadAsync(0,default);
        var gate = (SemaphoreSlim)typeof(ConversationRunner).GetField("_journalGate",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(runner)!;
        var path = Path.Combine(Paths.SessionsDirectory,"jobs",task.Id+".json");
        if (fail) Directory.CreateDirectory(path);
        await gate.WaitAsync();
        Task save;
        try
        {
            save = editor ? control.ApplyAsync(Command(before,"plan.set",new(Enabled:true)),default) : runner.SetPlanModeAsync(true);
            for(var i=0; i<100 && !((bool)typeof(ConversationRunner).GetField("_savingPlan",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(runner)!); i++) await Task.Delay(10);
            Assert.False(save.IsCompleted);
            Assert.False(runner.PlanMode);
            Assert.False(runner.TrySend("blocked","synthetic"));
            await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(Command(before,"send",text:"blocked editor"),default));
        }
        finally { gate.Release(); }
        if (fail && !editor) await Assert.ThrowsAnyAsync<Exception>(() => save);
        else await save;
        Assert.Equal(!fail,runner.PlanMode);
        Assert.Equal(0,worker.Runs);
        if (fail && editor) Assert.Equal("Uncertain",Assert.Single((await control.ReadAsync(0,default)).Receipts).State);
        if (fail) Directory.Delete(path);
        else Assert.True(services.GetRequiredService<FileConversationJobStore>().Load(task.Id)!.PlanMode);
    }

    [Fact]
    public async Task Plan_proposal_survives_restart_and_only_exact_current_approval_runs_once()
    {
        var (services,task,worker) = await PrepareAsync();
        await using var host = services;
        worker.Release.TrySetResult();
        TaskControlProposal proposal;
        await using (var origin = new ConversationRunner(services,task.Id,false))
        {
            var control = await origin.AttachLocalControlAsync(task.RepositoryRoot,default);
            await control.ApplyAsync(Command(await control.ReadAsync(0,default),"plan.set",new(Enabled:true)),default);
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            origin.TurnFinished += _ => done.TrySetResult();
            await control.ApplyAsync(Command(await control.ReadAsync(0,default),"send",text:"Plan a file update."),default);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            proposal = Assert.IsType<TaskControlProposal>((await control.ReadAsync(0,default)).Proposal);
        }
        await using var next = new ConversationRunner(services,task.Id,false);
        var reopened = await next.AttachLocalControlAsync(task.RepositoryRoot,default);
        var state = await reopened.ReadAsync(0,default);
        Assert.True(state.PlanMode);
        Assert.Equal(proposal,state.Proposal);
        await Assert.ThrowsAsync<TaskControlConflictException>(() => reopened.ApplyAsync(Command(state,"plan.approve",new(ProposalId:Guid.NewGuid().ToString("N"))),default));
        var approval = Command(state,"plan.approve",new(ProposalId:proposal.Id));
        var executionFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        next.TurnFinished += _ => executionFinished.TrySetResult();
        var replies = await Task.WhenAll(reopened.ApplyAsync(approval,default),reopened.ApplyAsync(approval,default));
        Assert.Equal(replies[0],replies[1]);
        Assert.Equal("Accepted",replies[0].State);
        Assert.False(next.PlanMode);
        await executionFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await next.DisposeAsync();
        Assert.Equal(2,worker.Runs);
        Assert.False(services.GetRequiredService<FileConversationJobStore>().Load(task.Id)!.PlanMode);
    }

    [Theory]
    [InlineData("deny")]
    [InlineData("once")]
    [InlineData("task")]
    [InlineData("answer")]
    public async Task Editor_answers_only_exact_pending_input_and_duplicate_ack_never_widens_authority(string choice)
    {
        var permission = new UiPermissionBroker();
        var questions = new UiUserQuestionBroker();
        var (services,task,worker) = await PrepareAsync(s => s.AddSingleton<IPermissionBroker>(permission).AddSingleton<IUserQuestionBroker>(questions));
        await using var host = services;
        await using var runner = new ConversationRunner(services,task.Id,false);
        var control = await runner.AttachLocalControlAsync(task.RepositoryRoot,default);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var p = permission.Subscribe(_ => waiting.TrySetResult());
        using var q = questions.Subscribe(_ => waiting.TrySetResult());
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.TurnFinished += _ => finished.TrySetResult();
        var delivered = false;
        worker.WaitForUser = async (_,ct) =>
        {
            if (choice=="answer") delivered = (await questions.AskAsync(new(task.Id,"Which file?", [new("One"),new("Two")],AllowFreeText:false),ct)).Selected.SequenceEqual(["Two"]);
            else delivered = (await permission.RequestAsync(UiPermissionBrokerTests.Request(task.Id),ct)).Approved;
        };
        await control.ApplyAsync(Command(await control.ReadAsync(0,default),"send",text:"Start."),default);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var state = await control.ReadAsync(0,default);
        var input = Assert.Single(state.PendingInputs);
        var command = Command(state, choice=="answer"?"question.answer":"permission.respond",
            choice=="answer"?new(InputId:input.Id,Selected:["Two"]):new(InputId:input.Id,Choice:choice));
        if(choice=="answer")
            await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(command with {Value=command.Value! with {Text="injected",Selected=["absent"]}},default));
        var results = await Task.WhenAll(control.ApplyAsync(command,default),control.ApplyAsync(command,default));
        Assert.Equal(results[0],results[1]);
        Assert.Equal("Accepted",results[0].State);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(choice!="deny",delivered);
        Assert.Equal(choice=="task",permission.IsGranted(UiPermissionBrokerTests.Request(task.Id)));
        Assert.Empty((await control.ReadAsync(0,default)).PendingInputs);
    }

    [Fact]
    public async Task Exact_stop_works_while_preferences_are_locked_after_an_unrelated_setting_change()
    {
        var (services, task, worker) = await PrepareAsync();
        await using var host = services;
        await using var runner = new ConversationRunner(services, task.Id, false);
        var owner = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        await owner.ApplyAsync(Command(await owner.ReadAsync(0,default),"send", text:"Begin"),default);
        await worker.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = Command(await owner.ReadAsync(0,default),"stop");
        new AppPreferencesStore(Paths).Update(p => p.SetMode(CodingPermissionMode.Ask));
        using var held = SwarmCode.Hosting.Settings.SettingsJsonFile.Lease(Paths.PreferencesPath);
        var result = await owner.ApplyAsync(stop,default).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("Accepted", result.State);
    }

    [Fact]
    public async Task Unscoped_and_foreign_permission_ids_cannot_be_answered_at_a_task_endpoint_and_large_requests_allow_only_deny()
    {
        var broker = new UiPermissionBroker();
        var (services, task, worker) = await PrepareAsync(s => s.AddSingleton<IPermissionBroker>(broker));
        await using var host = services;
        var other = await services.GetRequiredService<WorkspaceSessionCatalog>().CreateAsync(task.RepositoryRoot,"Other");
        await using var runner = new ConversationRunner(services,task.Id,false);
        await using var second = new ConversationRunner(services,other.Id,false);
        var a = await runner.AttachLocalControlAsync(task.RepositoryRoot,default);
        var b = await second.AttachLocalControlAsync(other.RepositoryRoot,default);
        await a.ApplyAsync(Send(await a.ReadAsync(0,default)),default);
        await b.ApplyAsync(Send(await b.ReadAsync(0,default)),default);
        using var cancel = new CancellationTokenSource();
        var unscoped = broker.RequestAsync(UiPermissionBrokerTests.Request(null), cancel.Token);
        var hidden = Assert.Single(broker.PendingRequestIds);
        var request = UiPermissionBrokerTests.Request(task.Id);
        var expanded = new SwarmCore.Skills.Models.PermissionConsentRequest { SessionId=task.Id, SkillId=request.SkillId, SkillName=request.SkillName,
            FunctionName=request.FunctionName, MissingPermissions=Enumerable.Range(0,20).Select(i => new SwarmCore.Skills.Models.SkillPermission
                {PermissionId="p"+i,Name="Fixture scope "+i,Level=SwarmCore.Skills.Models.PermissionLevel.Elevated}).ToList() };
        var scoped = broker.RequestAsync(expanded,cancel.Token);
        try
        {
            foreach(var control in new[]{a,b})
            {
                var status=await control.ReadAsync(0,default);
                await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(Command(status,"permission.respond",new(InputId:hidden,Choice:"once")),default));
            }
            Assert.Empty((await b.ReadAsync(0,default)).PendingInputs);
            var state=await a.ReadAsync(0,default);
            var input=Assert.Single(state.PendingInputs);
            Assert.True(input.Truncated);
            Assert.False(input.CanApprove);
            await Assert.ThrowsAsync<TaskControlConflictException>(() => a.ApplyAsync(Command(state,"permission.respond",new(InputId:input.Id,Choice:"task")),default));
            await a.ApplyAsync(Command(state,"permission.respond",new(InputId:input.Id,Choice:"deny")),default);
            Assert.False((await scoped).Approved);
            Assert.False(unscoped.IsCompleted);
        }
        finally { cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>unscoped); }
    }

    [Fact]
    public async Task Recovered_held_switch_with_unknown_queue_ack_does_not_become_accepted()
    {
        var (services,task,worker)=await PrepareAsync();
        await using var host=services;
        var run=Guid.NewGuid().ToString("N");
        var op=LocalTaskControlServer.NewOperationId(0);
        var owners=services.GetRequiredService<FileTaskOwnership>();
        using(var lease=owners.Acquire(task.Id))
        using(owners.Bind(lease))
        {
            var ledger=new FileTaskControlJournal(Paths,task.Id);
            ledger.Save(ledger.Read(),new(new(op,1,"route.switchActive","Claimed",run,"Command saved."),"fixture"));
            services.GetRequiredService<FileConversationJobStore>().Save(task.Id,new(){Request="Work",RouteSwitchTurnId=run,
                RouteSwitches=[new(run,op.ToString("N"),"second","fixture","alternate",RouteSwitchStatus.Held)]});
        }
        await using var runner=new ConversationRunner(services,task.Id,false);
        var owner=await runner.AttachLocalControlAsync(task.RepositoryRoot,default);
        var state=await owner.ReadAsync(0,default);
        Assert.Equal("Held",state.State);
        Assert.Equal("Uncertain",Assert.Single(state.Receipts).State);
        Assert.Equal(0,worker.Runs);
    }

    [Fact]
    public async Task Busy_fork_cannot_leave_a_plan_claim_and_failed_starting_route_write_holds_for_recovery()
    {
        var (services,task,worker)=await PrepareAsync(s=>s.AddSingleton<ICodingLaneSource,TwoRoutes>());
        await using var host=services;
        await using var runner=new ConversationRunner(services,task.Id,false);
        var control=await runner.AttachLocalControlAsync(task.RepositoryRoot,default);
        var baseline=await control.ReadAsync(0,default);
        var fork=typeof(ConversationRunner).GetField("_forking",BindingFlags.Instance|BindingFlags.NonPublic)!;
        fork.SetValue(runner,true);
        try { await Assert.ThrowsAsync<TaskControlConflictException>(()=>control.ApplyAsync(Command(baseline,"plan.set",new(Enabled:true)),default)); }
        finally { fork.SetValue(runner,false); }
        Assert.Empty((await control.ReadAsync(0,default)).Receipts);
        if(OperatingSystem.IsWindows())
        {
            using var noReplacement=File.Open(Paths.SessionIndexPath,FileMode.Open,FileAccess.Read,FileShare.Read);
            var choose=Command(baseline,"route.setStarting",new(Lane:"second",Provider:"fixture",Model:"alternate"));
            Assert.Equal("Uncertain",(await control.ApplyAsync(choose,default)).State);
            Assert.Equal("synthetic",(await services.GetRequiredService<WorkspaceSessionCatalog>().ObserveAsync(task.Id))!.LaneName);
        }
        Assert.Equal(0,worker.Runs);
    }

    [Fact]
    public async Task Desktop_control_receipt_failure_on_shutdown_cannot_release_owner_before_active_tool_cleanup()
    {
        var (services,task,worker)=await PrepareAsync(s=>s.AddSingleton<ICodingLaneSource,TwoRoutes>()
            .AddSingleton<SwarmCore.Coding.ICodingWorkspaceResolver>(sp=>new SessionCodingWorkspaceResolver(
                sp.GetRequiredService<WorkspaceSessionCatalog>(), Microsoft.Extensions.Options.Options.Create(new SwarmCore.Coding.CodingOptions()))));
        await using var host=services;
        await using var runner=new ConversationRunner(services,task.Id,false);
        await runner.LoadHistoryAsync();
        await runner.PublishDesktopControlAsync();
        var owner=(ConversationRunner.OwnedTaskControl)typeof(ConversationRunner).GetField("_desktopControl",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(runner)!;
        Assert.Equal("desktop", owner.OwnerKind);
        var cleaning=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.WaitForUser=async (_,ct)=>{try { await Task.Delay(Timeout.Infinite,ct); } finally { cleaning.TrySetResult(); await release.Task; }};
        await owner.ApplyAsync(Send(await owner.ReadAsync(0,default)),default);
        await worker.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var gate=(SemaphoreSlim)typeof(ConversationRunner).GetField("_journalGate",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(runner)!;
        await gate.WaitAsync();
        var cmd=Command(await owner.ReadAsync(0,default),"route.switchActive",new(Lane:"second",Provider:"fixture",Model:"alternate"));
        var pending=owner.ApplyAsync(cmd,default);
        var path=Path.Combine(Paths.SessionsDirectory,"controls",task.Id+".json");
        Task closing;
        try
        {
            for(var i=0;i<150 && !(await owner.ReadAsync(0,default)).Receipts.Any(r=>r.OperationId==cmd.OperationId);i++) await Task.Delay(10);
            Assert.Contains((await owner.ReadAsync(0,default)).Receipts,r=>r.OperationId==cmd.OperationId);
            File.Move(path,path+".test-backup"); Directory.CreateDirectory(path);
            closing=runner.DisposeAsync().AsTask();
        }
        finally { gate.Release(); }
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(()=>pending.WaitAsync(TimeSpan.FromSeconds(5)));
            await cleaning.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(closing.IsCompleted);
            Assert.Throws<TaskOwnedElsewhereException>(()=>services.GetRequiredService<FileTaskOwnership>().Acquire(task.Id));
        }
        finally { release.TrySetResult(); }
        await closing.WaitAsync(TimeSpan.FromSeconds(5));
        using var successor=services.GetRequiredService<FileTaskOwnership>().Acquire(task.Id);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Selection_generations_invalidation_and_expiry_fence_explicit_context_and_keep_it_out_of_authenticated_intent()
    {
        var (services,task,worker) = await PrepareAsync(services => services.AddSingleton<SwarmCore.Coding.ICodingWorkspaceResolver>(provider =>
            new SessionCodingWorkspaceResolver(provider.GetRequiredService<WorkspaceSessionCatalog>(),
                Microsoft.Extensions.Options.Options.Create(new SwarmCore.Coding.CodingOptions()))));
        await using var host = services;
        await using var runner = new ConversationRunner(services,task.Id,false);
        var owner = await runner.AttachLocalControlAsync(task.RepositoryRoot,default);
        var selections = owner.EditorSelections;
        var client = selections.Open().ContextClientId;
        File.WriteAllText(Path.Combine(task.RepositoryRoot,"sample.cs"),"on disk");
        var doc = new IdeDocumentContext("sample.cs","csharp",Guid.NewGuid().ToString("D"),7,new string('a',64),true,1,1,1,12,"dirty selection");
        selections.Invalidate(client,1);
        Assert.Throws<TaskControlConflictException>(() => selections.Begin(client,1));
        selections.Begin(client,2);
        selections.Invalidate(client,2);
        Assert.Throws<TaskControlConflictException>(() => selections.Stage(client,2,doc));
        selections.Begin(client,3);
        var snapshot = selections.Stage(client,3,doc);
        var send = Command(await owner.ReadAsync(0,default),"send",text:"Describe the selected line.") with {
            EditorContext = new(snapshot.Token,snapshot.DocumentId,snapshot.DocumentVersion,snapshot.ContentSha256) };
        selections.Invalidate(client,3);
        Assert.Throws<TaskControlConflictException>(()=>selections.Resolve(send.EditorContext! with { Token = null! }));
        await Assert.ThrowsAsync<TaskControlConflictException>(() => owner.ApplyAsync(send,default));
        selections.Begin(client,4);
        var fresh = selections.Stage(client,4,doc);
        send = send with {EditorContext=send.EditorContext! with {Token=fresh.Token}};
        var receipt = await owner.ApplyAsync(send,default);
        Assert.True(receipt.State == "Accepted", receipt.ToString());
        var received = await worker.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(send.Text,received.AuthenticatedOriginalUserMessage);
        Assert.Contains("dirty selection",received.UserMessage);
        Assert.DoesNotContain("dirty selection",services.GetRequiredService<FileConversationJobStore>().Load(task.Id)!.Request!);
        var clock = new Clock();
        var timed = new TaskEditorSelections(task.RepositoryRoot,clock);
        var slot = timed.Open().ContextClientId;
        timed.Begin(slot,1);
        var staged = timed.Stage(slot,1,doc);
        clock.Now = clock.Now.AddMinutes(5);
        Assert.Throws<TaskControlConflictException>(() => timed.Resolve(new(staged.Token,staged.DocumentId,7,doc.ContentSha256)));
        timed.Begin(slot,2);
    }
}
