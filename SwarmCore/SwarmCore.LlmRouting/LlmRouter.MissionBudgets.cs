using SwarmCore.Abstractions.Budgets;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.LlmRouting.ProviderPacks;
using SwarmCore.LlmRouting.Providers;
using System.Security.Cryptography;
using System.Text;

namespace SwarmCore.LlmRouting;

public partial class LlmRouter
{
    // The holder is created synchronously at each public call boundary. Updating
    // its attempt from an awaited helper therefore survives ExecutionContext restore.
    private static readonly AsyncLocal<PhysicalInvocation?> PhysicalInvocationSlot = new();
    private sealed class PhysicalInvocation : IAsyncDisposable
    {
        private readonly PhysicalInvocation? previous = PhysicalInvocationSlot.Value;
        public readonly MissionBudgetExecutionContext? Budget = MissionBudgetExecutionScope.Current;
        public readonly TaskModelBudgetBinding? TaskBudget = TaskModelBudgetScope.Current;
        public PhysicalAttempt? Attempt;
        public PhysicalInvocation() => PhysicalInvocationSlot.Value = this;
        public IDisposable Bind()
        {
            var prior = PhysicalInvocationSlot.Value;
            PhysicalInvocationSlot.Value = this;
            return new RestorePhysical(prior);
        }
        private sealed class RestorePhysical(PhysicalInvocation? prior) : IDisposable
        {
            public void Dispose() => PhysicalInvocationSlot.Value = prior;
        }
        public async ValueTask DisposeAsync()
        {
            try
            {
                await EndTaskChargeAsync(this, null, false).ConfigureAwait(false);
                if (Attempt is { Dispatched: false, Reserved: true } attempt && Budget is { } budget)
                    await budget.Ledger.ReleaseUnusedAsync(budget.ProfileId, budget.Reference, attempt.Id.ToString("N"), CancellationToken.None).ConfigureAwait(false);
            }
            finally { Attempt?.Unmetered?.Dispose(); PhysicalInvocationSlot.Value = previous; }
        }
    }
    private sealed class PhysicalAttempt
    {
        public Guid Id { get; } = Guid.NewGuid();
        public TaskModelQuote? TaskQuote;
        public string? PreparedPayload;
        public TaskModelCharge? TaskCharge;
        public bool TaskClosed;
        public TaskModelUsage? PaidWireUsage;
        public IDisposable? Unmetered;
        public bool Reserved;
        public bool Dispatched;
        public decimal? InputPrice;
        public decimal? OutputPrice;
        public bool PricesBoundCost;
        public string? ExternalImageOperationId;
    }

