using Bunit;
using SwarmCode.App.Components.Shared;
using SwarmCore.Abstractions.Budgets;

namespace SwarmCode.App.Tests;

public sealed class TaskModelBudgetControlTests
{
    private sealed class Store : ITaskModelBudgetStore
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Unavailable { get; set; }
        public Task<TaskModelBudgetView> ReadBudgetAsync(string taskId, CancellationToken ct = default) =>
            Unavailable ? Task.FromException<TaskModelBudgetView>(new InvalidDataException("missing")) : Task.FromResult(new TaskModelBudgetView(taskId, taskId == "child" ? "parent" : taskId, 1, taskId == "child" ? 7 : 2, 1, 0, null));
        public async Task<TaskModelBudgetView> SetBudgetAsync(string taskId, string root, long revision, decimal? cap, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            await Release.Task;
            throw new InvalidOperationException("old task hold");
        }
        public Task<TaskModelBudgetView> AccountUncertainAsync(string taskId, string root, long revision, Guid attempt, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IDisposable> OpenUnmeteredAsync(string taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<TaskModelCharge?> AdmitChargeAsync(string taskId, Guid attempt, TaskModelQuote? quote, CancellationToken ct) => throw new NotSupportedException();
        public Task RecordChargeAsync(TaskModelCharge charge, TaskModelUsage? usage, CancellationToken ct) => throw new NotSupportedException();
        public Task ReleaseUnspentAsync(TaskModelCharge charge, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public void Failed_refresh_retires_previous_balance_and_writers_and_keeps_retry()
    {
        using var context = new BunitContext();
        var store = new Store();
        var view = context.Render<TaskModelBudgetControl>(p => p.Add(c => c.Store, store).Add(c => c.TaskId, "root"));
        view.WaitForAssertion(() => Assert.Contains("1 USD remaining", view.Markup));
        store.Unavailable = true;
        view.FindAll("button").Single(b => b.TextContent == "Refresh budget").Click();
        view.WaitForAssertion(() => Assert.Contains("Budget unavailable", view.Markup));
        Assert.DoesNotContain("USD remaining", view.Markup);
        Assert.Empty(view.FindAll("input"));
        store.Unavailable = false;
        Assert.Single(view.FindAll("button")).Click();
        view.WaitForAssertion(() => Assert.Contains("1 USD remaining", view.Markup));
    }

    [Fact]
    public async Task Late_save_failure_cannot_replace_child_budget_or_expose_child_edit()
    {
        using var context = new BunitContext();
        var store = new Store();
        var view = context.Render<TaskModelBudgetControl>(p => p.Add(c => c.Store, store).Add(c => c.TaskId, "old"));
        view.WaitForState(() => view.FindAll("input").Count == 1);
        var saving = view.FindAll("button").Single(x => x.TextContent == "Save cap").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        view.Render(p => p.Add(c => c.Store, store).Add(c => c.TaskId, "child"));
        view.WaitForAssertion(() => Assert.Contains("Inherited", view.Markup));
        store.Release.TrySetResult();
        await saving;
        Assert.Empty(view.FindAll("input"));
        Assert.Contains("6 USD remaining", view.Markup);
        Assert.DoesNotContain("old task hold", view.Markup);
    }
}
