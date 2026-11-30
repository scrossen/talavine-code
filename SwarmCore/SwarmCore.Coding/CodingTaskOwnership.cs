namespace SwarmCore.Coding;

/// <summary>One execution generation for one task. A retired generation can never regain write access.</summary>
public sealed class CodingTaskOwner(string taskId, IDisposable exclusion) : IDisposable
{
    private readonly object _gate = new();
    private bool _retired;
    private int _writers;
    public string TaskId { get; } = taskId;
    public Guid Generation { get; } = Guid.NewGuid();

    public IDisposable BeginWrite()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_retired, this);
            _writers++;
            return new Write(this);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_retired) return;
            _retired = true;
            if (_writers == 0) exclusion.Dispose();
        }
    }

    private sealed class Write(CodingTaskOwner owner) : IDisposable
    {
        private bool _closed;
        public void Dispose()
        {
            lock (owner._gate)
            {
                if (_closed) return;
                _closed = true;
                if (--owner._writers == 0 && owner._retired) owner.ReleaseExclusion();
            }
        }
    }

    private void ReleaseExclusion() => exclusion.Dispose();
}
