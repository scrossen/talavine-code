using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Routing;

namespace SwarmCode.Hosting;

public enum CodingRefusalFallbackState { Unchecked, Off, NotPreferred, NotConfigured, Unavailable, Configured }

public sealed record CodingRefusalFallback(CodingRefusalFallbackState State, string Explanation,
    CodingLane? Lane = null, string? ArtifactDigest = null, string? ClassificationEvidence = null,
    DateTimeOffset? InventoryCheckedAt = null, CodingLane? EarlierRoute = null)
{
    internal static CodingRefusalFallback NotConfigured { get; } =
        new(CodingRefusalFallbackState.NotConfigured, "No abliterated model appears in the preferred fallback routes.");

    internal static CodingRefusalFallback Unchecked { get; } =
        new(CodingRefusalFallbackState.Unchecked, "Fallback inventory is unavailable for this workspace.");

    internal static CodingRefusalFallback? WhenOff(CodingLaneSet lanes, bool handOffEnabled)
        => !handOffEnabled ? new(CodingRefusalFallbackState.Off, "Model handoff is off in your settings.")
            : lanes.MaxLanesPerRequest <= 1 ? new(CodingRefusalFallbackState.Off, "The lane limit allows only the starting model.")
            : null;
}

public sealed record CodingRouteDisplayName(string LaneName, string ProviderId, string Label);

public sealed record CodingRouteStatusSnapshot(CodingLane? StartingLane, string? StartingModel,
    CodingRefusalFallback Fallback, AgentModelRoute? SelectedRoute, bool IsRunning,
    IReadOnlyList<AgentModelRoute> RouteHistory, bool HasRun, decimal? ReportedCostUsd,
    AgentModelRoute? ReportedRoute = null)
{
    internal IReadOnlyList<CodingLane> Options { get; init; } = [];
    public IReadOnlyList<CodingRouteDisplayName> DisplayNames { get; init; } = [];
}

public sealed partial class ConversationRunner
{
    private string? _selectedRouteExecutionId;
    private AgentModelRoute? _lastProviderReportedRoute;

    /// <summary>Read existing configuration and recorded lane events from this runner's own workspace.</summary>
    public CodingRouteStatusSnapshot ReadRouteStatus(string? startingLane, string? startingModel, bool handOffEnabled)
    {
        using var scope = _services.CreateScope();
        var source = scope.ServiceProvider.GetService<ICodingLaneSource>();
        var (lanes, fallback) = source is OllamaCodingLaneSource ollama
            ? ollama.ReadRouteOptions(startingLane, startingModel, handOffEnabled)
            : ReadOtherSource(source, handOffEnabled);
        var selected = lanes.Resolve(startingLane);
        var model = string.IsNullOrWhiteSpace(startingModel) ? selected?.Model : startingModel;
        var displayNames = lanes.Lanes.Select(lane => new CodingRouteDisplayName(lane.Name, lane.Provider, lane.SelectionLabel)).ToArray();
        lock (_gate)
        {
            if (_editActivity is { } edit)
                return new(selected, model, fallback, edit.Selected, true, edit.Routes, true, null, edit.Reported)
                    { DisplayNames = displayNames, Options = lanes.Lanes };
            // Until the run records a choice, the previous job's route cannot describe the new request.
            var selectedRoute = !_running ? _observedModelRoutes.LastOrDefault()
                : _jobRequest is not null && _jobStarted is { } started
                    ? _observedModelRoutes.LastOrDefault(route => route.Provider is not null && route.ObservedUtc >= started)
                    : null;
            var hasRun = _jobStarted is not null && (!_running || _jobRequest is not null);
            var reported = hasRun && _jobStarted is { } jobStarted && _lastProviderReportedRoute is { } observed
                && observed.ObservedUtc >= jobStarted ? observed : null;
            return new(selected, model, fallback, selectedRoute, _running, _observedModelRoutes, hasRun,
                hasRun ? _reportedCost : null, reported) { DisplayNames = displayNames, Options = lanes.Lanes };
        }
    }

    // Usage for a reviewer, or an adapter without a matching turn start, does not identify the working route.
    private void ObserveRouteUsage(TurnUsageReported usage)
    {
        if (_selectedRouteExecutionId != usage.TurnId
            || _jobStarted is not { } started
            || _observedModelRoutes.LastOrDefault() is not { Provider: not null } selected
            || selected.ObservedUtc < started
            || string.IsNullOrWhiteSpace(usage.Provider)
            || !ModelResponseLearning.IsExactModel(usage.Model))
            return;

        var location = string.Equals(usage.Provider, selected.Provider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(usage.Model, selected.Model, StringComparison.Ordinal)
                ? selected.Location : CodingModelLocation.Unknown;
        _lastProviderReportedRoute = new(selected.Lane, usage.Provider, usage.Model, location, DateTime.UtcNow, "Provider-reported usage");
    }

    private static (CodingLaneSet, CodingRefusalFallback) ReadOtherSource(ICodingLaneSource? source, bool handOffEnabled)
    {
        var lanes = source?.GetLanes() ?? CodingLaneSet.Empty;
        return (lanes, CodingRefusalFallback.WhenOff(lanes, handOffEnabled) ?? CodingRefusalFallback.Unchecked);
    }
}