    private async Task ReservePhysicalAttemptAsync(LlmModelSelection model, Dictionary<string, object>? settings, int inputCount, bool embedding, IToolUseProvider? toolTransport, LocalInferenceRoute? proof)
    {
        var invocation = PhysicalInvocationSlot.Value;
        if (invocation is null)
        {
            if (MissionBudgetExecutionScope.Current is not null)
                throw new MissionBudgetExceededException("Physical call has no isolated invocation context.");
            return;
        }
        if (invocation.Attempt?.ExternalImageOperationId is not null) return;
        if (invocation.Attempt is { Dispatched: false, Reserved: true } unused && invocation.Budget is { } owner)
            await owner.Ledger.ReleaseUnusedAsync(owner.ProfileId, owner.Reference, unused.Id.ToString("N"), CancellationToken.None).ConfigureAwait(false);
        await EndTaskChargeAsync(invocation, null, false).ConfigureAwait(false);
        invocation.Attempt?.Unmetered?.Dispose();
        var attempt = new PhysicalAttempt();
        invocation.Attempt = attempt;
        if (invocation.TaskBudget is not null) attempt.TaskQuote = QuoteTaskTransport(model, toolTransport, proof, attempt);
        if (invocation.Budget is not { } budget) return;
        ProviderPackCatalog.TryGetModelFacts(model.Provider, model.Model, out var facts);
        // A context ceiling covers multimodal content, tool schemas and retry
        // expansion. Character/token heuristics are not admissible hard bounds.
        long? input = facts?.MaxContextTokens is > 0 ? checked((long)facts.MaxContextTokens.Value * inputCount) : null;
        long? output = embedding ? 0 : settings is not null && TryGetMaxTokens(settings) is > 0 and var cap ? cap : null;
        attempt.InputPrice = facts?.InputCostPer1K;
        attempt.OutputPrice = embedding ? 0 : facts?.OutputCostPer1K;
        // Cache creation can cost more than ordinary input; only a provider pack
        // that declares its listed prices bound every billed token may price the
        // reservation. Unknown tariff envelopes stay unknown instead of
        // borrowing a fallback price.
        attempt.PricesBoundCost = ProviderPackCatalog.ListedPricesBoundCost(model.Provider);
        var subscriptionPack = ReviewedSubscriptionZeroMarginalCostPack(_providerRegistry.GetProvider(model.Provider));
        var localRuntimeVersion = await ReviewedLocalRuntimeZeroCloudCostVersionAsync(model).ConfigureAwait(false);
        if (subscriptionPack is not null || localRuntimeVersion is not null)
        {
            // The owning subscription provider authenticates its subscription session
            // and strips API identities; a reviewed local adapter stays local. Cloud USD is zero;
            // unknown token bounds remain unknown and still fail any hard token limit.
            attempt.InputPrice = 0m;
            attempt.OutputPrice = 0m;
            attempt.PricesBoundCost = true;
        }
        decimal? cost = subscriptionPack is not null || localRuntimeVersion is not null ? 0m : attempt.PricesBoundCost
            && input.HasValue && output.HasValue && attempt.InputPrice.HasValue && attempt.OutputPrice.HasValue
            ? (input.Value * attempt.InputPrice.Value + output.Value * attempt.OutputPrice.Value) / 1000m : null;
        await budget.Ledger.ReserveAsync(budget.ProfileId, budget.Reference, budget.MissionId,
            attempt.Id.ToString("N"), new(cost, input, output, ToolCalls: 0, RuntimeMilliseconds: null),
            subscriptionPack is not null ? $"subscription-cli-zero-marginal-usd:{subscriptionPack.Identity}"
                : localRuntimeVersion is not null ? localRuntimeVersion
                : cost.HasValue ? $"provider-pack:{model.Provider}:{model.Model}:{attempt.InputPrice}:{attempt.OutputPrice}" : null,
            CancellationToken.None).ConfigureAwait(false);
        attempt.Reserved = true;
    }

    internal static ProviderPackDocument? ReviewedSubscriptionZeroMarginalCostPack(ILlmProvider? provider)
        => provider is SubscriptionCliLlmProviderBase
            && ProviderPackCatalog.TryGet(provider.ProviderName, out var pack) && pack?.SubscriptionCli is not null
                ? pack : null;

    private async Task<string?> ReviewedLocalRuntimeZeroCloudCostVersionAsync(LlmModelSelection model)
    {
        var settings = await _settingsProvider.GetProviderSettingsAsync(model.Provider).ConfigureAwait(false);
        return IsReviewedZeroCloudLocalRuntime(_providerRegistry.GetProvider(model.Provider), model.Model, settings)
            ? "reviewed-local-runtime-zero-cloud-usd/v1:" + model.Provider + ":" + model.Model : null;
    }

    internal static bool IsReviewedZeroCloudLocalRuntime(ILlmProvider? provider, string model, LlmProviderSettings? settings)
        => provider is OllamaLlmProvider or LMStudioLlmProvider
            && settings?.IsLocalProvider == true
            && LlmProviderLocalityPolicy.IsTrustedLocalRoute(provider.ProviderName, model, settings);

    private static Guid CurrentPhysicalCallId => PhysicalInvocationSlot.Value?.Attempt?.Id ?? Guid.NewGuid();
    private static bool HasMissionPhysicalBudget => PhysicalInvocationSlot.Value?.Budget is not null;

