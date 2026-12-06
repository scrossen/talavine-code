using SwarmCore.Agent.Runtime;

namespace SwarmCore.Agent.Routing;

/// <summary>
/// Supplies ordered candidate lanes for a general (non-coding-workspace) agent turn.
/// </summary>
public interface IAgentLaneSource
{
    ValueTask<AgentLaneSet> GetLanesAsync(AgentTurnRequest request, CancellationToken ct = default);
}
