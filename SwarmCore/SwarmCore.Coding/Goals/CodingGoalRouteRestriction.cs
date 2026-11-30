using SwarmCore.Coding.Routing;
using SwarmCore.Agent.Continual;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.Coding.Goals;

/// <summary>A host-selected exact route. This seam can restrict routing, never change tool or user authority.</summary>
public sealed record CodingGoalRouteRestriction(string Provider, string Model)
{
    /// <summary>Only a host resolving an actual configured or explicitly selected route may assert Profile/User.</summary>
    public LlmOverrideProvenance AcceptanceProvenance { get; init; } = LlmOverrideProvenance.Policy;
    public bool UseProviderInvocationBudget { get; init; }
}

public interface ICodingGoalRouteRestriction
{
    Task<CodingGoalRouteRestriction?> ResolveAsync(CodingTurnRequest request, CancellationToken ct = default);
}

public static class CodingGoalRouteRestrictionPolicy
{
    /// <summary>The engine's temporary selected lane is not a configured lane. Restore only its
    /// exact saved goal route; current named lanes, provider choices and changed models retain priority.</summary>
    public static CodingTurnRequest RestoreSavedRoute(CodingTurnRequest request, ContinualObjectiveSnapshot goal)
    {
        if (!string.Equals(request.LaneName, CodingTurnOrchestrator.SelectedRouteLane, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(request.RouteProvider) || !string.IsNullOrWhiteSpace(request.RouteModel)
            || !string.IsNullOrWhiteSpace(request.ModelOverride)
                && !string.Equals(request.ModelOverride, goal.Model, StringComparison.Ordinal)) return request;
        if (string.IsNullOrWhiteSpace(goal.Provider) || string.IsNullOrWhiteSpace(goal.Model))
            throw new InvalidOperationException("The saved goal's AI route is incomplete. Choose its provider and model explicitly before continuing; no alternate provider was selected.");
        return Apply(request, new(goal.Provider, goal.Model));
    }

    public static CodingTurnRequest Apply(CodingTurnRequest request, CodingGoalRouteRestriction restriction)
    {
        if (string.IsNullOrWhiteSpace(restriction.Provider) || string.IsNullOrWhiteSpace(restriction.Model))
            throw new InvalidOperationException("The goal's required AI route is unavailable. No alternate provider was selected.");
        return request with { LaneName = null, RouteProvider = restriction.Provider, RouteModel = restriction.Model,
            ModelOverride = restriction.Model, RequireSelectedRoute = true, DisableRouteFallback = true,
            AllowHandOff = false, StopOnRefusal = true };
    }
}
