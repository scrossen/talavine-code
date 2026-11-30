namespace SwarmCore.Abstractions.Budgets;

/// <summary>Only the host may bind a task or supply a physical dispatch quote.</summary>
public interface ITaskModelBudgetStore
{
    Task<TaskModelBudgetView> ReadBudgetAsync(string taskId, CancellationToken ct = default);
    Task<TaskModelBudgetView> SetBudgetAsync(string taskId, string expectedRoot, long expectedRevision, decimal? limitUsd, CancellationToken ct = default);
    Task<TaskModelBudgetView> AccountUncertainAsync(string taskId, string expectedRoot, long revision, Guid attempt, CancellationToken ct = default);
    Task<IDisposable> OpenUnmeteredAsync(string taskId, CancellationToken ct);
    Task<TaskModelCharge?> AdmitChargeAsync(string taskId, Guid attempt, TaskModelQuote? quote, CancellationToken ct);
    Task ReleaseUnspentAsync(TaskModelCharge charge, CancellationToken ct);
    Task RecordChargeAsync(TaskModelCharge charge, TaskModelUsage? reported, CancellationToken ct);
}

public sealed record TaskModelBudgetView(string TaskId, string RootTaskId, long Revision, decimal? LimitUsd,
    decimal CommittedUsd, decimal HeldUsd, string? HoldReason)
{
    public decimal ConservativelyAccountedUsd { get; init; }
    public IReadOnlyList<TaskBudgetLiability> UncertainCharges { get; init; } = [];
    public decimal? RemainingUsd => LimitUsd is { } limit ? Math.Max(0, limit - CommittedUsd - HeldUsd) : null;
}

public sealed record TaskBudgetLiability(Guid Attempt, string SourceTaskId, string Provider, string Model, string Basis, decimal CeilingUsd, string? MissingEvidence);
public sealed record TaskModelQuote(string Provider, string Model, string Basis, decimal CeilingUsd);
public sealed record TaskModelCharge(string RootTaskId, string TaskId, Guid Attempt, TaskModelQuote Quote);
public sealed record TaskModelUsage(decimal? CostUsd, long? InputTokens, long? OutputTokens, string Basis)
{
    public string? ProviderReportedModel { get; init; }
}
public sealed record TaskModelBudgetBinding(ITaskModelBudgetStore Store, string TaskId);

public static class TaskModelBudgetScope
{
    private static readonly AsyncLocal<TaskModelBudgetBinding?> Slot = new();
    public static TaskModelBudgetBinding? Current => Slot.Value;

    public static IDisposable Enter(ITaskModelBudgetStore? store, string? taskId)
    {
        var previous = Slot.Value;
        if (store is not null && !string.IsNullOrEmpty(taskId))
            Slot.Value = new(store, taskId);
        return new Restore(previous);
    }

    public static async Task<bool> IsCappedAsync(CancellationToken ct)
        => Current is { } owner && (await owner.Store.ReadBudgetAsync(owner.TaskId, ct).ConfigureAwait(false)).LimitUsd.HasValue;

    private sealed class Restore(TaskModelBudgetBinding? previous) : IDisposable
    {
        public void Dispose() => Slot.Value = previous;
    }
}
