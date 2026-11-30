namespace SwarmCore.Coding;

/// <summary>Coalesces saved changes; failure retains the request until a later lifecycle notification.</summary>
public sealed class DeferredRuntimeChange
{
    private readonly object _gate = new();
    private long _requested, _applied, _activity;
    private long? _failedRequest;
    private bool _applying;
    private Attempt? _lastStarted;
    public bool IsPending { get { lock (_gate) return _requested != _applied; } }
    public (bool Pending, bool Failed) Status
    {
        get { lock (_gate) return (_requested != _applied, _failedRequest == _requested); }
    }
    public void Request() { lock (_gate) _requested++; }
    public void ActivityChanged() { lock (_gate) _activity++; }
    public Attempt? TryBegin()
    {
        lock (_gate)
        {
            if (_applying || _requested == _applied) return null;
            var next = new Attempt(_requested, _activity);
            // Notifications queued during rollback can reach the host after
            // Finish. A late callback is not a new request or lifecycle event.
            if (next == _lastStarted) return null;
            _applying = true;
            return _lastStarted = next;
        }
    }
    /// <returns>Whether a newer request or independent work transition merits another attempt.</returns>
    public bool Finish(Attempt attempt, bool succeeded, bool failed = false)
    {
        lock (_gate)
        {
            if (succeeded)
            {
                _applied = attempt.Request;
                _failedRequest = null;
            }
            else if (failed) _failedRequest = attempt.Request;
            _applying = false;
            return _requested != _applied && (_requested != attempt.Request || _activity != attempt.Activity);
        }
    }
    public sealed record Attempt(long Request, long Activity);
}
