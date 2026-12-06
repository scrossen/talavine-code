using SwarmCore.Agent.Routing;

namespace SwarmCore.Agent.Runtime;

/// <summary>Emitted before a lane's turn starts in <see cref="MultiLaneAgentTurnRunner"/>.</summary>
public sealed record AgentLaneSelected(string TurnId, AgentLane Lane, int Attempt) : TurnEvent(TurnId);

/// <summary>Emitted when <see cref="MultiLaneAgentTurnRunner"/> hands off a turn to another lane.</summary>
public sealed record AgentLaneHandOff(
    string TurnId,
    AgentLane From,
    AgentLane To,
    string Reason,
    AgentLaneOutcomeKind Outcome = AgentLaneOutcomeKind.Failed) : TurnEvent(TurnId);

/// <summary>Emitted when an unavailable or disabled lane is skipped without blocking the turn.</summary>
public sealed record AgentLaneSkipped(string TurnId, AgentLane Lane, string Reason) : TurnEvent(TurnId);

/// <summary>Emitted when every eligible lane declined or failed.</summary>
public sealed record AgentLanesExhausted(string TurnId, string Reason) : TurnEvent(TurnId);

/// <summary>Informational lane notice surfaced in chat activity.</summary>
public sealed record AgentLaneNotice(string TurnId, string Lane, string Message, string? Details = null) : TurnEvent(TurnId);
