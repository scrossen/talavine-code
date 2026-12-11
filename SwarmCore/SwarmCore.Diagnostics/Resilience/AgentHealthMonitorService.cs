using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace SwarmCore.Diagnostics.Resilience;

/// <summary>
/// Singleton service tracking agent and service health.
/// Maintains rolling window of metrics (last 100 executions per agent).
/// </summary>
public class AgentHealthMonitorService : IAgentHealthMonitor
{
    private readonly ConcurrentDictionary<string, AgentMetrics> _agentMetrics = new();
    private readonly ConcurrentDictionary<string, DateTime> _serviceHeartbeats = new();
    private readonly ILogger<AgentHealthMonitorService> _logger;

    private const int MaxExecutionHistory = 100;
    private const double DegradedThreshold = 0.80;
    private const double UnhealthyThreshold = 0.50;
    private static readonly TimeSpan ServiceHeartbeatTimeout = TimeSpan.FromMinutes(5);

    public event EventHandler<AgentHealthChangedEventArgs>? HealthChanged;

    public AgentHealthMonitorService(ILogger<AgentHealthMonitorService> logger)
    {
        _logger = logger;
    }

    public void RecordAgentExecution(string agentId, TimeSpan duration, bool success, string? error = null)
    {
        var metrics = _agentMetrics.GetOrAdd(agentId, _ => new AgentMetrics());

        var oldStatus = CalculateHealthStatus(metrics);

        lock (metrics.Lock)
        {
            metrics.Executions.Enqueue(new ExecutionRecord(DateTime.UtcNow, duration, success, error));
            while (metrics.Executions.Count > MaxExecutionHistory)
                metrics.Executions.Dequeue();

            if (!success)
            {
                metrics.LastError = DateTime.UtcNow;
                metrics.LastErrorMessage = error;
            }
        }

        var newStatus = CalculateHealthStatus(metrics);
        if (oldStatus != newStatus)
        {
            _logger.LogInformation(
                "Agent {AgentId} health changed: {Old} -> {New}",
                agentId, oldStatus, newStatus);

            HealthChanged?.Invoke(this, new AgentHealthChangedEventArgs
            {
                EntityId = agentId,
                OldStatus = oldStatus,
                NewStatus = newStatus
            });
        }
    }

    public void RecordServiceHeartbeat(string serviceName)
    {
        var hadPrevious = _serviceHeartbeats.TryGetValue(serviceName, out var previousBeat);
        _serviceHeartbeats[serviceName] = DateTime.UtcNow;

        // Check if service was previously unhealthy (no heartbeat for a while)
        if (hadPrevious && DateTime.UtcNow - previousBeat > ServiceHeartbeatTimeout)
        {
            _logger.LogInformation(
                "Service {Service} recovered — heartbeat received after {Gap}s gap",
                serviceName, (DateTime.UtcNow - previousBeat).TotalSeconds);

            HealthChanged?.Invoke(this, new AgentHealthChangedEventArgs
            {
                EntityId = serviceName,
                OldStatus = HealthStatus.Unhealthy,
                NewStatus = HealthStatus.Healthy
            });
        }
    }

    public AgentHealthReport GetHealthReport()
    {
        var agents = new Dictionary<string, AgentHealth>();
        foreach (var (agentId, metrics) in _agentMetrics)
        {
            agents[agentId] = BuildAgentHealth(agentId, metrics);
        }

        var services = new Dictionary<string, ServiceHealth>();
        foreach (var (serviceName, lastBeat) in _serviceHeartbeats)
        {
            var timeSince = DateTime.UtcNow - lastBeat;
            var status = timeSince <= ServiceHeartbeatTimeout ? HealthStatus.Healthy : HealthStatus.Unhealthy;
            services[serviceName] = new ServiceHealth(serviceName, status, lastBeat, timeSince);
        }

        var overallStatus = DetermineOverallStatus(agents.Values, services.Values);

        return new AgentHealthReport(DateTime.UtcNow, overallStatus, agents, services);
    }

    public AgentHealth? GetAgentHealth(string agentId)
    {
        return _agentMetrics.TryGetValue(agentId, out var metrics)
            ? BuildAgentHealth(agentId, metrics)
            : null;
    }

    public IReadOnlyList<string> GetUnhealthyAgents()
    {
        var unhealthy = new List<string>();
        foreach (var (agentId, metrics) in _agentMetrics)
        {
            var status = CalculateHealthStatus(metrics);
            if (status is HealthStatus.Unhealthy or HealthStatus.Degraded)
                unhealthy.Add(agentId);
        }
        return unhealthy;
    }

    private AgentHealth BuildAgentHealth(string agentId, AgentMetrics metrics)
    {
        lock (metrics.Lock)
        {
            var total = metrics.Executions.Count;
            var successful = metrics.Executions.Count(e => e.Success);
            var successRate = total > 0 ? (double)successful / total : 0;
            var avgTime = total > 0
                ? TimeSpan.FromMilliseconds(metrics.Executions.Average(e => e.Duration.TotalMilliseconds))
                : TimeSpan.Zero;
            var lastExecution = metrics.Executions.Count > 0
                ? metrics.Executions.Max(e => e.Timestamp)
                : (DateTime?)null;

            return new AgentHealth(
                agentId,
                CalculateHealthStatus(metrics),
                total,
                successful,
                successRate,
                avgTime,
                lastExecution,
                metrics.LastError,
                metrics.LastErrorMessage);
        }
    }

    private static HealthStatus CalculateHealthStatus(AgentMetrics metrics)
    {
        lock (metrics.Lock)
        {
            if (metrics.Executions.Count == 0)
                return HealthStatus.Unknown;

            var successRate = (double)metrics.Executions.Count(e => e.Success) / metrics.Executions.Count;

            return successRate switch
            {
                >= DegradedThreshold => HealthStatus.Healthy,
                >= UnhealthyThreshold => HealthStatus.Degraded,
                _ => HealthStatus.Unhealthy
            };
        }
    }

    private static HealthStatus DetermineOverallStatus(
        IEnumerable<AgentHealth> agents,
        IEnumerable<ServiceHealth> services)
    {
        var allStatuses = agents.Select(a => a.Status)
            .Concat(services.Select(s => s.Status))
            .ToList();

        if (allStatuses.Count == 0)
            return HealthStatus.Unknown;

        if (allStatuses.Any(s => s == HealthStatus.Unhealthy))
            return HealthStatus.Unhealthy;

        if (allStatuses.Any(s => s == HealthStatus.Degraded))
            return HealthStatus.Degraded;

        return HealthStatus.Healthy;
    }

    private record ExecutionRecord(DateTime Timestamp, TimeSpan Duration, bool Success, string? Error);

    private class AgentMetrics
    {
        public readonly object Lock = new();
        public Queue<ExecutionRecord> Executions { get; } = new();
        public DateTime? LastError { get; set; }
        public string? LastErrorMessage { get; set; }
    }
}
