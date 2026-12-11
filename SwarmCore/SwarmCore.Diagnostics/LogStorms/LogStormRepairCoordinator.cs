using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using SwarmCore.Diagnostics.Coordination;
using SwarmCore.Diagnostics.Resilience;

namespace SwarmCore.Diagnostics.LogStorms;

/// <summary>Tuning for <see cref="LogStormRepairCoordinator"/>.</summary>
public sealed record LogStormRepairOptions
{
    /// <summary>Host preference key for the kill switch. Missing or unparsable means enabled.</summary>
    public const string EnabledPreferenceKey = "diagnostics.logstorm.repair.enabled";

    /// <summary>
    /// After the first storm of a burst is announced, wait this long for
    /// siblings so one agent gets the whole picture instead of eight agents
    /// each getting one symptom.
    /// </summary>
    public TimeSpan ClusterWindow { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Minimum spacing between repair-agent launches, whatever the storms.</summary>
    public TimeSpan GlobalCooldown { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>A fingerprint that was just handed to an agent is not handed over again for this long.</summary>
    public TimeSpan FingerprintCooldown { get; init; } = TimeSpan.FromMinutes(60);

    /// <summary>Hard cap on one repair attempt.</summary>
    public TimeSpan RepairTimeout { get; init; } = TimeSpan.FromMinutes(15);

    public int MaxIncidentsPerCluster { get; init; } = 8;

    /// <summary>How often quiet storms are closed out when nothing is logging.</summary>
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Delay before the supervisor's first pass after host start.</summary>
    public TimeSpan StartupDelay { get; init; } = TimeSpan.FromSeconds(45);

    public static LogStormRepairOptions Default { get; } = new();
}

public sealed record LogStormRepairOutcome(
    string ClusterId,
    IReadOnlyList<string> IncidentIds,
    bool Launched,
    bool Success,
    string Summary,
    DateTime CompletedUtc);

/// <summary>
/// Turns storms into repair attempts, with the discipline that keeps an
/// autonomous fixer from becoming its own storm:
/// <list type="bullet">
///   <item>Storms that start within <see cref="LogStormRepairOptions.ClusterWindow"/>
///     of each other are handed to ONE agent as one cluster.</item>
///   <item>The host gets a deterministic first refusal
///     (<see cref="ILogStormRepairRuntime.TryDeterministicRepairAsync"/>), which is
///     also the only path that works when the storm is "no LLM available".</item>
///   <item>One repair at a time; a global cooldown between launches; a longer
///     per-fingerprint cooldown so the same symptom is not re-investigated
///     while the previous fix settles.</item>
///   <item>Every launch is claimed through <see cref="IInvestigationClaims"/>
///     so other autonomous loops do not investigate the same thing.</item>
///   <item>The user always hears about it: once when repair starts, once with
///     the verdict.</item>
/// </list>
/// The coordinator never logs from inside the detector's callbacks (those run
/// on the logging thread); it queues and logs from its own loop.
/// </summary>
public sealed class LogStormRepairCoordinator : IDisposable
{
    internal const string Claimant = "log-storm-supervisor";
    private const string DoneSentinel = "DONE:";
    private const string FailedSentinel = "FAILED:";

    private readonly ILogStormDetector _detector;
    private readonly ILogStormRepairRuntime _runtime;
    private readonly IInvestigationClaims _claims;
    private readonly IErrorEventBus? _errorBus;
    private readonly LogStormRepairOptions _options;
    private readonly ILogger _logger;
    private readonly Func<DateTime> _utcNow;
    private readonly Channel<LogStormIncident> _started;
    private readonly ConcurrentQueue<LogStormIncident> _ended = new();
    private readonly ConcurrentDictionary<string, DateTime> _handedOffFingerprints =
        new(StringComparer.Ordinal);
    private DateTime? _lastLaunchUtc;
    private DateTime? _cooldownNoticeUtc;
    private bool _disposed;

    public LogStormRepairCoordinator(
        ILogStormDetector detector,
        ILogStormRepairRuntime runtime,
        IInvestigationClaims claims,
        IErrorEventBus? errorBus,
        LogStormRepairOptions options,
        ILogger logger,
        Func<DateTime>? utcNow = null)
    {
        _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _claims = claims ?? throw new ArgumentNullException(nameof(claims));
        _errorBus = errorBus;
        _options = options ?? LogStormRepairOptions.Default;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _utcNow = utcNow ?? (static () => DateTime.UtcNow);
        _started = Channel.CreateBounded<LogStormIncident>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });

        _detector.StormStarted += OnStormStarted;
        _detector.StormEnded += OnStormEnded;
    }

    public LogStormRepairOutcome? LastOutcome { get; private set; }

