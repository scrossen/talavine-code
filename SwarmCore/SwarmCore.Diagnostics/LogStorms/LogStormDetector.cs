using Microsoft.Extensions.Logging;

namespace SwarmCore.Diagnostics.LogStorms;

/// <summary>
/// Default <see cref="ILogStormDetector"/>: a per-fingerprint sliding-window
/// counter with storm suppression and heartbeat pass-through.
/// <para>
/// Deliberately dependency-free (no ILogger, no DI) so the desktop host can
/// construct it before the logging pipeline exists and feed it from a
/// logger provider. All state lives behind one lock; the work per event is a
/// fingerprint computation and a dictionary lookup.
/// </para>
/// </summary>
public sealed class LogStormDetector : ILogStormDetector
{
    private static readonly TimeSpan OpportunisticSweepInterval = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private readonly Func<DateTime> _utcNow;
    private readonly Dictionary<string, Tracker> _trackers = new(StringComparer.Ordinal);
    private readonly LinkedList<LogStormIncident> _recent = new();
    private DateTime _lastSweepUtc = DateTime.MinValue;

    public LogStormDetector()
        : this(LogStormOptions.Default, static () => DateTime.UtcNow)
    {
    }

    public LogStormDetector(LogStormOptions options)
        : this(options, static () => DateTime.UtcNow)
    {
    }

    public LogStormDetector(LogStormOptions options, Func<DateTime> utcNow)
    {
        Options = options ?? throw new ArgumentNullException(nameof(options));
        _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
    }

    public LogStormOptions Options { get; }

    public event Action<LogStormIncident>? StormStarted;
    public event Action<LogStormIncident>? StormEnded;

    public IReadOnlyList<LogStormIncident> ActiveIncidents
    {
        get
        {
            lock (_gate)
            {
                return _trackers.Values
                    .Where(tracker => tracker.Active is not null)
                    .Select(tracker => tracker.Active!)
                    .OrderByDescending(incident => incident.Count)
                    .ToList();
            }
        }
    }

    public IReadOnlyList<LogStormIncident> RecentIncidents
    {
        get
        {
            lock (_gate)
            {
                return _recent.ToList();
            }
        }
    }

