namespace SwarmCore.Coding.Routing;

/// <summary>Shared per-turn selection and retry rules. Hosts supply user intent.</summary>
public static class CodingRoutingPolicy
{
    public static bool CanHandOff(CodingTurnRequest request, bool configured)
        => !request.SelectionPinned && !request.RequireSelectedRoute && (request.AllowHandOff ?? configured);

    // Lane names and descriptions are presentation metadata, not new execution routes.
    // Model IDs remain case-sensitive because compatible servers may distinguish them.
    public static bool WasAttempted(CodingLane candidate, IEnumerable<CodingLane> tried)
        => tried.Any(previous => previous.Name.Equals(candidate.Name, StringComparison.OrdinalIgnoreCase)
            || previous.Provider.Equals(candidate.Provider, StringComparison.OrdinalIgnoreCase)
                && previous.Model.Equals(candidate.Model, StringComparison.Ordinal));

    public static bool StopsOnRefusal(CodingTurnRequest request, LaneOutcomeKind outcome)
        => request.StopOnRefusal && outcome is LaneOutcomeKind.Refused or LaneOutcomeKind.PartialRefusal;

    /// <summary>
    /// The lanes a hand-off may continue on, in order:
    /// on refusal (<see cref="LaneOutcomeKind.Refused"/> or <see cref="LaneOutcomeKind.PartialRefusal"/>),
    /// try other standard cloud/subscription models first (preferring a different provider family from the
    /// refusing lane so a task is retried on stronger alternatives first), then cloud reduced-refusal
    /// lanes, then on-device abliterated/uncensored models as the final option before giving up.
    /// </summary>
    public static IEnumerable<CodingLane> HandOffCandidates(IEnumerable<CodingLane> lanes, IReadOnlyList<CodingLane> tried, LaneOutcomeKind outcome,
        bool preferLocalFallbacks = false)
    {
        var untried = lanes.Where(l => !WasAttempted(l, tried));
        if (preferLocalFallbacks && outcome is LaneOutcomeKind.RouteUnavailable or LaneOutcomeKind.Exhausted or LaneOutcomeKind.Stuck or LaneOutcomeKind.Failed)
            return untried.OrderByDescending(l => l.ModelLocation == CodingModelLocation.ThisDevice)
                .ThenByDescending(l => l.ModelLocation == CodingModelLocation.ThisDevice && l.PreferOnDecline);
        if (outcome is not (LaneOutcomeKind.Refused or LaneOutcomeKind.PartialRefusal))
            return untried;

        return untried.OrderBy(RefusalTier);
    }

    /// <summary>
    /// True when an untried reduced-refusal (abliterated/uncensored) lane remains available as the final
    /// backstop after standard models refused.
    /// </summary>
    public static bool HasUntriedFinalDeclineFallback(IEnumerable<CodingLane> lanes, IReadOnlyList<CodingLane> tried)
        => lanes.Any(l => l.PreferOnDecline && !WasAttempted(l, tried));

    private static int RefusalTier(CodingLane lane) => (lane.PreferOnDecline, lane.ModelLocation == CodingModelLocation.ThisDevice) switch
    {
        // 0: Other standard cloud/subscription models first (try frontier models until one accepts)
        (false, false) => 0,
        // 1: Cloud reduced-refusal models (e.g. Venice uncensored) after standard cloud models
        (true, false) => 1,
        // 2: Local abliterated / uncensored models as the final refusal option
        (true, true) => 2,
        // 3: Ordinary local models only if no reduced-refusal option succeeded
        (false, true) => 3,
    };
}
