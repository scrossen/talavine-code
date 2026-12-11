namespace SwarmCore.Diagnostics.Resilience;

/// <summary>
/// Health status of an agent or service.
/// </summary>
public enum HealthStatus
{
    /// <summary>Greater than 80% success rate</summary>
    Healthy,

    /// <summary>50-80% success rate</summary>
    Degraded,

    /// <summary>Less than 50% success rate or no heartbeat</summary>
    Unhealthy,

    /// <summary>No data available</summary>
    Unknown
}

/// <summary>
/// Health metrics for a single agent.
/// </summary>
public record AgentHealth(
    string AgentId,
    HealthStatus Status,
    int TotalExecutions,
    int SuccessfulExecutions,
    double SuccessRate,
    TimeSpan AverageExecutionTime,
    DateTime? LastExecution,
    DateTime? LastError,
    string? LastErrorMessage);

/// <summary>
/// Health metrics for a background service.
/// </summary>
public record ServiceHealth(
    string ServiceName,
    HealthStatus Status,
    DateTime? LastHeartbeat,
    TimeSpan? TimeSinceLastHeartbeat);

/// <summary>
/// Overall health report for the system.
/// </summary>
public record AgentHealthReport(
    DateTime GeneratedAt,
    HealthStatus OverallStatus,
    IReadOnlyDictionary<string, AgentHealth> Agents,
    IReadOnlyDictionary<string, ServiceHealth> Services);

/// <summary>
/// Event args for health status changes.
/// </summary>
public class AgentHealthChangedEventArgs : EventArgs
{
    public required string EntityId { get; init; }
    public required HealthStatus OldStatus { get; init; }
    public required HealthStatus NewStatus { get; init; }
}

/// <summary>
/// Tracks health metrics for all agents and background services.
/// Registered as Singleton.
/// </summary>
public interface IAgentHealthMonitor
{
    /// <summary>
    /// Record an agent execution (success or failure) for health tracking.
    /// </summary>
    void RecordAgentExecution(string agentId, TimeSpan duration, bool success, string? error = null);

    /// <summary>
    /// Record a heartbeat from a background service (proves it's alive).
    /// </summary>
    void RecordServiceHeartbeat(string serviceName);

    /// <summary>
    /// Get the full health report for all agents and services.
    /// </summary>
    AgentHealthReport GetHealthReport();

    /// <summary>
    /// Get health for a specific agent.
    /// </summary>
    AgentHealth? GetAgentHealth(string agentId);

    /// <summary>
    /// Get list of unhealthy agent IDs.
    /// </summary>
    IReadOnlyList<string> GetUnhealthyAgents();

    /// <summary>
    /// Fired when any agent or service's health status changes.
    /// </summary>
    event EventHandler<AgentHealthChangedEventArgs>? HealthChanged;
}
