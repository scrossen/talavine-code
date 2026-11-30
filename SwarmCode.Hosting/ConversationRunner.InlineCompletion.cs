using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.TaskControl;

namespace SwarmCode.Hosting;

public sealed partial class ConversationRunner
{
    internal sealed partial class OwnedTaskControl
    {
        public TaskInlineCompletions Completions { get; } = new();

        public async Task<InlineOutcome> GenerateAsync(InlineRequest request, CancellationToken ct)
        {
            using var admission = runner._runAdmission.TryEnterTurn();
            if (admission is null || recoveryHold is not null)
                return new("held", Reason: "The task owner is unavailable for completion.");
            using var scope = runner._services.CreateScope();
            async Task<InlineGenerationPlan?> ReadPlan(CancellationToken token)
            {
                var task = await SessionAsync(token).ConfigureAwait(false);
                if (!await TaskInlineCompletions.MayUseAsync(binding.Checkout, request.Document, token).ConfigureAwait(false)) return null;
                var prefs = _preferences.ReadForTaskControl();
                var (start, model) = Starting(task);
                var routes = runner.ReadRouteStatus(request.Route?.Lane ?? start, request.Route?.Model ?? model, prefs.HandOffOnRefusal);
                var selected = routes.StartingLane;
                if (selected is null || routes.StartingModel is not { Length: > 0 } selectedModel) return null;
                if (request.Route is { } exact && (selected.Name != exact.Lane || selected.Provider != exact.Provider ||
                    !routes.Options.Any(l => l.Name == exact.Lane && l.Provider == exact.Provider && l.Model == exact.Model)))
                    return null;
                // Model overrides only inherit artifact/location evidence when the provider and model actually match.
                var exactLane = routes.Options.FirstOrDefault(l => l.Provider == selected.Provider && l.Model == selectedModel && l.LocalInferenceRoute is not null);
                selected = exactLane is null ? selected with { Model = selectedModel } : exactLane with { Name = selected.Name };
                var fallback = prefs.HandOffOnRefusal && routes.Fallback.State == CodingRefusalFallbackState.Configured ? routes.Fallback.Lane : null;
                lock (runner._gate)
                    if (_closed || runner._disposed || runner._running || runner._queue.Count != 0) return null;
                token.ThrowIfCancellationRequested();
                return new(selected, fallback, task.LocalInferenceOnly, task.StartingPreferenceRevision, task.DestinationRevision, prefs.HandOffOnRefusal);
            }
            return await CodingInlineCompletion.GenerateAsync(scope.ServiceProvider, binding.TaskId, request.Document, ReadPlan, ct).ConfigureAwait(false);
        }
    }
}
