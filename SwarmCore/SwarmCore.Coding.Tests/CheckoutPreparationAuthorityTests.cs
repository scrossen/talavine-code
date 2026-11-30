using System.Runtime.CompilerServices;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Abstractions.Budgets;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Communication;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Projects;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Tools.BackgroundShell;
using Xunit;

namespace SwarmCore.Coding.Tests;

public sealed class CheckoutPreparationAuthorityTests
{
    public class DelayedRouter : DispatchProxy
    {
        public int Calls;
        public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<ChatToolUseResponse> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Assert.Equal(nameof(ILlmRouter.ChatWithToolsAsync), method!.Name);
            var request = Assert.Single(args!.OfType<ChatToolUseRequest>());
            Assert.True(request.RequireInertTextTransport);
            Assert.True(request.DisableToolCalls);
            Assert.Empty(request.Tools);
            Assert.True(request.Options.DisableFallback);
            Calls++;
            Entered.TrySetResult();
            return Answer.Task;
        }
    }

    [Fact]
    public async Task Already_admitted_planner_reply_survives_model_picker_change_without_another_model_call()
    {
        var router = DispatchProxy.Create<ILlmRouter, DelayedRouter>();
        var fake = (DelayedRouter)(object)router;
        using var provider = new ServiceCollection().AddSingleton<ITaskModelBudgetStore>(new Budget(false)).AddSingleton(router).BuildServiceProvider();
        var first = new CodingLane("initial", "fixture", "model-a");
        var next = new CodingLane("later", "fixture", "model-b");
        var selected = new InlineGenerationPlan(first, null, false, 1, 1, true);
        var preparing = CheckoutPreparationPlanner.PlanAsync(provider, new() { ConversationId = "original-task", UserMessage = "Prepare checkout" },
            [], _ => Task.FromResult(selected), default);
        await fake.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        selected = selected with { Start = next, StartingRevision = 2 };
        fake.Answer.SetResult(new() { Provider = "fixture", Model = "model-a", StopReason = ChatStopReason.EndTurn, ToolCalls = [],
            Text = "{\"commands\":[\"" + new string('A',64) + "\"]}" });
        var plan = await preparing;
        Assert.Equal("model-a", plan.ActualRoute!.Model);
        Assert.Equal("model-b", selected.Start.Model);
        Assert.Equal(1, fake.Calls);
    }
    private sealed class Budget(bool capped) : ITaskModelBudgetStore
    {
        public List<string> Accounts { get; } = [];
        public Task<TaskModelBudgetView> ReadBudgetAsync(string id, CancellationToken ct = default)
        { Accounts.Add(id); return Task.FromResult(new TaskModelBudgetView(id,id,0, capped && id == "original-task" ? 0 : null,0,0,null)); }
        public Task<IDisposable> OpenUnmeteredAsync(string id, CancellationToken ct)
        {
            Accounts.Add(id);
            if (capped && id == "original-task") throw new MissionBudgetExceededException("Unmetered native planning is held.");
            return Task.FromResult<IDisposable>(new CancellationTokenSource());
        }
        public Task<TaskModelBudgetView> SetBudgetAsync(string a,string b,long c,decimal? d,CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TaskModelBudgetView> AccountUncertainAsync(string a,string b,long c,Guid d,CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TaskModelCharge?> AdmitChargeAsync(string a,Guid b,TaskModelQuote? quote,CancellationToken ct) => throw new NotSupportedException();
        public Task ReleaseUnspentAsync(TaskModelCharge charge,CancellationToken ct) => throw new NotSupportedException();
        public Task RecordChargeAsync(TaskModelCharge charge,TaskModelUsage? usage,CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Native : INativeLaneRunner
    {
        public bool SupportsReadOnlyInspection => true;
        public bool Supports(CodingLane lane) => lane.IsNative;
        public bool SupportsContainment(NativeLaneContainment containment) => true;
        public List<string> Calls { get; } = [];
        public async IAsyncEnumerable<TurnEvent> RunAsync(NativeLaneTurn turn, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Calls.Add(turn.Lane.Name);
            Assert.True(turn.ReadOnlyInspection);
            Assert.True(turn.PlanMode);
            await Task.Yield();
            if (turn.Lane.Name == "first") yield return new TurnErrored("inspect", "Content policy") { FailureCategory = LlmFailureCategory.ContentPolicy };
            else yield return new TurnCompleted("inspect", "{\"commands\":[\"" + new string('A',64) + "\"]}", TimeSpan.Zero);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Isolated_native_planning_bills_original_task_and_uses_fallback_only_after_real_refusal(bool capped)
    {
        var budget = new Budget(capped);
        var native = new Native();
        var start = new CodingLane("first","CodexNative","codex-cli:first");
        var fallback = new CodingLane("fallback","CodexNative","codex-cli:fallback");
        var services = new ServiceCollection().AddSingleton<ITaskModelBudgetStore>(budget).AddSingleton<INativeLaneRunner>(native);
        var inspector = TestOrchestrator.Create(services, new CodingLaneOptions { Lanes = [start, fallback] }, new(), out var underlying);
        using var host = underlying;
        using var provider = new ServiceCollection().AddSingleton<ITaskModelBudgetStore>(budget).AddSingleton<ICodingTurnOrchestrator>(inspector).BuildServiceProvider();
        var req = new CodingTurnRequest { ConversationId = "original-task", UserMessage = "Prepare checkout",
            CommunicationScope = AgentCommunicationScope.UserRequested("fixture"), Workspace = new() { RepositoryRoot = TestOrchestrator.Workspace } };
        Task<CheckoutPreparationPlan> Run() => CheckoutPreparationPlanner.PlanAsync(provider, req, [],
            _ => Task.FromResult(new InlineGenerationPlan(start, fallback, false, 0,0,true)), default);
        if (capped)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(Run);
            Assert.Empty(native.Calls);
        }
        else
        {
            var plan = await Run();
            Assert.Equal("first", plan.StartingLane);
            Assert.Equal("fallback", plan.ActualLane);
            Assert.Equal(["first","fallback"], native.Calls);
        }
        Assert.NotEmpty(budget.Accounts);
        Assert.All(budget.Accounts, id => Assert.Equal("original-task", id));
    }

    private sealed class NoCalls : ICheckoutPreparationAgent
    {
        public Task<CheckoutPreparationAgentView> ReadAsync(string task, string checkout, string directory, Func<bool> grant, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<CheckoutPreparationResult> RunAsync(string task, string checkout, string directory, long version, IReadOnlyList<string> commands, Func<bool> grant, CancellationToken ct)
            => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false, CodingPermissionMode.Auto)]
    [InlineData(true, CodingPermissionMode.AskRisky)]
    public async Task Agent_execution_requires_underlying_shell_in_admitted_profile_and_current_exec_grant(bool shellAdmitted, CodingPermissionMode mode)
    {
        var turns = new AsyncLocalCurrentTurnContextAccessor();
        var permissions = new ActiveCodingPermissions();
        var workspaces = new ActiveCodingWorkspaces();
        var descriptor = CheckoutPreparationTools.Create(new NoCalls(), turns, permissions, workspaces).Single(d => d.ToolId == CheckoutPreparationTools.RunId);
        Assert.Equal(ToolSideEffect.Exec, descriptor.SideEffect);
        var allowed = new HashSet<string> { descriptor.ToolId };
        if (shellAdmitted) allowed.Add(BackgroundShellTools.StartToolId);
        var prior = turns.Current;
        try
        {
            turns.Current = new("task", Guid.NewGuid(), Guid.NewGuid()) { WorkspaceRoot = TestOrchestrator.Workspace, AdmittedToolIds = allowed };
            using var workspace = workspaces.Enter("task",new() { RepositoryRoot = TestOrchestrator.Workspace });
            using var scope = permissions.Enter("task", new() { Mode = mode, Allow = [descriptor.ToolId] });
            await Assert.ThrowsAsync<ToolCallNotDispatchedException>(() => descriptor.Invoke(new CheckoutPreparationTools.RunInput(0), default));
        }
        finally { turns.Current = prior; }
    }
}
