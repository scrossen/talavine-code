using SwarmCore.Abstractions.Budgets;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.LlmRouting.ProviderPacks;
using SwarmCore.LlmRouting.ToolUse;

namespace SwarmCore.LlmRouting;

public partial class LlmRouter
{
    internal const string TaskBudgetHttpClient = "bounded-task-generation";
    internal static bool HasBoundedPhysicalTransport => PhysicalInvocationSlot.Value?.Attempt?.TaskCharge is not null;

    private static TaskModelQuote? QuoteTaskTransport(LlmModelSelection model, IToolUseProvider? toolTransport, LocalInferenceRoute? localProof, PhysicalAttempt attempt)
    {
        if (toolTransport is ILocalInferenceToolUseProvider && localProof?.Matches(model.Provider, model.Model) == true)
            return new(model.Provider, model.Model, "verified-local-inference", 0);
        if (toolTransport is not OpenAIStyleToolUseProvider transport || !transport.HasReviewedChargeBoundary(model.Provider, model.Model)
            || !ProviderPackCatalog.TryGet(model.Provider, out var pack)
            || !ProviderPackCatalog.TryGetModelFacts(model.Provider, model.Model, out var facts)
            || facts?.MaxContextTokens is not > 0 || facts.InputCostPer1K is not { } input || facts.OutputCostPer1K is not { } output)
            return null;

        // The pack context ceiling independently bounds both the complete serialized input and the completion.
        attempt.InputPrice = input;
        attempt.OutputPrice = output;
        return new(model.Provider, model.Model, pack!.Identity, (input + output) * facts.MaxContextTokens.Value / 1000m);
    }

    private static async Task StartTaskChargeAsync(CancellationToken ct)
    {
        var invocation = PhysicalInvocationSlot.Value;
        if ((invocation?.TaskBudget ?? TaskModelBudgetScope.Current) is not { } binding) return;
        if (invocation?.Attempt is not { } attempt || invocation.TaskBudget != binding)
        {
            throw new MissionBudgetExceededException("The request has no isolated physical model dispatch identity.");
        }
        if (attempt.TaskCharge is not null || attempt.Unmetered is not null) throw new MissionBudgetExceededException("This task already claimed the physical request.");
        attempt.TaskCharge = await binding.Store.AdmitChargeAsync(binding.TaskId, attempt.Id, attempt.TaskQuote, ct).ConfigureAwait(false);
        if (attempt.TaskCharge is null)
            attempt.Unmetered = await binding.Store.OpenUnmeteredAsync(binding.TaskId, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested && attempt.TaskCharge is { } unspent)
        {
            await binding.Store.ReleaseUnspentAsync(unspent, CancellationToken.None).ConfigureAwait(false);
            attempt.TaskClosed = true;
        }
        ct.ThrowIfCancellationRequested();
    }

    internal static string? PreparedBudgetPayload => PhysicalInvocationSlot.Value?.Attempt?.PreparedPayload;

    internal static async Task RecordPaidWireUsageAsync(string? wireModel, ChatUsage? measured, bool standardTier)
    {
        if (PhysicalInvocationSlot.Value is not { TaskBudget: { } owner, Attempt: { TaskCharge: { } charge, TaskClosed: false } attempt }
            || charge.Quote.CeilingUsd == 0) return;
        // The provider can return a dated snapshot for a requested alias. Both IDs must have separate
        // matching reviewed tariffs. Equal-priced models from unrelated families are not interchangeable.
        var reported = wireModel is { Length: > 0 and <= 160 } && wireModel.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            ? wireModel : null;
        var same = reported == charge.Quote.Model || (reported?.StartsWith(charge.Quote.Model + "-", StringComparison.Ordinal) == true
            && DateOnly.TryParseExact(reported[(charge.Quote.Model.Length + 1)..], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _));
        decimal? cost = null;
        var basis = "The provider did not report complete token usage.";
        if (measured is not null)
        {
            if (!standardTier) basis = "The provider reported a service tier outside the reviewed standard tariff.";
            else if (measured.CachedInputTokens > 0) basis = "Cached input was reported without a verified cached-token tariff.";
            else if (!same || !ProviderPackCatalog.TryGetModelFacts(charge.Quote.Provider, reported, out var tariff)
                || tariff!.InputCostPer1K != attempt.InputPrice || tariff.OutputCostPer1K != attempt.OutputPrice)
                basis = "The returned model has no matching verified tariff.";
            else
            {
                cost = (measured.InputTokens * attempt.InputPrice + measured.OutputTokens * attempt.OutputPrice) / 1000m;
                basis = "reported-tokens-at-reviewed-rate";
            }
        }
        var actual = new TaskModelUsage(cost, measured?.InputTokens, measured?.OutputTokens, basis) { ProviderReportedModel = reported };
        await owner.Store.RecordChargeAsync(charge, actual, CancellationToken.None).ConfigureAwait(false);
        attempt.PaidWireUsage = actual;
        attempt.TaskClosed = true;
    }

    private static void ApplyPaidWireUsage(LlmUsageRecord record)
    {
        var attempt = PhysicalInvocationSlot.Value?.Attempt;
        if (attempt?.Id != record.PhysicalCallId || attempt.PaidWireUsage is not { InputTokens: { } input, OutputTokens: { } output } usage) return;
        record.InputTokens = checked((int)input);
        record.OutputTokens = checked((int)output);
        record.TotalTokens = checked((int)(input + output));
        if (usage.CostUsd is { } cost) record.EstimatedCost = cost;
    }

    private static async Task ReleaseTaskBeforeTransportAsync()
    {
        if (PhysicalInvocationSlot.Value is { TaskBudget: { } owner, Attempt: { TaskCharge: { } charge, TaskClosed: false } attempt })
        {
            await owner.Store.ReleaseUnspentAsync(charge, CancellationToken.None).ConfigureAwait(false);
            attempt.TaskClosed = true;
        }
    }

    private static async Task EndTaskChargeAsync(PhysicalInvocation invocation, LlmUsageRecord? usage, bool complete)
    {
        if (invocation.TaskBudget is not { } owner || invocation.Attempt is not { TaskCharge: { } charge, TaskClosed: false } attempt) return;
        TaskModelUsage? actual = null;
        if (charge.Quote.CeilingUsd == 0)
            actual = new(0, complete ? usage?.InputTokens : null, complete ? usage?.OutputTokens : null, "verified-local-inference");
        await owner.Store.RecordChargeAsync(charge, actual, CancellationToken.None).ConfigureAwait(false);
        attempt.TaskClosed = true;
    }
}
