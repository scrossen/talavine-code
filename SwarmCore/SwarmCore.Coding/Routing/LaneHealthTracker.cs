using SwarmCore.Agent.Routing;

namespace SwarmCore.Coding.Routing;

/// <summary>
/// Coding-lane facade over <see cref="AgentLaneHealthTracker"/> so coding and assistant
/// multi-lane turns share one process-wide cooldown table.
/// </summary>
public sealed class LaneHealthTracker
{
    private readonly AgentLaneHealthTracker _inner;

    public LaneHealthTracker(TimeProvider? time = null)
        => _inner = new AgentLaneHealthTracker(time);

    internal LaneHealthTracker(AgentLaneHealthTracker shared)
        => _inner = shared ?? throw new ArgumentNullException(nameof(shared));

    public void MarkUnavailable(string laneName, string reason, TimeSpan cooldown, string? scope = null)
        => _inner.MarkUnavailable(laneName, reason, cooldown, scope);

    public void Clear(string laneName, string? scope = null)
        => _inner.Clear(laneName, scope);

    /// <summary>True when the lane is cooling down in <paramref name="scope"/>; <paramref name="reason"/> explains why.</summary>
    public bool IsUnavailable(string laneName, out string reason, string? scope = null)
        => _inner.IsUnavailable(laneName, out reason, scope);
}
