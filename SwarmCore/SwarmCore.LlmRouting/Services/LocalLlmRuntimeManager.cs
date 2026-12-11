using Microsoft.Extensions.Logging;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Abstractions.Processes;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace SwarmCore.LlmRouting.Services;

/// <summary>
/// Default local LLM runtime manager: one in-flight local request per process,
/// one in-flight local request per OS user across Talavine processes,
/// user-waiting calls jump ahead of background work, and each workload lane gets
/// a stable keep-alive policy so local providers avoid unnecessary load/unload churn.
/// </summary>
public sealed class LocalLlmRuntimeManager : ILocalLlmRuntimeManager
{
    // This is intentionally provider-agnostic. A GPU/CPU local inference runtime is
    // shared physical capacity whether it is Ollama, LM Studio, or a future local
    // provider, and each desktop/MCP/helper process has its own DI container.
    // A stable user-wide file lease coordinates updated hosts; the named mutex
    // remains alongside it for older hosts in the same launch namespace. The
    // lease worker owns and releases both on one thread because Mutex ownership
    // is thread-affine while provider calls are asynchronous.
    private const string DefaultMachineLeaseMutexName = "Talavine.LocalLlmRuntime.v1";
    private static readonly TimeSpan MachineLeaseRetryDelay = TimeSpan.FromMilliseconds(120);
    private readonly ILogger<LocalLlmRuntimeManager>? _logger;
    private readonly string _machineLeaseMutexName;
    private readonly string _foregroundWorkKey;
    private readonly LocalLlmRuntimeQueueJournal _queueJournal;
    // Scheduling only: old hosts may ignore the hint, and a crashed waiter
    // must delay background work for seconds rather than strand it.
    internal ForegroundWorkPendingSignal ForegroundPendingSignal { get; set; } =
        new(timeToLive: TimeSpan.FromSeconds(3));
    private readonly SemaphoreSlim _slot = new(1, 1);
    private readonly object _priorityGate = new();
    private readonly object _stateGate = new();
    private readonly AsyncLocal<long?> _exclusiveScopeId = new();
    private readonly Dictionary<LocalLlmWorkloadKind, string> _hotModels = new();
    private readonly Dictionary<long, LocalLlmRuntimeActivity> _activeActivities = new();
    private DateTimeOffset? _lastSwitchUtc;
    private int _highPending;
    private int _switchCount;
    private int _activeRequests;
    private long _nextActivityId;
    private long _nextExclusiveSessionId;
    private ExclusiveSession? _exclusiveSession;
    internal LocalInferencePowerPolicy PowerPolicy { get; set; } = LocalInferencePowerPolicy.Default;

