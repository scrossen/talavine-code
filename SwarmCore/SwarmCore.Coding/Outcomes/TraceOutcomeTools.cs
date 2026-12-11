using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Memory;

namespace SwarmCore.Coding.Outcomes;

/// <summary>
/// Opt-in tools for inspecting recorded failure/correction outcomes, marking a turn incorrect,
/// and triggering the outer-loop <see cref="TraceOutcomeReviewer"/>.
/// Deliberately NOT in <see cref="CodingToolRegistrar.CodingToolIds"/>.
/// </summary>
public static class TraceOutcomeTools
{
    public const string OwnerAgentId = "coding.outcomes";
    public const string ListToolId = "outcomes.list";
    public const string MarkTurnToolId = "outcomes.mark_turn";
    public const string ReviewToolId = "outcomes.review";

    public sealed class ListInput
    {
        [Description("If true, include already-reviewed outcomes. Default false (unreviewed only).")]
        public bool? IncludeReviewed { get; set; }

        [Description("Maximum records to return (1-50). Default 20.")]
        public int? Take { get; set; }
    }

    public sealed class MarkTurnInput
    {
        [Description("Short summary of what the turn attempted.")]
        public required string Summary { get; set; }

        [Description("What was wrong or what the user corrected.")]
        public required string Reason { get; set; }
    }

    public sealed class ReviewInput
    {
        [Description("Optional note; runs the outer-loop outcome reviewer to propose pending repo memory rules.")]
        public string? Note { get; set; }
    }

    public static IReadOnlyList<ToolDescriptor> Create(
        ITraceOutcomeStore store,
        ITraceOutcomeRecorder recorder,
        TraceOutcomeReviewer reviewer,
        Func<CancellationToken, ValueTask<string?>> repositoryRootAccessor,
        Func<string?> conversationIdAccessor)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(recorder);
        ArgumentNullException.ThrowIfNull(reviewer);
        ArgumentNullException.ThrowIfNull(repositoryRootAccessor);
        ArgumentNullException.ThrowIfNull(conversationIdAccessor);

        return
        [
            ToolDescriptor.Create<ListInput, IReadOnlyList<TraceOutcomeRecord>>(
                ListToolId,
                OwnerAgentId,
                "List recorded failure or correction trace outcomes for the current repository.",
                ToolCostClass.Cheap,
                ToolSideEffect.ReadOnly,
                async (input, ct) =>
                {
                    var root = await repositoryRootAccessor(ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(root)) return [];
                    var take = Math.Clamp(input.Take ?? 20, 1, 50);
                    return input.IncludeReviewed == true
                        ? await store.ListRecentAsync(root, take, ct).ConfigureAwait(false)
                        : await store.ListUnreviewedAsync(root, take, ct).ConfigureAwait(false);
                },
                keywords: ["outcomes", "traces", "failures", "retrospective"]),

            ToolDescriptor.Create<MarkTurnInput, object>(
                MarkTurnToolId,
                OwnerAgentId,
                "Record that an agent turn produced an incorrect or unwanted outcome for later outer-loop review.",
                ToolCostClass.Cheap,
                ToolSideEffect.WritesLocal,
                async (input, ct) =>
                {
                    var root = await repositoryRootAccessor(ct).ConfigureAwait(false);
                    var convId = conversationIdAccessor();
                    if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(convId))
                        return new { ok = false, message = "Active repository and conversation are required." };
                    await recorder.RecordAsync(new TraceOutcomeInput(
                        root, convId, TraceOutcomeKind.UserMarkedIncorrect,
                        input.Summary ?? string.Empty, input.Reason ?? string.Empty), ct).ConfigureAwait(false);
                    return new { ok = true, message = "Outcome recorded for review." };
                },
                keywords: ["outcomes", "feedback", "incorrect", "record"]),

            ToolDescriptor.Create<ReviewInput, TraceOutcomeReviewResult>(
                ReviewToolId,
                OwnerAgentId,
                "Review recent unreviewed failure/correction outcomes and create pending repository-memory rule proposals (never writes repo files directly).",
                ToolCostClass.Expensive,
                ToolSideEffect.WritesLocal,
                async (_, ct) =>
                {
                    var root = await repositoryRootAccessor(ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(root))
                        return new TraceOutcomeReviewResult(false, 0, 0, 0, [], "No active repository root.");
                    return await reviewer.ReviewAsync(root, conversationIdAccessor(), ct).ConfigureAwait(false);
                },
                keywords: ["outcomes", "review", "memory", "proposals", "rules"]),
        ];
    }
}

public sealed class TraceOutcomeToolRegistration(
    ICapabilityCatalog catalog,
    ITraceOutcomeStore store,
    ITraceOutcomeRecorder recorder,
    TraceOutcomeReviewer reviewer,
    ICurrentTurnContextAccessor turnContext,
    ActiveCodingWorkspaces workspaces,
    ICodingWorkspaceResolver? workspaceResolver = null) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var descriptor in TraceOutcomeTools.Create(
                     store,
                     recorder,
                     reviewer,
                     async ct =>
                     {
                         var conv = turnContext.Current?.ConversationId;
                         if (!string.IsNullOrWhiteSpace(conv) && workspaces.Get(conv) is { } active)
                             return active.RepositoryRoot;
                         if (!string.IsNullOrWhiteSpace(turnContext.Current?.WorkspaceRoot))
                             return turnContext.Current.WorkspaceRoot;
                         return workspaceResolver is not null
                             ? (await workspaceResolver.ResolveAsync(conv ?? "", ct).ConfigureAwait(false))?.RepositoryRoot
                             : null;
                     },
                     () => turnContext.Current?.ConversationId))
        {
            catalog.Register(descriptor);
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public static class TraceOutcomeServiceCollectionExtensions
{
    public static IServiceCollection AddSwarmCoreTraceOutcomes(this IServiceCollection services, TraceOutcomeOptions? options = null)
    {
        if (options is not null) services.TryAddSingleton(options);
        else services.TryAddSingleton<TraceOutcomeOptions>();

        services.TryAddSingleton<ITraceOutcomeStore>(sp =>
            new InMemoryTraceOutcomeStore(sp.GetService<TraceOutcomeOptions>(), sp.GetService<TimeProvider>()));
        services.TryAddSingleton<ITraceOutcomeRecorder>(sp =>
            new TraceOutcomeRecorder(sp.GetRequiredService<ITraceOutcomeStore>(), sp.GetService<TimeProvider>()));
        services.TryAddSingleton(sp => new TraceOutcomeReviewer(
            sp.GetRequiredService<ITraceOutcomeStore>(),
            sp.GetRequiredService<IRepoMemoryProposalStore>(),
            sp.GetService<ITraceOutcomeProposalModel>(),
            sp.GetService<RepoMemoryOptions>(),
            sp.GetService<TraceOutcomeOptions>()));

        if (!services.Any(d => d.ImplementationType == typeof(TraceOutcomeToolRegistration)))
            services.AddHostedService<TraceOutcomeToolRegistration>();

        return services;
    }
}