    private async Task SettlePhysicalAttemptAsync(LlmUsageRecord record, bool durable, bool complete)
    {
        var invocation = PhysicalInvocationSlot.Value;
        if (invocation?.Attempt?.Id == record.PhysicalCallId)
            await EndTaskChargeAsync(invocation, record, complete).ConfigureAwait(false);
        if (invocation?.Budget is not { } budget || invocation.Attempt is not { Reserved: true, Dispatched: true } attempt
            || attempt.Id != record.PhysicalCallId) return;
        if (attempt.ExternalImageOperationId is not null) return; // The durable owning host settles its manual image lease.
        decimal? cost = record.ActualCost;
        if (attempt.TaskCharge is { Quote.CeilingUsd: > 0 }) cost = attempt.PaidWireUsage?.CostUsd;
        else if (!cost.HasValue && attempt.PricesBoundCost && attempt.InputPrice.HasValue && attempt.OutputPrice.HasValue)
            cost = (record.InputTokens * attempt.InputPrice.Value + record.OutputTokens * attempt.OutputPrice.Value) / 1000m;
        await budget.Ledger.SettleAsync(budget.ProfileId, budget.Reference, attempt.Id.ToString("N"),
            new(cost, complete ? record.InputTokens : null, complete ? record.OutputTokens : null, 0, record.ResponseTimeMs),
            durable && complete, record.UsageId?.ToString(), CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task AdoptImagePreReservationAsync(LlmImageGenerationRequest request, LlmModelSelection selection)
    {
        if (ImagePreReservedBudgetScope.Current is not { } handoff) return;
        var invocation = PhysicalInvocationSlot.Value;
        var owner = invocation?.Budget;
        if (owner is null || !ReferenceEquals(owner.Ledger, handoff.Owner.Ledger)
            || owner.ProfileId != handoff.Owner.ProfileId || owner.MissionId != handoff.Owner.MissionId || owner.Reference != handoff.Owner.Reference
            || !string.Equals(handoff.Provider, selection.Provider, StringComparison.OrdinalIgnoreCase) || handoff.Model != selection.Model
            || handoff.AspectRatio != request.AspectRatio || handoff.OperationId.Length is < 1 or > 256
            || handoff.PromptSha256 != Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Prompt))).ToLowerInvariant())
            throw new MissionBudgetExceededException("The pre-reserved image authority does not match this exact request and mission.");
        var quote = handoff.PriceQuote; var age = DateTime.UtcNow - quote.ObservedAtUtc;
        if (!string.Equals(quote.Provider, selection.Provider, StringComparison.OrdinalIgnoreCase) || quote.Model != selection.Model
            || quote.UpperBoundUsd < 0 || age < TimeSpan.Zero || age > TimeSpan.FromMinutes(10) || quote.PriceVersion.Length != 64)
            throw new MissionBudgetExceededException("The pre-reserved image price quote is missing, stale or foreign.");
        var account = await owner.Ledger.ReadAsync(owner.ProfileId, owner.Reference, CancellationToken.None).ConfigureAwait(false);
        var reservation = account?.Reservations.SingleOrDefault(r => r.OperationId == handoff.OperationId);
        if (account is null || account.ProfileId != owner.ProfileId || account.Reference != owner.Reference
            || !account.Members.Contains(owner.MissionId) || reservation is null || reservation.MissionId != owner.MissionId
            || reservation.State != MissionBudgetReservationState.Dispatched || reservation.Estimate.CostUsd is not > 0
            || reservation.Estimate.CostUsd < quote.UpperBoundUsd || reservation.PriceVersion != quote.PriceVersion)
            throw new MissionBudgetExceededException("The exact durable image reservation is not dispatched, funded and owned by this mission.");
        if (!handoff.TryClaimForPhysicalCall()) throw new MissionBudgetExceededException("The image budget handoff was already used; no automatic replay is allowed.");
        invocation!.Attempt = new PhysicalAttempt { Reserved = true, Dispatched = true, ExternalImageOperationId = handoff.OperationId };
    }
}