    public LocalLlmRuntimeManager(
        ILogger<LocalLlmRuntimeManager>? logger = null,
        string? machineLeaseMutexName = null)
    {
        _logger = logger;
        _machineLeaseMutexName = string.IsNullOrWhiteSpace(machineLeaseMutexName)
            ? DefaultMachineLeaseMutexName
            : machineLeaseMutexName;
        _foregroundWorkKey = "local-llm-" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(_machineLeaseMutexName)))[..32];
        _queueJournal = new(_machineLeaseMutexName);
    }

    public int HighPriorityPending => Volatile.Read(ref _highPending);

    public void ApplyExecutionPolicy(LocalLlmRuntimeRequest request, IDictionary<string, object> executionSettings)
    {
        executionSettings[LlmReservedExecutionSettings.RequestInteractivity] = request.Interactivity;
        if (executionSettings.ContainsKey("keep_alive")) return;
        if (!OllamaProviderFamily.IsOllamaFamily(request.ProviderName)) return;

        executionSettings["keep_alive"] = SelectKeepAlive(request);
    }

    internal TimeSpan StarvationAge { get; set; } = TimeSpan.FromSeconds(30);

    public async Task<IDisposable> AcquireAsync(LocalLlmRuntimeRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        PowerPolicy.CheckAdmission(request.Interactivity);
        if (TryAcquireNestedExclusive(request, out var nestedLease)) return nestedLease;
        if (!Enum.IsDefined(request.SchedulingClass)) throw new ArgumentOutOfRangeException(nameof(request));
        // The caller owns its deadline. A foreground request may need to wait
        // behind a long inference and remains cancellable without losing its turn.
        var limit = request.AdmissionTimeout;
        if (limit is { } invalid && (invalid <= TimeSpan.Zero || invalid.TotalMilliseconds > uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(request.AdmissionTimeout));
        var queueEntry = _queueJournal.Begin(request);
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (limit is { } timeout)
        {
            queueEntry.SetDeadline(DateTimeOffset.UtcNow + timeout);
            admission.CancelAfter(timeout);
        }
        var high = request.Interactivity == LlmInteractivity.UserWaiting
            || request.SchedulingClass == LocalLlmSchedulingClass.RoutingDecision;
        var ownsPending = false;
        var handedOff = false;
        IDisposable? lease = null;
        try
        {
            admission.Token.ThrowIfCancellationRequested();
            if (high)
            {
                lock (_priorityGate) _highPending++;
                ownsPending = true;
                RequestExclusivePreemption();
            }
            await queueEntry.WaitUntilPublishedAsync(admission.Token).ConfigureAwait(false);
            lease = await AcquireFairSlotAsync(request, queueEntry, high, admission.Token).ConfigureAwait(false);
            ownsPending = false; // The returned lease now owns the pending count and both capacity releases.
            admission.Token.ThrowIfCancellationRequested();
            queueEntry.SetPhase(LocalLlmRuntimeQueuePhase.UsingModel);
            RecordAdmission(request);
            admission.Token.ThrowIfCancellationRequested();
            var result = new CompositeLease(lease, queueEntry);
            handedOff = true;
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && admission.IsCancellationRequested)
        {
            throw new LocalLlmRuntimeBusyException("The local AI queue admission deadline expired. "
                + "No prompt was sent for this attempt. Your conversation is saved; wait or choose another provider.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            throw new LocalLlmRuntimeBusyException("Local AI scheduling metadata is unavailable or invalid. "
                + "No prompt was sent for this attempt. Your conversation is saved.");
        }
        finally
        {
            if (!handedOff)
            {
                lease?.Dispose();
                if (ownsPending) ReleaseHighPending();
                queueEntry.Dispose();
            }
        }
    }

    private bool IsSelected(LocalLlmRuntimeQueueJournal.Entry entry)
    {
        var row = entry.Read();
        if (row is null) return false;
        var snapshot = _queueJournal.Read();
        var history = _queueJournal.ReadServiceHistory();
        return LocalLlmFairScheduler.Select(snapshot.Items, history.LastServed,
            DateTimeOffset.UtcNow, StarvationAge, history.EmbeddingBatch)?.Id == row.Id;
    }

    private async Task<IDisposable> AcquireFairSlotAsync(LocalLlmRuntimeRequest request,
        LocalLlmRuntimeQueueJournal.Entry entry, bool high, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            PowerPolicy.CheckAdmission(request.Interactivity);
            // Publish all waiters before selecting a process contender. A queued background
            // request must not keep the process semaphore ahead of a later routing decision.
            if (!IsSelected(entry))
            {
                await Task.Delay(MachineLeaseRetryDelay, ct).ConfigureAwait(false);
                continue;
            }
            await _slot.WaitAsync(ct).ConfigureAwait(false);
            entry.SetPhase(LocalLlmRuntimeQueuePhase.WaitingForDevice);
            IDisposable? machine = null;
            try
            {
                machine = await MachineMutexLease.AcquireAsync(_machineLeaseMutexName,
                    request.Interactivity, ForegroundPendingSignal, _foregroundWorkKey, ct,
                    deviceLeasePath: _queueJournal.DeviceLeasePath,
                    eligible: () => IsSelected(entry),
                    admitted: () => _queueJournal.RecordService(entry.Read()
                        ?? throw new OperationCanceledException(ct))).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                PowerPolicy.CheckAdmission(request.Interactivity);
                Interlocked.Increment(ref _activeRequests);
                return new CompositeLease(new Releaser(this, high), machine);
            }
            catch (RequeueException)
            {
                machine?.Dispose();
                _slot.Release();
                entry.SetPhase(LocalLlmRuntimeQueuePhase.WaitingInApp);
                await Task.Delay(MachineLeaseRetryDelay, ct).ConfigureAwait(false);
            }
            catch
            {
                machine?.Dispose();
                _slot.Release();
                throw;
            }
        }
    }

    private sealed class RequeueException : Exception { }

    public async Task<ILocalLlmRuntimeExclusiveSession> AcquireExclusiveActivityAsync(
        LocalLlmRuntimeRequest request,
        LocalLlmRuntimeActivity activity,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(activity);

        // Exclusive sessions are background maintenance. Let any already-pending
        // interactive request win before reserving the one physical local slot.
        IDisposable slotLease = NoOpReleaser.Instance;
        ExclusiveSession? session = null;
        IDisposable? activityLease = null;
        try
        {
            var background = request with
            {
                Context = request.Context is { } context
                    ? context with { Interactivity = LlmInteractivity.Background }
                    : null,
                SchedulingClass = LocalLlmSchedulingClass.Standard
            };
            slotLease = await AcquireAsync(background, ct).ConfigureAwait(false);
            activityLease = TrackActivity(activity);
            session = new ExclusiveSession(
                this,
                Interlocked.Increment(ref _nextExclusiveSessionId),
                request,
                slotLease,
                activityLease);

            lock (_stateGate)
            {
                // The one-slot admission above makes overlap impossible. Keep an
                // explicit invariant here so a future admission change fails loud.
                if (_exclusiveSession is not null)
                {
                    throw new InvalidOperationException("A local-runtime exclusive session is already active.");
                }

                _exclusiveSession = session;
            }

            slotLease = NoOpReleaser.Instance;
            activityLease = null;

            // Close the small race where an interactive waiter arrived after the
            // background slot was acquired but before this session was published.
            if (HighPriorityPending > 0)
            {
                session.RequestPreemption();
            }

            return session;
        }
        catch
        {
            if (session is not null)
            {
                ClearExclusiveSession(session);
            }
            activityLease?.Dispose();
            slotLease.Dispose();
            throw;
        }
    }

    public IDisposable TrackActivity(LocalLlmRuntimeActivity activity)
    {
        var id = Interlocked.Increment(ref _nextActivityId);
        lock (_stateGate)
        {
            _activeActivities[id] = activity;
        }

        _logger?.LogInformation(
            "Local LLM runtime activity started: {Kind} {Model} ({Description})",
            activity.Kind,
            $"{activity.ProviderName}/{activity.Model}",
            activity.Description);

        return new ActivityReleaser(this, id, activity);
    }

    public LocalLlmRuntimeSnapshot GetSnapshot()
    {
        lock (_stateGate)
        {
            return new LocalLlmRuntimeSnapshot(
                new Dictionary<LocalLlmWorkloadKind, string>(_hotModels),
                _activeActivities.Values
                    .OrderBy(a => a.StartedUtc)
                    .ToList(),
                _lastSwitchUtc,
                _switchCount,
                HighPriorityPending,
                Volatile.Read(ref _activeRequests));
        }
    }

    public Task<LocalLlmRuntimeQueueSnapshot> GetQueueSnapshotAsync(CancellationToken ct = default)
        => Task.Run(_queueJournal.Read, ct);

    private bool TryAcquireNestedExclusive(
        LocalLlmRuntimeRequest request,
        out IDisposable lease)
    {
        lease = NoOpReleaser.Instance;
        var scopeId = _exclusiveScopeId.Value;
        if (scopeId is null)
        {
            return false;
        }

        ExclusiveSession? session;
        lock (_stateGate)
        {
            if (_exclusiveSession is null
                || _exclusiveSession.Id != scopeId.Value
                || _exclusiveSession.IsDisposed)
            {
                return false;
            }

            session = _exclusiveSession;
        }

        if (!session.Matches(request))
        {
            throw new InvalidOperationException(
                "A nested local-runtime request attempted to change the provider, model, or workload lane inside an exclusive session.");
        }

        // The session already owns the physical semaphore. Re-entering it here
        // would deadlock the router on the first calibration case.
        RecordAdmission(request);
        return true;
    }

    private void RequestExclusivePreemption()
    {
        ExclusiveSession? session;
        lock (_stateGate)
        {
            session = _exclusiveSession;
        }

        session?.RequestPreemption();
    }

    private void ClearExclusiveSession(ExclusiveSession session)
    {
        lock (_stateGate)
        {
            if (ReferenceEquals(_exclusiveSession, session))
            {
                _exclusiveSession = null;
            }
        }
    }

    private void RecordAdmission(LocalLlmRuntimeRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Model)) return;

        var lane = request.WorkloadKind;
        var modelKey = $"{request.ProviderName}/{request.Model}";
        string? previous = null;
        int switchCount = 0;

        lock (_stateGate)
        {
            if (_hotModels.TryGetValue(lane, out previous) &&
                string.Equals(previous, modelKey, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _hotModels[lane] = modelKey;
            _lastSwitchUtc = DateTimeOffset.UtcNow;
            switchCount = ++_switchCount;
        }

        if (previous is null)
        {
            _logger?.LogInformation(
                "Local LLM runtime lane {Lane} warmed with {Model} ({Interactivity})",
                lane,
                modelKey,
                request.Interactivity);
        }
        else
        {
            _logger?.LogInformation(
                "Local LLM runtime lane {Lane} switching {PreviousModel} -> {Model} ({Interactivity}); switches={SwitchCount}",
                lane,
                previous,
                modelKey,
                request.Interactivity,
                switchCount);
        }
    }

    private static string SelectKeepAlive(LocalLlmRuntimeRequest request)
    {
        if (request.WorkloadKind == LocalLlmWorkloadKind.Vision || IsLikelyVisionModel(request.Model))
        {
            return "5m";
        }

        if (request.WorkloadKind == LocalLlmWorkloadKind.Embedding)
        {
            return "24h";
        }

        return request.Interactivity == LlmInteractivity.UserWaiting
            ? "30m"
            : "20m";
    }

    private static bool IsLikelyVisionModel(string model)
    {
        if (string.IsNullOrWhiteSpace(model)) return false;
        var lower = model.ToLowerInvariant();
        return lower.Contains("vision")
               || lower.Contains("llava")
               || lower.Contains("bakllava")
               || lower.Contains("moondream")
               || lower.Contains("gemma3")
               || lower.Contains("minicpm-v")
               || lower.Contains("qwen2-vl")
               || lower.Contains("qwen2.5-vl")
               || lower.Contains("qwen3.5")
               || lower.Contains("qwen3.8")
               || lower.Contains("llama4-scout")
               || lower.Contains("llama4-maverick");
    }

    private void ReleaseHighPending()
    {
        lock (_priorityGate)
        {
            if (_highPending == 0) return;
            _highPending--;
        }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly LocalLlmRuntimeManager _owner;
        private readonly bool _wasHigh;
        private int _disposed;

        public Releaser(LocalLlmRuntimeManager owner, bool wasHigh)
        {
            _owner = owner;
            _wasHigh = wasHigh;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Interlocked.Decrement(ref _owner._activeRequests);
            _owner._slot.Release();
            if (_wasHigh) _owner.ReleaseHighPending();
        }
    }

    private sealed class CompositeLease : IDisposable
    {
        private IDisposable? _processLease;
        private IDisposable? _machineLease;

        public CompositeLease(IDisposable processLease, IDisposable machineLease)
        {
            _processLease = processLease;
            _machineLease = machineLease;
        }

        public void Dispose()
        {
            // Release the cross-process lock first. The per-process queue remains
            // held until that succeeds, so another local request cannot race this
            // one during teardown.
            Interlocked.Exchange(ref _machineLease, null)?.Dispose();
            Interlocked.Exchange(ref _processLease, null)?.Dispose();
        }
    }

    private sealed class MachineMutexLease : IDisposable
    {
        private readonly TaskCompletionSource<MachineMutexLease> _ready =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposed;

        public static async Task<MachineMutexLease> AcquireAsync(
            string mutexName, LlmInteractivity interactivity,
            ForegroundWorkPendingSignal foregroundPending, string foregroundWorkKey, CancellationToken ct,
            string deviceLeasePath, Func<bool>? eligible = null, Action? admitted = null)
        {
            var lease = new MachineMutexLease(mutexName);
            _ = Task.Factory.StartNew(
                () => lease.OwnMutex(interactivity, foregroundPending, foregroundWorkKey, ct, deviceLeasePath, eligible, admitted),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            return await lease._ready.Task.ConfigureAwait(false);
        }

        private readonly string _mutexName;

        private MachineMutexLease(string mutexName)
        {
            _mutexName = mutexName;
        }

        private void OwnMutex(LlmInteractivity interactivity,
            ForegroundWorkPendingSignal foregroundPending, string foregroundWorkKey, CancellationToken ct,
            string deviceLeasePath, Func<bool>? eligible, Action? admitted)
        {
            var acquired = false;
            Mutex? mutex = null;
            FileStream? deviceLease = null;

            try
            {
                mutex = new Mutex(initiallyOwned: false, _mutexName);
                var isForeground = interactivity == LlmInteractivity.UserWaiting;
                var lastSignal = Stopwatch.StartNew();
                if (isForeground) foregroundPending.Raise(foregroundWorkKey);
                while (!acquired)
                {
                    ct.ThrowIfCancellationRequested();
                    if (eligible is not null && !eligible()) throw new RequeueException();
                    if (isForeground && lastSignal.Elapsed >= TimeSpan.FromSeconds(1))
                    {
                        foregroundPending.Raise(foregroundWorkKey);
                        lastSignal.Restart();
                    }
                    if (eligible is null && !isForeground && foregroundPending.IsPending(foregroundWorkKey))
                    {
                        ct.WaitHandle.WaitOne(MachineLeaseRetryDelay);
                        continue;
                    }
                    try
                    {
                        acquired = mutex.WaitOne(MachineLeaseRetryDelay);
                    }
                    catch (AbandonedMutexException)
                    {
                        // The previous owner died; Windows/Unix grant ownership
                        // to this waiter so it can safely resume local inference.
                        acquired = true;
                    }
                    if (acquired)
                    {
                        // Unix .NET named mutexes can be namespaced by TMPDIR/session. The stable per-user
                        // file lock coordinates updated hosts even when their launch environments differ.
                        try { deviceLease = new FileStream(deviceLeasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                        catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33 or 35)
                        {
                            mutex.ReleaseMutex();
                            acquired = false;
                            ct.WaitHandle.WaitOne(MachineLeaseRetryDelay);
                            continue;
                        }
                    }
                    // A foreground waiter may have published while WaitOne
                    // was blocked. Give back the slot before running inference.
                    if (acquired && (eligible is not null ? !eligible()
                        : !isForeground && foregroundPending.IsPending(foregroundWorkKey)))
                    {
                        deviceLease?.Dispose();
                        deviceLease = null;
                        mutex.ReleaseMutex();
                        acquired = false;
                        if (eligible is not null) throw new RequeueException();
                    }
                }

                ct.ThrowIfCancellationRequested();
                admitted?.Invoke();
                ct.ThrowIfCancellationRequested();
                _ready.TrySetResult(this);
                _released.Task.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
            {
                _ready.TrySetCanceled(ex.CancellationToken);
            }
            catch (Exception ex)
            {
                _ready.TrySetException(ex);
            }
            finally
            {
                deviceLease?.Dispose();
                if (acquired)
                {
                    mutex!.ReleaseMutex();
                }
                mutex?.Dispose();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _released.TrySetResult();
        }
    }

    private sealed class NoOpReleaser : IDisposable
    {
        public static readonly NoOpReleaser Instance = new();
        public void Dispose()
        {
        }
    }

    private sealed class ExclusiveSession : ILocalLlmRuntimeExclusiveSession
    {
        private readonly LocalLlmRuntimeManager _owner;
        private readonly IDisposable _slotLease;
        private readonly IDisposable _activityLease;
        private readonly CancellationTokenSource _preemption = new();
        private readonly CancellationToken _preemptionToken;
        private readonly object _lifecycleGate = new();
        private int _disposed;

        public ExclusiveSession(
            LocalLlmRuntimeManager owner,
            long id,
            LocalLlmRuntimeRequest reservedRequest,
            IDisposable slotLease,
            IDisposable activityLease)
        {
            _owner = owner;
            Id = id;
            ReservedRequest = reservedRequest;
            _slotLease = slotLease;
            _activityLease = activityLease;
            _preemptionToken = _preemption.Token;
        }

        public long Id { get; }
        private LocalLlmRuntimeRequest ReservedRequest { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public CancellationToken PreemptionToken => _preemptionToken;

        public IDisposable Activate()
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            var previous = _owner._exclusiveScopeId.Value;
            _owner._exclusiveScopeId.Value = Id;
            return new ExclusiveActivation(_owner, Id, previous);
        }

        public bool Matches(LocalLlmRuntimeRequest request) =>
            NormalizeProvider(ReservedRequest.ProviderName) == NormalizeProvider(request.ProviderName)
            && string.Equals(ReservedRequest.Model, request.Model, StringComparison.OrdinalIgnoreCase)
            && ReservedRequest.WorkloadKind == request.WorkloadKind;

        private static string NormalizeProvider(string provider) =>
            provider.Replace(" ", string.Empty, StringComparison.Ordinal)
                .Replace("-", string.Empty, StringComparison.Ordinal)
                .Trim()
                .ToUpperInvariant();

        public void RequestPreemption()
        {
            lock (_lifecycleGate)
            {
                if (IsDisposed) return;
                try
                {
                    _preemption.Cancel(throwOnFirstException: false);
                }
                catch (AggregateException ex)
                {
                    _owner._logger?.LogDebug(ex, "Local-runtime preemption callback failed");
                }
            }
        }

        public void Dispose()
        {
            lock (_lifecycleGate)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            }

            _owner.ClearExclusiveSession(this);
            try
            {
                _activityLease.Dispose();
            }
            finally
            {
                try
                {
                    _slotLease.Dispose();
                }
                finally
                {
                    _preemption.Dispose();
                }
            }
        }
    }

    private sealed class ExclusiveActivation : IDisposable
    {
        private readonly LocalLlmRuntimeManager _owner;
        private readonly long _sessionId;
        private readonly long? _previous;
        private int _disposed;

        public ExclusiveActivation(LocalLlmRuntimeManager owner, long sessionId, long? previous)
        {
            _owner = owner;
            _sessionId = sessionId;
            _previous = previous;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (_owner._exclusiveScopeId.Value == _sessionId)
            {
                _owner._exclusiveScopeId.Value = _previous;
            }
        }
    }

    private sealed class ActivityReleaser : IDisposable
    {
        private readonly LocalLlmRuntimeManager _owner;
        private readonly long _id;
        private readonly LocalLlmRuntimeActivity _activity;
        private int _disposed;

        public ActivityReleaser(LocalLlmRuntimeManager owner, long id, LocalLlmRuntimeActivity activity)
        {
            _owner = owner;
            _id = id;
            _activity = activity;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            lock (_owner._stateGate)
            {
                _owner._activeActivities.Remove(_id);
            }

            _owner._logger?.LogInformation(
                "Local LLM runtime activity finished: {Kind} {Model}",
                _activity.Kind,
                $"{_activity.ProviderName}/{_activity.Model}");
        }
    }
}