    /// <summary>Main loop: cluster incoming storms and hand each cluster to the host.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var reader = _started.Reader;
        while (!ct.IsCancellationRequested)
        {
            LogStormIncident first;
            try
            {
                first = await reader.ReadAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (ChannelClosedException)
            {
                return;
            }

            var cluster = new List<LogStormIncident> { first };
            LogStormDetected(first);
            await CollectSiblingsAsync(reader, cluster, ct).ConfigureAwait(false);

            try
            {
                await HandleClusterAsync(cluster, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Log-storm supervisor failed while handling a storm cluster");
            }
        }
    }

    /// <summary>Timer loop: close out quiet storms and log their summaries.</summary>
    public async Task RunSweepLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_options.SweepInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                _detector.Sweep();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Log-storm sweep failed");
            }

            DrainEndedStorms();
        }
    }

    /// <summary>
    /// Decide and (maybe) launch for one cluster. Public for tests; the loop
    /// above is the only production caller.
    /// </summary>
    public async Task<LogStormRepairOutcome?> HandleClusterAsync(
        IReadOnlyList<LogStormIncident> cluster,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cluster);
        if (cluster.Count == 0)
        {
            return null;
        }

        var now = _utcNow();
        var ordered = cluster.OrderByDescending(incident => incident.Count).ToList();
        var primary = ordered[0];
        var clusterId = primary.Id;
        var incidentIds = ordered.Select(incident => incident.Id).ToList();
        var sourceId = $"log-storm:{clusterId}";

        foreach (var incident in ordered)
        {
            _detector.SetRepairStatus(incident.Id, LogStormRepairState.Queued, "Waiting for the repair supervisor.");
        }

        if (!await _runtime.IsRepairEnabledAsync(ct).ConfigureAwait(false))
        {
            const string reason = "Automatic storm repair is disabled (" + LogStormRepairOptions.EnabledPreferenceKey + ").";
            MarkAll(ordered, LogStormRepairState.Skipped, reason);
            _logger.LogWarning(
                "Log storm {ClusterId} ({Count} storm(s)) will not be auto-repaired: {Reason}",
                clusterId, ordered.Count, reason);
            await NotifyQuietlyAsync(new DiagnosticNotice(
                "Error storm detected",
                DescribeCluster(ordered, now)
                + "\n\nAutomatic repair is turned off, so nothing was changed. "
                + "Open the activity log to review the errors.",
                DiagnosticNoticeSeverity.Error,
                sourceId), ct).ConfigureAwait(false);
            return Record(clusterId, incidentIds, launched: false, success: false, reason, now);
        }

        var fresh = ordered
            .Where(incident => !_handedOffFingerprints.TryGetValue(incident.Fingerprint, out var handedOff)
                               || now - handedOff >= _options.FingerprintCooldown)
            .ToList();
        if (fresh.Count == 0)
        {
            const string reason = "The same storm was handed to a repair agent recently; waiting for that fix to settle.";
            MarkAll(ordered, LogStormRepairState.Skipped, reason);
            _logger.LogWarning(
                "Log storm {ClusterId} recurred within the per-storm cooldown; not launching another repair agent",
                clusterId);
            return Record(clusterId, incidentIds, launched: false, success: false, reason, now);
        }

        // The storms left out above are not waiting for this supervisor: an earlier repair agent owns them.
        MarkAll(ordered.Except(fresh), LogStormRepairState.Skipped,
            "Handed to a repair agent recently; waiting for that fix to settle.");

        if (_lastLaunchUtc is { } lastLaunch && now - lastLaunch < _options.GlobalCooldown)
        {
            var nextEligible = lastLaunch + _options.GlobalCooldown;
            var reason = $"A repair agent ran {FormatAgo(now - lastLaunch)} ago; the next launch is allowed at {nextEligible:HH:mm:ss}Z.";
            MarkAll(ordered, LogStormRepairState.Skipped, reason);
            _logger.LogWarning(
                "Log storm {ClusterId} detected during the global repair cooldown ({Reason})",
                clusterId, reason);
            if (_cooldownNoticeUtc is null || _cooldownNoticeUtc < lastLaunch)
            {
                _cooldownNoticeUtc = now;
                await NotifyQuietlyAsync(new DiagnosticNotice(
                    "Another error storm detected",
                    DescribeCluster(ordered, now) + "\n\n" + reason,
                    DiagnosticNoticeSeverity.Error,
                    sourceId), ct).ConfigureAwait(false);
            }

            return Record(clusterId, incidentIds, launched: false, success: false, reason, now);
        }

        var claimKey = $"log-storm:{clusterId}";
        if (!_claims.TryClaim(claimKey, Claimant, _options.RepairTimeout + TimeSpan.FromMinutes(1)))
        {
            const string reason = "Another service is already investigating this storm.";
            MarkAll(ordered, LogStormRepairState.Skipped, reason);
            _logger.LogInformation("Log storm {ClusterId}: {Reason}", clusterId, reason);
            return Record(clusterId, incidentIds, launched: false, success: false, reason, now);
        }

        try
        {
            _lastLaunchUtc = now;
            foreach (var incident in fresh)
            {
                _handedOffFingerprints[incident.Fingerprint] = now;
            }

            MarkAll(fresh, LogStormRepairState.Running, "Repair in progress.");
            PublishErrorEvent(primary, fresh.Count);

            // Host-side deterministic repair first. It is cheaper than an agent
            // and it is the only thing that can help when the storm is about
            // the LLM route itself (an agent needs a working route to run).
            LogStormRepairResult? deterministic = null;
            try
            {
                deterministic = await _runtime.TryDeterministicRepairAsync(fresh, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Log storm {ClusterId}: deterministic repair threw; falling through to the agent", clusterId);
            }

            LogStormRepairResult result;
            var usedAgent = false;
            if (deterministic is not null)
            {
                _logger.LogWarning(
                    "Log storm {ClusterId}: settled without an agent ({Outcome}): {Summary}",
                    clusterId,
                    deterministic.Success ? "repaired" : "not repaired",
                    Shorten(deterministic.Summary, 300));
                result = deterministic;
            }
            else
            {
                usedAgent = true;
                _logger.LogWarning(
                    "Log storm {ClusterId}: launching a repair agent for {Count} storm(s): {Patterns}",
                    clusterId,
                    fresh.Count,
                    string.Join(" | ", fresh.Select(incident => Shorten(incident.Pattern, 120))));

                await NotifyQuietlyAsync(new DiagnosticNotice(
                    "Error storm detected — repair agent investigating",
                    DescribeCluster(fresh, now)
                    + "\n\nA repair agent is diagnosing the cause. You will get another notification with the result.",
                    DiagnosticNoticeSeverity.Error,
                    sourceId), ct).ConfigureAwait(false);

                var goal = LogStormRepairGoal.Build(fresh, now);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(_options.RepairTimeout);
                try
                {
                    result = await _runtime.SolveAsync(goal, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    result = new LogStormRepairResult(
                        false,
                        $"{FailedSentinel} the repair agent did not finish within {_options.RepairTimeout.TotalMinutes:0} minutes.");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Log storm {ClusterId}: the repair agent threw", clusterId);
                    result = new LogStormRepairResult(false, $"{FailedSentinel} the repair agent threw: {ex.Message}");
                }
            }

            var completedAt = _utcNow();
            var (success, summary) = Interpret(result);
            MarkAll(fresh, success ? LogStormRepairState.Succeeded : LogStormRepairState.Failed, summary);

            if (success)
            {
                _logger.LogInformation("Log storm {ClusterId}: repair reported success: {Summary}", clusterId, summary);
            }
            else
            {
                _logger.LogWarning("Log storm {ClusterId}: repair did not resolve the storm: {Summary}", clusterId, summary);
            }

            if (usedAgent)
            {
                await DismissQuietlyAsync(sourceId, ct).ConfigureAwait(false);
            }

            await NotifyQuietlyAsync(new DiagnosticNotice(
                success
                    ? "Error storm resolved"
                    : result.RemainsActive
                        ? "Repair agent is still working on an error storm"
                        : "Error storm could not be resolved automatically",
                DescribeCluster(fresh, completedAt)
                + (usedAgent ? "\n\nAgent's conclusion:\n" : "\n\nWhat happened:\n") + summary
                + (success
                    ? "\n\nNo action is needed."
                    : "\n\nYour attention may be needed. Open the activity log for details."),
                success ? DiagnosticNoticeSeverity.Info : DiagnosticNoticeSeverity.Error,
                $"log-storm-result:{clusterId}"), ct).ConfigureAwait(false);

            return Record(clusterId, incidentIds, launched: true, success, summary, completedAt);
        }
        finally
        {
            _claims.Release(claimKey, Claimant);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _detector.StormStarted -= OnStormStarted;
        _detector.StormEnded -= OnStormEnded;
        _started.Writer.TryComplete();
    }

    private void OnStormStarted(LogStormIncident incident)
        => _started.Writer.TryWrite(incident);

    private void OnStormEnded(LogStormIncident incident)
        => _ended.Enqueue(incident);

    private async Task CollectSiblingsAsync(
        ChannelReader<LogStormIncident> reader,
        List<LogStormIncident> cluster,
        CancellationToken ct)
    {
        var windowEnd = _utcNow() + _options.ClusterWindow;
        while (cluster.Count < _options.MaxIncidentsPerCluster)
        {
            var remaining = windowEnd - _utcNow();
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
            window.CancelAfter(remaining);
            try
            {
                if (!await reader.WaitToReadAsync(window.Token).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                break;
            }

            while (cluster.Count < _options.MaxIncidentsPerCluster && reader.TryRead(out var sibling))
            {
                LogStormDetected(sibling);
                cluster.Add(sibling);
            }
        }
    }

    private void LogStormDetected(LogStormIncident incident)
        => _logger.LogWarning(
            "Log storm {Id} detected: {Count} × [{Level}] {Category}: {Pattern}",
            incident.Id,
            incident.Count,
            incident.Level,
            incident.ShortCategory,
            Shorten(incident.Pattern, 200));

    private void DrainEndedStorms()
    {
        while (_ended.TryDequeue(out var incident))
        {
            var duration = (incident.EndedUtc ?? incident.LastSeenUtc) - incident.FirstSeenUtc;
            _logger.LogInformation(
                "Log storm {Id} ended after {Duration:0}s: {Count} events ({Suppressed} suppressed from the activity log): {Pattern}",
                incident.Id,
                duration.TotalSeconds,
                incident.Count,
                incident.SuppressedCount,
                Shorten(incident.Pattern, 200));
        }
    }

    private void MarkAll(IEnumerable<LogStormIncident> incidents, LogStormRepairState state, string summary)
    {
        foreach (var incident in incidents)
        {
            _detector.SetRepairStatus(incident.Id, state, summary);
        }
    }

    private LogStormRepairOutcome Record(
        string clusterId,
        IReadOnlyList<string> incidentIds,
        bool launched,
        bool success,
        string summary,
        DateTime completedUtc)
    {
        var outcome = new LogStormRepairOutcome(clusterId, incidentIds, launched, success, summary, completedUtc);
        LastOutcome = outcome;
        return outcome;
    }

    private void PublishErrorEvent(LogStormIncident primary, int stormCount)
    {
        if (_errorBus is null)
        {
            return;
        }

        try
        {
            _errorBus.Publish(new ErrorEvent
            {
                Source = "LogStormSupervisor",
                OperationName = primary.Category,
                Exception = new LogStormException(primary, stormCount),
                Classification = ErrorClassification.Unknown,
            });
        }
        catch
        {
            // The bus promises not to throw; belt and braces.
        }
    }

    private async Task NotifyQuietlyAsync(DiagnosticNotice notice, CancellationToken ct)
    {
        try
        {
            await _runtime.NotifyAsync(notice, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not publish a log-storm notice");
        }
    }

    private async Task DismissQuietlyAsync(string sourceId, CancellationToken ct)
    {
        try
        {
            await _runtime.DismissNoticesAsync(sourceId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not dismiss a log-storm notice");
        }
    }

    internal static (bool Success, string Summary) Interpret(LogStormRepairResult result)
    {
        var text = (result.Summary ?? string.Empty).Trim();
        var doneIndex = text.IndexOf(DoneSentinel, StringComparison.OrdinalIgnoreCase);
        var failedIndex = text.IndexOf(FailedSentinel, StringComparison.OrdinalIgnoreCase);

        if (result.Success && doneIndex >= 0 && (failedIndex < 0 || doneIndex < failedIndex))
        {
            return (true, Shorten(text[(doneIndex + DoneSentinel.Length)..].Trim(), 1_500));
        }

        if (failedIndex >= 0)
        {
            return (false, Shorten(text[(failedIndex + FailedSentinel.Length)..].Trim(), 1_500));
        }

        if (result.Success)
        {
            return (true, Shorten(text.Length == 0 ? "The repair finished without a summary." : text, 1_500));
        }

        return (false, Shorten(text.Length == 0 ? "The repair did not reach a conclusion." : text, 1_500));
    }

    internal static string DescribeCluster(IReadOnlyList<LogStormIncident> cluster, DateTime nowUtc)
    {
        var lines = cluster
            .OrderByDescending(incident => incident.Count)
            .Select(incident =>
                $"• {incident.Count}× [{incident.Level}] {incident.ShortCategory}: {Shorten(incident.Pattern, 160)} (~{incident.EventsPerMinute(nowUtc):0}/min)");
        return string.Join("\n", lines);
    }

    private static string FormatAgo(TimeSpan span)
        => span.TotalMinutes < 1
            ? $"{span.TotalSeconds:0}s"
            : $"{span.TotalMinutes:0} min";

    private static string Shorten(string text, int max)
        => text.Length <= max ? text : text[..max] + "…";
}

/// <summary>Carrier for the error bus; a storm has no single exception of its own.</summary>
public sealed class LogStormException : Exception
{
    public LogStormException(LogStormIncident primary, int stormCount)
        : base($"Log storm {primary.Id}: {primary.Count}× [{primary.Level}] {primary.Category}: {primary.Pattern}"
               + (stormCount > 1 ? $" (+{stormCount - 1} related storm(s))" : string.Empty))
    {
        StormId = primary.Id;
        StormCount = stormCount;
    }

    public string StormId { get; }
    public int StormCount { get; }
}
