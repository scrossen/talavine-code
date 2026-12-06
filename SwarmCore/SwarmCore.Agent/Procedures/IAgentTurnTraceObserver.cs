using System.Text.Json.Nodes;
using SwarmCore.Agent.Catalog;

namespace SwarmCore.Agent.Procedures;

/// <summary>Sanitized record of one dispatched tool call observed during an agent turn.</summary>
public sealed record AgentObservedToolCall(
    string ToolId,
    ToolSideEffect? SideEffect,
    JsonObject Arguments,
    string Result,
    bool IsError,
    bool WasDispatched,
    bool PermissionDeniedByUser);

/// <summary>Completed turn trace emitted passively to learned-procedure observers (e.g. Crystal).</summary>
public sealed record AgentTurnTrace(
    string ConversationId,
    string? ScopeRoot,
    string UserPrompt,
    IReadOnlyList<AgentObservedToolCall> ToolCalls,
    string FinalAnswer,
    bool Succeeded,
    bool UserDeniedAnyTool);

/// <summary>
/// Optional passive observer notified when an agent turn completes successfully.
/// Implementations must be non-blocking and never throw into turn execution.
/// </summary>
public interface IAgentTurnTraceObserver
{
    void RecordCompletedTurn(AgentTurnTrace trace);
}
