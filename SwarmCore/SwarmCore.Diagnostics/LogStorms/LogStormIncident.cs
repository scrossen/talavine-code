using Microsoft.Extensions.Logging;

namespace SwarmCore.Diagnostics.LogStorms;

/// <summary>Tuning knobs for <see cref="LogStormDetector"/>.</summary>
public sealed record LogStormOptions
{
    /// <summary>Events below this level are never counted or suppressed.</summary>
    public LogLevel MinimumLevel { get; init; } = LogLevel.Warning;

    /// <summary>Sliding window over which repeats of one fingerprint are counted.</summary>
    public TimeSpan Window { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Repeats within <see cref="Window"/> that open a storm.</summary>
    public int Threshold { get; init; } = 20;

    /// <summary>
    /// Repeats required for errors that identify deterministic resource or data
    /// corruption failures. These failures need intervention before the generic
    /// storm threshold because ordinary retry backoff can keep each fingerprint
    /// below <see cref="Threshold"/> indefinitely.
    /// </summary>
    public int HighSignalThreshold { get; init; } = 3;

    /// <summary>Case-insensitive markers that use <see cref="HighSignalThreshold"/>.</summary>
    public IReadOnlyList<string> HighSignalMarkers { get; init; } =
    [
        "OutOfDeviceMemory",
        "out of memory",
        "out-of-memory",
        "failed to allocate",
        "SQLITE_CORRUPT",
        "database disk image is malformed",
    ];

    /// <summary>Silence after which an active storm is declared over.</summary>
    public TimeSpan QuietPeriod { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// While a storm is active, one representative event per interval is let
    /// through (annotated with the suppressed count) so the log never goes
    /// completely silent about an ongoing problem.
    /// </summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Raw sample messages retained per storm for the repair agent and the UI.</summary>
    public int MaxSamples { get; init; } = 3;

    /// <summary>Upper bound on distinct fingerprints tracked at once.</summary>
    public int MaxTrackedFingerprints { get; init; } = 512;

    /// <summary>Ended storms kept for the UI and the diagnostic tool.</summary>
    public int MaxRecentIncidents { get; init; } = 50;

    /// <summary>Characters of exception text retained per storm.</summary>
    public int MaxExceptionSampleLength { get; init; } = 4_000;

    public static LogStormOptions Default { get; } = new();
}

public enum LogStormStatus
{
    Active,
    Ended,
}

/// <summary>Where the supervisor is with a storm. Informational; the detector never acts on it.</summary>
public enum LogStormRepairState
{
    None,
    Queued,
    Running,
    Succeeded,
    Failed,
    Skipped,
}

/// <summary>
/// One burst of the same log event. Mutable fields are written only by the
/// detector (under its lock) and the supervisor (repair status); readers get
/// a consistent-enough snapshot for display and for building an agent goal.
/// </summary>
public sealed class LogStormIncident
{
    private readonly List<string> _samples;

    internal LogStormIncident(
        string fingerprint,
        LogLevel level,
        string category,
        string pattern,
        DateTime firstSeenUtc,
        DateTime lastSeenUtc,
        long count,
        IEnumerable<string> samples,
        string? exceptionSample)
    {
        Fingerprint = fingerprint;
        Id = LogStormFingerprint.ShortId(fingerprint);
        Level = level;
        Category = category;
        Pattern = pattern;
        FirstSeenUtc = firstSeenUtc;
        LastSeenUtc = lastSeenUtc;
        Count = count;
        _samples = samples.ToList();
        ExceptionSample = exceptionSample;
    }

    /// <summary>Short stable id derived from the fingerprint; the same storm recurring gets the same id.</summary>
    public string Id { get; }

    public string Fingerprint { get; }
    public LogLevel Level { get; }
    public string Category { get; }

    /// <summary>Normalized message (ids/numbers replaced), suitable for grouping and display.</summary>
    public string Pattern { get; }

    public DateTime FirstSeenUtc { get; }
    public DateTime LastSeenUtc { get; internal set; }
    public DateTime? EndedUtc { get; internal set; }
    public LogStormStatus Status => EndedUtc is null ? LogStormStatus.Active : LogStormStatus.Ended;

    /// <summary>Every matching event since the window that opened the storm.</summary>
    public long Count { get; internal set; }

    /// <summary>Events dropped from the in-memory log while the storm was active.</summary>
    public long SuppressedCount { get; internal set; }

    /// <summary>Raw messages (not normalized) captured early in the storm.</summary>
    public IReadOnlyList<string> Samples => _samples;

    /// <summary>First exception text seen with this storm, truncated.</summary>
    public string? ExceptionSample { get; internal set; }

    public LogStormRepairState RepairState { get; internal set; }
    public string? RepairSummary { get; internal set; }
    public DateTime? RepairUpdatedUtc { get; internal set; }

    internal DateTime NextHeartbeatUtc { get; set; }
    internal long SuppressedSinceHeartbeat { get; set; }

    public string ShortCategory
    {
        get
        {
            var lastDot = Category.LastIndexOf('.');
            return lastDot >= 0 && lastDot < Category.Length - 1
                ? Category[(lastDot + 1)..]
                : Category;
        }
    }

    /// <summary>Average rate over the storm's lifetime so far (or its whole life, once ended).</summary>
    public double EventsPerMinute(DateTime nowUtc)
    {
        var end = EndedUtc ?? (nowUtc > LastSeenUtc ? nowUtc : LastSeenUtc);
        var minutes = Math.Max((end - FirstSeenUtc).TotalMinutes, 1.0 / 60);
        return Count / minutes;
    }

    internal void AddSample(string message, int maxSamples)
    {
        if (_samples.Count < maxSamples && !string.IsNullOrWhiteSpace(message))
        {
            _samples.Add(message);
        }
    }
}

/// <summary>
/// What the detector decided about one event. <see cref="Suppress"/> means the
/// caller should not record the event; <see cref="Annotation"/> is a suffix to
/// append when the event is let through as a storm heartbeat or opener.
/// </summary>
public readonly record struct LogStormObservation(
    bool Suppress,
    string? Annotation,
    LogStormIncident? Incident)
{
    public static LogStormObservation PassThrough => default;
}