    public LogStormIncident? Find(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        lock (_gate)
        {
            foreach (var tracker in _trackers.Values)
            {
                if (tracker.Active is { } active
                    && active.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                {
                    return active;
                }
            }

            return _recent.FirstOrDefault(incident =>
                incident.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void SetRepairStatus(string id, LogStormRepairState state, string? summary)
    {
        lock (_gate)
        {
            var incident = Find(id);
            if (incident is null)
            {
                return;
            }

            incident.RepairState = state;
            incident.RepairSummary = summary;
            incident.RepairUpdatedUtc = _utcNow();
        }
    }

    public LogStormObservation Observe(
        LogLevel level,
        string category,
        string message,
        string? exceptionText,
        DateTime? timestampUtc = null)
    {
        if (level < Options.MinimumLevel || level == LogLevel.None)
        {
            return LogStormObservation.PassThrough;
        }

        var now = timestampUtc ?? _utcNow();
        var fingerprint = LogStormFingerprint.Compute(level, category ?? string.Empty, message);

        LogStormIncident? started = null;
        List<LogStormIncident>? ended = null;
        LogStormObservation observation;

        lock (_gate)
        {
            if (now - _lastSweepUtc >= OpportunisticSweepInterval)
            {
                ended = SweepLocked(now);
            }

            if (!_trackers.TryGetValue(fingerprint, out var tracker))
            {
                EvictIfCrowdedLocked(now);
                tracker = new Tracker();
                _trackers[fingerprint] = tracker;
            }

            tracker.LastSeenUtc = now;

            if (tracker.Active is { } active)
            {
                observation = ObserveActiveLocked(active, message, exceptionText, now);
            }
            else
            {
                var windowStart = now - Options.Window;
                while (tracker.Recent.Count > 0 && tracker.Recent.Peek() < windowStart)
                {
                    tracker.Recent.Dequeue();
                }

                tracker.Recent.Enqueue(now);
                tracker.RememberSample(message, exceptionText, Options);
                tracker.HighSignal |= IsHighSignal(message, exceptionText);

                var threshold = tracker.HighSignal ? Options.HighSignalThreshold : Options.Threshold;
                if (tracker.Recent.Count >= threshold)
                {
                    started = OpenLocked(tracker, fingerprint, level, category ?? string.Empty, message, now);
                    observation = new LogStormObservation(
                        Suppress: false,
                        Annotation:
                            $" [storm {started.Id}: {started.Count} similar events in the last {Options.Window.TotalSeconds:0}s; further repeats are suppressed]",
                        Incident: started);
                }
                else
                {
                    observation = LogStormObservation.PassThrough;
                }
            }
        }

        if (ended is not null)
        {
            foreach (var incident in ended)
            {
                Raise(StormEnded, incident);
            }
        }

        if (started is not null)
        {
            Raise(StormStarted, started);
        }

        return observation;
    }

    public void Sweep()
    {
        List<LogStormIncident> ended;
        lock (_gate)
        {
            ended = SweepLocked(_utcNow());
        }

        foreach (var incident in ended)
        {
            Raise(StormEnded, incident);
        }
    }

    private LogStormObservation ObserveActiveLocked(
        LogStormIncident active,
        string message,
        string? exceptionText,
        DateTime now)
    {
        active.Count++;
        active.LastSeenUtc = now;
        active.AddSample(message, Options.MaxSamples);
        if (active.ExceptionSample is null && !string.IsNullOrWhiteSpace(exceptionText))
        {
            active.ExceptionSample = Truncate(exceptionText, Options.MaxExceptionSampleLength);
        }

        if (now >= active.NextHeartbeatUtc)
        {
            var suppressed = active.SuppressedSinceHeartbeat;
            active.SuppressedSinceHeartbeat = 0;
            active.NextHeartbeatUtc = now + Options.HeartbeatInterval;
            return new LogStormObservation(
                Suppress: false,
                Annotation: $" [storm {active.Id}: {suppressed} repeats suppressed in the last {Options.HeartbeatInterval.TotalSeconds:0}s; {active.Count} total]",
                Incident: active);
        }

        active.SuppressedCount++;
        active.SuppressedSinceHeartbeat++;
        return new LogStormObservation(Suppress: true, Annotation: null, Incident: active);
    }

    private LogStormIncident OpenLocked(
        Tracker tracker,
        string fingerprint,
        LogLevel level,
        string category,
        string message,
        DateTime now)
    {
        var firstSeen = tracker.Recent.Count > 0 ? tracker.Recent.Peek() : now;
        var incident = new LogStormIncident(
            fingerprint,
            level,
            category,
            LogStormFingerprint.Normalize(message),
            firstSeen,
            now,
            tracker.Recent.Count,
            tracker.Samples,
            tracker.ExceptionSample)
        {
            NextHeartbeatUtc = now + Options.HeartbeatInterval,
        };

        tracker.Active = incident;
        tracker.Recent.Clear();
        tracker.Samples.Clear();
        tracker.ExceptionSample = null;
        return incident;
    }

    private List<LogStormIncident> SweepLocked(DateTime now)
    {
        _lastSweepUtc = now;
        var ended = new List<LogStormIncident>();
        var staleTrackers = new List<string>();

        foreach (var (fingerprint, tracker) in _trackers)
        {
            if (tracker.Active is { } active)
            {
                if (active.LastSeenUtc + Options.QuietPeriod <= now)
                {
                    active.EndedUtc = now;
                    tracker.Active = null;
                    _recent.AddFirst(active);
                    ended.Add(active);
                }

                continue;
            }

            if (tracker.LastSeenUtc + Options.Window + Options.Window <= now)
            {
                staleTrackers.Add(fingerprint);
            }
        }

        foreach (var fingerprint in staleTrackers)
        {
            _trackers.Remove(fingerprint);
        }

        while (_recent.Count > Options.MaxRecentIncidents)
        {
            _recent.RemoveLast();
        }

        return ended;
    }

    private void EvictIfCrowdedLocked(DateTime now)
    {
        if (_trackers.Count < Options.MaxTrackedFingerprints)
        {
            return;
        }

        // Drop the quietest idle fingerprints first; active storms are never evicted.
        var victims = _trackers
            .Where(pair => pair.Value.Active is null)
            .OrderBy(pair => pair.Value.LastSeenUtc)
            .Take(Math.Max(1, Options.MaxTrackedFingerprints / 10))
            .Select(pair => pair.Key)
            .ToList();
        foreach (var victim in victims)
        {
            _trackers.Remove(victim);
        }
    }

    private static void Raise(Action<LogStormIncident>? handlers, LogStormIncident incident)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList().Cast<Action<LogStormIncident>>())
        {
            try
            {
                handler(incident);
            }
            catch
            {
                // A subscriber fault must never take down the logging pipeline.
            }
        }
    }

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text[..max] + "…";

    // An empty marker matches nothing (Contains("") is true for every text, exception text included).
    private bool IsHighSignal(string message, string? exceptionText)
        => Options.HighSignalMarkers.Any(marker =>
            !string.IsNullOrWhiteSpace(marker)
            && (message.Contains(marker, StringComparison.OrdinalIgnoreCase)
                || exceptionText?.Contains(marker, StringComparison.OrdinalIgnoreCase) == true));

    private sealed class Tracker
    {
        public Queue<DateTime> Recent { get; } = new();
        public List<string> Samples { get; } = new();
        public string? ExceptionSample { get; set; }
        public LogStormIncident? Active { get; set; }
        public DateTime LastSeenUtc { get; set; }
        public bool HighSignal { get; set; }

        public void RememberSample(string message, string? exceptionText, LogStormOptions options)
        {
            if (Samples.Count < options.MaxSamples && !string.IsNullOrWhiteSpace(message))
            {
                Samples.Add(message);
            }

            if (ExceptionSample is null && !string.IsNullOrWhiteSpace(exceptionText))
            {
                ExceptionSample = Truncate(exceptionText, options.MaxExceptionSampleLength);
            }
        }
    }
}
