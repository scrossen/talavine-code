namespace SwarmCore.Abstractions.Budgets;

public enum TaskChargeState { Dispatched, Uncertain, Settled, Unspent, AccountedCeiling }
public sealed record TaskChargeEntry(TaskModelCharge Charge, int ProcessId, long ProcessStartUtcTicks,
    TaskChargeState State, TaskModelUsage? Usage = null);

/// <summary>Each mutation is applied to a freshly read root account under the host's durable writer lease.</summary>
public sealed class TaskModelBudgetAccount
{
    public required string RootTaskId { get; init; }
    public long Revision { get; set; }
    public Guid? LastSettingOperation { get; set; }
    public decimal? LimitUsd { get; set; }
    public string? LastHold { get; set; }
    public Dictionary<Guid, TaskChargeEntry> Charges { get; init; } = [];

    public TaskModelBudgetView View(string taskId)
    {
        var committed = Charges.Values.Where(c => c.State == TaskChargeState.Settled).Sum(c => c.Usage!.CostUsd!.Value);
        var held = Charges.Values.Where(c => c.State is TaskChargeState.Dispatched or TaskChargeState.Uncertain)
            .Sum(c => c.Charge.Quote.CeilingUsd);
        var conservative = Charges.Values.Where(c => c.State == TaskChargeState.AccountedCeiling).Sum(c => c.Charge.Quote.CeilingUsd);
        return new(taskId, RootTaskId, Revision, LimitUsd, committed + conservative, held, HasUncertain
            ? "A provider charge needs reconciliation. Its reservation remains held." : LastHold)
        {
            ConservativelyAccountedUsd = conservative,
            UncertainCharges = Charges.Values.Where(c => c.State == TaskChargeState.Uncertain && c.Charge.Quote.CeilingUsd > 0)
                .Take(16).Select(c => new TaskBudgetLiability(c.Charge.Attempt, c.Charge.TaskId, c.Charge.Quote.Provider,
                    c.Charge.Quote.Model, c.Charge.Quote.Basis, c.Charge.Quote.CeilingUsd, c.Usage?.Basis)).ToArray()
        };
    }

    private bool HasUncertain => Charges.Values.Any(c => c.State == TaskChargeState.Uncertain && c.Charge.Quote.CeilingUsd > 0);

    public void SetLimit(string taskId, string expectedRoot, long revision, decimal? limit)
    {
        if (taskId != RootTaskId || expectedRoot != RootTaskId || revision != Revision)
            throw new InvalidOperationException("The root budget changed or is inherited. Reopen the root task to change it.");
        new MissionBudgetLimits(limit).Validate();
        var totals = View(taskId);
        if (limit < totals.CommittedUsd + totals.HeldUsd || (limit is null && totals.HeldUsd > 0))
            throw new InvalidOperationException("This change would remove funds that are already committed or held.");
        LimitUsd = limit;
        LastHold = null;
        Revision = checked(Revision + 1);
    }

    public string? CheckAdmission(string taskId, Guid attempt, TaskModelQuote? quote)
    {
        if (attempt == Guid.Empty || Charges.ContainsKey(attempt)) return "This physical attempt was already claimed or has no identity.";
        if (quote is null || quote.CeilingUsd < 0) return "This route has no verified maximum provider charge.";
        if (quote.CeilingUsd > 0 && HasUncertain) return "A previous provider charge needs reconciliation before another paid call.";
        return quote.CeilingUsd > View(taskId).RemainingUsd ? "The maximum provider charge exceeds the remaining task budget." : null;
    }

    public void AccountCeiling(string taskId, string expectedRoot, long revision, Guid attempt)
    {
        if (taskId != RootTaskId || expectedRoot != RootTaskId || revision != Revision)
            throw new InvalidOperationException("Refresh the root task before accounting for this provider charge.");
        if (!Charges.TryGetValue(attempt, out var entry) || entry.State != TaskChargeState.Uncertain || entry.Charge.Quote.CeilingUsd <= 0)
            throw new InvalidOperationException("This provider charge is no longer awaiting reconciliation.");
        Charges[attempt] = entry with { State = TaskChargeState.AccountedCeiling };
        Revision = checked(Revision + 1);
        LastHold = null;
        LastSettingOperation = null;
    }

    public void Record(TaskModelCharge charge, TaskModelUsage? reported)
    {
        if (!Charges.TryGetValue(charge.Attempt, out var entry) || entry.Charge != charge)
            throw new InvalidOperationException("The charge does not belong to this task budget.");
        if (entry.State == TaskChargeState.AccountedCeiling && reported?.CostUsd is null) return;
        if (entry.State == TaskChargeState.Settled)
        {
            if (reported?.CostUsd is not null && reported != entry.Usage) throw new InvalidOperationException("Conflicting provider charge evidence.");
            return;
        }
        if (entry.State == TaskChargeState.Unspent) throw new InvalidOperationException("This attempt was released before dispatch.");
        if (reported is { CostUsd: < 0 } or { InputTokens: < 0 } or { OutputTokens: < 0 })
            throw new InvalidOperationException("Invalid provider usage.");
        Charges[charge.Attempt] = entry with { State = reported?.CostUsd is null ? TaskChargeState.Uncertain : TaskChargeState.Settled, Usage = reported ?? entry.Usage };
        LastHold = reported?.CostUsd > charge.Quote.CeilingUsd ? "The provider reported more than its reviewed ceiling. Inspect this charge." : null;
    }
}
