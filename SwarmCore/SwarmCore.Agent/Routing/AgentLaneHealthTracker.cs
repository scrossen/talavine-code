using System.Collections.Concurrent;

namespace SwarmCore.Agent.Routing;

/// <summary>
/// Remembers routes/lanes that failed (missing/signed-out CLI, quota, auth, network) so
/// multi-lane orchestration skips them for a cooldown instead of paying a failed attempt on
/// every turn. Process-local; a successful turn clears the mark.
/// </summary>
public sealed class AgentLaneHealthTracker(TimeProvider? time = null)
{
    private readonly ConcurrentDictionary<string, (DateTimeOffset Until, string Reason)> _unavailable =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public void MarkUnavailable(string laneKey, string reason, TimeSpan cooldown, string? scope = null)
    {
        if (cooldown <= TimeSpan.Zero || string.IsNullOrWhiteSpace(laneKey)) return;
        _unavailable[Key(scope, laneKey)] = (_time.GetUtcNow() + cooldown, reason);
    }

    public void Clear(string laneKey, string? scope = null)
    {
        if (string.IsNullOrWhiteSpace(laneKey)) return;
        _unavailable.TryRemove(Key(scope, laneKey), out _);
    }

    public bool IsUnavailable(string laneKey, out string reason, string? scope = null)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(laneKey)) return false;
        var key = Key(scope, laneKey);
        if (!_unavailable.TryGetValue(key, out var entry)) return false;
        if (entry.Until <= _time.GetUtcNow())
        {
            _unavailable.TryRemove(key, out _);
            return false;
        }
        var remaining = entry.Until - _time.GetUtcNow();
        reason = $"{entry.Reason} (retrying in {Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes))} min)";
        return true;
    }

    private const char ScopeSeparator = (char)0x1F;

    private static string Key(string? scope, string laneKey)
        => string.IsNullOrWhiteSpace(scope) ? laneKey.Trim() : scope.Trim() + ScopeSeparator + laneKey.Trim();
}
