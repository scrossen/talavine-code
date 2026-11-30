namespace SwarmCore.Agent.Runtime;

/// <summary>Only canonical host events can establish that an interrupted turn has no unresolved physical call.</summary>
public static class AgentToolCallSettlementPolicy
{
    public static bool IsSettled(IReadOnlyList<TurnEvent> events)
    {
        var pending = new HashSet<(string Turn, string Call)>();
        var startedCount = 0;
        foreach (var item in events)
        {
            if (item is ToolCallStarted started)
            {
                startedCount++;
                if (!pending.Add((started.TurnId, started.ToolCallId))) return false;
            }
            if (item is ToolCallCompleted completed
                && (!pending.Remove((completed.TurnId, completed.ToolCallId)) || completed.IsError && completed.WasDispatched)) return false;
        }
        return startedCount > 0 && pending.Count == 0;
    }
}
