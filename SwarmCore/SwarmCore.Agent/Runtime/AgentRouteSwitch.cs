using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.Agent.Runtime;

public enum RouteSwitchStatus { Queued, Applying, Applied, Held, Superseded, Cancelled, Interrupted }

public sealed record RouteSwitchReceipt(string TurnId, string RequestId, string LaneName, string Provider, string Model,
    RouteSwitchStatus Status, string? Reason = null);

public sealed record AgentRouteAdmission(LocalInferenceRoute? Proof = null, string? Hold = null, bool WaitForLaneBoundary = false);
public sealed record AgentRouteSwitchBoundary(AgentRouteSwitch Control,
    Func<RouteSwitchReceipt, CancellationToken, Task<AgentRouteAdmission>> AdmitAsync, RouteSwitchReceipt? InitialTarget = null);

/// <summary>Typed steering for one authenticated run. Route controls never enter the provider's message queue.</summary>
public sealed class AgentRouteSwitch(string turnId, Func<Task> persist, Action? published = null)
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _writers = new(1, 1);
    private readonly List<RouteSwitchReceipt> _receipts = [];
    private string? _published;
    private bool _closed;
    private bool _receiptWriteFailed;
    public bool ReceiptWriteFailed { get { lock (_gate) return _receiptWriteFailed; } }
    public string TurnId { get; } = turnId;
    public IReadOnlyList<RouteSwitchReceipt> Snapshot() { lock (_gate) return _receipts.ToArray(); }
    public RouteSwitchReceipt? Pending
    {
        get { lock (_gate) return _closed ? null : _receipts.LastOrDefault(r => r.Status == RouteSwitchStatus.Queued && r.RequestId == _published); }
    }

    public async Task<RouteSwitchReceipt> QueueAsync(RouteSwitchReceipt requested, CancellationToken ct)
    {
        await _writers.WaitAsync(ct).ConfigureAwait(false);
        RouteSwitchReceipt? previous = null;
        RouteSwitchReceipt result;
        try
        {
            lock (_gate)
            {
                if (requested.TurnId != TurnId || _closed)
                    return requested with { Status = RouteSwitchStatus.Held, Reason = "That run has ended." };
                var prior = _receipts.Find(r => r.RequestId == requested.RequestId);
                if (prior is not null)
                    return prior.LaneName == requested.LaneName && prior.Provider == requested.Provider && prior.Model == requested.Model
                        ? prior : requested with { Status = RouteSwitchStatus.Held, Reason = "That switch ID already names another target." };
                if (_receipts.Count >= 64)
                    return requested with { Status = RouteSwitchStatus.Held, Reason = "This run reached its switch limit." };
                previous = _receipts.LastOrDefault(r => r.RequestId == _published && r.Status == RouteSwitchStatus.Queued);
                for (var i = 0; i < _receipts.Count; i++)
                    if (_receipts[i].Status == RouteSwitchStatus.Queued)
                        _receipts[i] = _receipts[i] with { Status = RouteSwitchStatus.Superseded, Reason = "A newer choice replaced this switch." };
                _published = null;
                _receipts.Add(requested with { Status = RouteSwitchStatus.Queued, Reason = null });
            }
            try { await persist().ConfigureAwait(false); }
            catch
            {
                lock (_gate)
                {
                    Change(requested.RequestId, RouteSwitchStatus.Queued, RouteSwitchStatus.Held, "The switch could not be saved.");
                    if (!_closed && previous is not null && Change(previous.RequestId, RouteSwitchStatus.Superseded, RouteSwitchStatus.Queued, null))
                        _published = previous.RequestId;
                }
                throw;
            }
            lock (_gate)
            {
                _published = requested.RequestId;
                result = _receipts.Find(r => r.RequestId == requested.RequestId)!;
            }
        }
        finally { _writers.Release(); }
        published?.Invoke();
        return result;
    }

    public async Task<bool> ChangeAsync(string id, RouteSwitchStatus from, RouteSwitchStatus to, string? reason = null)
    {
        lock (_gate) if (_closed || !Change(id, from, to, reason)) return false;
        try { await persist().ConfigureAwait(false); }
        catch
        {
            lock (_gate)
            {
                _receiptWriteFailed = true;
                Change(id, to, RouteSwitchStatus.Interrupted, "The route transition could not be saved. Review the turn before continuing.");
            }
            throw;
        }
        published?.Invoke();
        lock (_gate) return !_closed && _receipts.Exists(r => r.RequestId == id && r.Status == to);
    }

    private bool Change(string id, RouteSwitchStatus from, RouteSwitchStatus to, string? reason)
    {
        var i = _receipts.FindIndex(r => r.RequestId == id && r.Status == from);
        if (i < 0) return false;
        _receipts[i] = _receipts[i] with { Status = to, Reason = reason };
        return true;
    }

    public void Close(bool stopped)
    {
        lock (_gate)
        {
            _closed = true;
            for (var i = 0; i < _receipts.Count; i++)
                if (_receipts[i].Status is RouteSwitchStatus.Applying or RouteSwitchStatus.Queued)
                    _receipts[i] = _receipts[i] with { Status = stopped ? RouteSwitchStatus.Cancelled : RouteSwitchStatus.Held,
                        Reason = stopped ? "The run was stopped." : "The run ended before the switch was confirmed." };
        }
    }
}
