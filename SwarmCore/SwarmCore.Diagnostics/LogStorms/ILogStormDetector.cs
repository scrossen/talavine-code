using Microsoft.Extensions.Logging;

namespace SwarmCore.Diagnostics.LogStorms;

/// <summary>
/// Watches the stream of Warning+ log events for bursts of the same event
/// ("error storms"), suppresses the repeats so the activity log stays
/// readable, and announces each storm so a supervisor can hand it to a
/// repair agent.
/// <para>
/// This object sits <b>inside</b> the logging pipeline: <see cref="Observe"/>
/// runs on the thread that called <c>ILogger.Log</c>, and the events fire on
/// that same thread. Implementations must never log, and handlers must only
/// enqueue and return.
/// </para>
/// </summary>
public interface ILogStormDetector
{
    LogStormOptions Options { get; }

    /// <summary>
    /// Count one event and decide whether the caller should record it.
    /// Cheap and lock-scoped; safe to call for every log event.
    /// </summary>
    LogStormObservation Observe(
        LogLevel level,
        string category,
        string message,
        string? exceptionText,
        DateTime? timestampUtc = null);

    /// <summary>
    /// Ends storms that have gone quiet. Also runs opportunistically inside
    /// <see cref="Observe"/>, but a host should call it on a timer so a storm
    /// whose source stopped entirely is still closed out.
    /// </summary>
    void Sweep();

    IReadOnlyList<LogStormIncident> ActiveIncidents { get; }

    /// <summary>Ended storms, newest first.</summary>
    IReadOnlyList<LogStormIncident> RecentIncidents { get; }

    LogStormIncident? Find(string id);

    void SetRepairStatus(string id, LogStormRepairState state, string? summary);

    /// <summary>Raised once when a fingerprint crosses the storm threshold.</summary>
    event Action<LogStormIncident>? StormStarted;

    /// <summary>Raised once when an active storm has been quiet for the configured period.</summary>
    event Action<LogStormIncident>? StormEnded;
}
