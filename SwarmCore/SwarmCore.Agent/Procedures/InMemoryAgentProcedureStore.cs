using System.Collections.Concurrent;

namespace SwarmCore.Agent.Procedures;

/// <summary>
/// Thread-safe in-memory <see cref="IAgentProcedureStore"/> fallback for hosts or test containers
/// that do not supply a durable database/file procedure store.
/// </summary>
public sealed class InMemoryAgentProcedureStore : IAgentProcedureStore
{
    private readonly ConcurrentDictionary<AgentProcedureKey, AgentProcedureHistory> _entries = new();
    private readonly object _gate = new();

    public Task<AgentProcedureHistory?> GetAsync(AgentProcedureKey key, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _entries.TryGetValue(key, out var history);
        return Task.FromResult(history);
    }

    public Task<bool> CompareExchangeAsync(
        AgentProcedureKey key,
        long expectedVersion,
        AgentProcedureHistory replacement,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var currentVersion = _entries.TryGetValue(key, out var existing) ? existing.Version : 0;
            if (currentVersion != expectedVersion) return Task.FromResult(false);
            _entries[key] = replacement with { Version = expectedVersion + 1 };
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<AgentProcedureHistory>> ListAsync(
        string profileId,
        string agentId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var results = _entries.Values
            .Where(h => string.Equals(h.Key.ProfileId, profileId, StringComparison.Ordinal)
                        && string.Equals(h.Key.AgentId, agentId, StringComparison.Ordinal))
            .ToArray();
        return Task.FromResult<IReadOnlyList<AgentProcedureHistory>>(results);
    }
}
