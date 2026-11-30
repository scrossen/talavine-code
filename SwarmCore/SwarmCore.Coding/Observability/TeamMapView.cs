using SwarmCore.Coding.Agents;

namespace SwarmCore.Coding.Observability;

public sealed record TeamMapNode(AgentRecord Agent, string? ParentAgentId, int Level, bool ContextOnly);
public sealed record TeamMapGroup(string RootId, IReadOnlyList<TeamMapNode> Nodes);
public sealed record TeamMapView(IReadOnlyList<TeamMapGroup> Groups, int Total, int Hidden)
{
    /// <summary>Only trusted spawn edges. Missing/cyclic parents stay visible without inventing dependencies.</summary>
    public static TeamMapView Build(IEnumerable<AgentRecord> records, bool showAll = false, int maximum = 200, string? query = null)
    {
        var all = records.GroupBy(a => a.Id, StringComparer.Ordinal).Select(g => g.OrderByDescending(a => a.UpdatedUtc).First())
            .OrderByDescending(a => a.UpdatedUtc).ToDictionary(a => a.Id, StringComparer.Ordinal);
        var children = all.Values.ToLookup(a => a.ParentId, StringComparer.Ordinal);
        var keep = all.Values.Where(a => (showAll || !a.IsTerminal || a.Handoff?.Attention is not null || a.Handoff?.State is AgentHandoffState.Pending or AgentHandoffState.Dispatching)
            && (string.IsNullOrWhiteSpace(query) || new[] { a.Title, a.Task, a.Model, a.Lane }.Any(v => v?.Contains(query, StringComparison.OrdinalIgnoreCase) == true))).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        var active = keep.ToHashSet(StringComparer.Ordinal);
        foreach (var id in active)
        {
            var cursor = all[id]; var seen = new HashSet<string>(StringComparer.Ordinal) { id };
            while (seen.Count <= 64 && all.TryGetValue(cursor.ParentId, out var parent) && parent.RootId == cursor.RootId && seen.Add(parent.Id))
            { keep.Add(parent.Id); cursor = parent; }
        }
        var ordered = new List<TeamMapNode>(); var visited = new HashSet<string>(StringComparer.Ordinal);
        void Walk(AgentRecord agent, string? parent, int level)
        {
            if (!visited.Add(agent.Id)) return;
            ordered.Add(new(agent, parent, level, !active.Contains(agent.Id)));
            if (level >= 12) return;
            foreach (var child in children[agent.Id].Where(a => a.RootId == agent.RootId && keep.Contains(a.Id)).OrderBy(a => a.CreatedUtc))
                Walk(child, agent.Id, level + 1);
        }
        foreach (var agent in all.Values.Where(a => keep.Contains(a.Id) && (!all.TryGetValue(a.ParentId, out var p) || p.RootId != a.RootId))) Walk(agent, null, 0);
        // Corrupt cycles and overdeep branches are rendered as detached roots, never dropped.
        foreach (var agent in all.Values.Where(a => keep.Contains(a.Id))) if (!visited.Contains(agent.Id)) Walk(agent, null, 0);
        var limit = Math.Clamp(maximum, 1, 500); var visible = ordered.Take(limit).ToArray();
        return new(visible.GroupBy(a => a.Agent.RootId, StringComparer.Ordinal).Select(g => new TeamMapGroup(g.Key, g.ToArray())).ToArray(), ordered.Count, Math.Max(0, ordered.Count - visible.Length));
    }

    public static string Status(AgentRecord agent) => agent.State switch
    {
        AgentState.Running => agent.RuntimeStatus?.Label ?? "Status unknown",
        AgentState.Idle => "Turn finished",
        AgentState.Queued => "Queued",
        AgentState.Interrupted => "Interrupted",
        AgentState.Cancelled => "Stopped",
        AgentState.Failed => "Failed",
        _ => "Status unknown"
    };
    public static string LocationLabel(Routing.CodingModelLocation location) => location switch
    { Routing.CodingModelLocation.ThisDevice => "On this device", Routing.CodingModelLocation.RemoteServer => "Network inference server",
      Routing.CodingModelLocation.Cloud => "Cloud model", _ => "Model location unconfirmed" };
    public static string Tone(AgentRecord a) => a.RuntimeStatus?.NeedsInputCount > 0 || a.Handoff?.Attention is not null ? "attention"
        : a.State == AgentState.Running && a.RuntimeStatus?.Activity == AgentActivity.Working ? "working"
        : a.State == AgentState.Failed ? "failed" : a.State == AgentState.Idle ? "finished" : "quiet";
}
