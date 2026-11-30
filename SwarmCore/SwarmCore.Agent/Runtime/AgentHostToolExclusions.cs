namespace SwarmCore.Agent.Runtime;

/// <summary>Host-owned tool restrictions applied before routing and again after tool discovery.</summary>
public sealed class AgentHostToolExclusions(IEnumerable<string> toolIds)
{
    public IReadOnlyCollection<string> ToolIds { get; } = toolIds.Distinct(StringComparer.Ordinal).ToArray();
    public IReadOnlyCollection<string> Combine(IReadOnlyCollection<string>? existing)
        => (existing ?? []).Concat(ToolIds).Distinct(StringComparer.Ordinal).ToArray();
}
