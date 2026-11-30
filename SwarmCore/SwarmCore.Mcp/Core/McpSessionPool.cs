namespace SwarmCore.Mcp.Core;

/// <summary>A host-owned, bounded collection of reusable MCP sessions. It never retries an operation.</summary>
public sealed class McpSessionPool<T>(int capacity = 16, TimeSpan? idleLifetime = null, TimeProvider? clock = null)
    : IAsyncDisposable, IDisposable where T : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _creation = new(1, 1);
    private readonly List<Entry> _entries = [];
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly TimeSpan _idle = idleLifetime ?? TimeSpan.FromMinutes(2);
    private readonly int _capacity = capacity > 0 && capacity <= 16 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));
    private bool _disposed;
    private long _epoch;

    internal sealed class Entry(string owner, string stamp, T value, DateTimeOffset now)
    {
        public string Owner = owner;
        public string Stamp = stamp;
        public T Value = value;
        public DateTimeOffset LastUsed = now;
        public int Users;
        public bool Retired;
        public bool Closing;
    }

    public sealed class Lease : IAsyncDisposable
    {
        private readonly McpSessionPool<T> _pool;
        private Entry? _entry;
        internal Lease(McpSessionPool<T> pool, Entry entry) { _pool = pool; _entry = entry; }
        public T Value => _entry is { } entry ? entry.Value : throw new ObjectDisposedException(nameof(Lease));
        public void Retire() { lock (_pool._sync) { if (_entry is { } entry) entry.Retired = true; } }
        public async ValueTask DisposeAsync()
        {
            var entry = Interlocked.Exchange(ref _entry, null);
            if (entry is null) return;
            var close = false;
            lock (_pool._sync)
            {
                entry.Users--;
                entry.LastUsed = _pool._clock.GetUtcNow();
                if (entry.Users == 0 && (entry.Retired || _pool._disposed) && !entry.Closing)
                { entry.Closing = true; close = true; }
            }
            if (close) await _pool.CloseAsync([entry]).ConfigureAwait(false);
        }
    }

    public async Task<Lease> AcquireAsync(string owner, string stamp, Func<CancellationToken, Task<T>> create,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // Serialize creation only. Active sessions and lease release never wait for remote disposal
        // or another connection's initialization while holding the bookkeeping monitor.
        await _creation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<Entry> close = [];
            Lease? result = null;
            long epoch;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                epoch = _epoch;
                var now = _clock.GetUtcNow();
                foreach (var entry in _entries.ToArray())
                {
                    if (entry.Owner == owner && entry.Stamp != stamp) entry.Retired = true;
                    if (!entry.Closing && entry.Users == 0 && (entry.Retired || now - entry.LastUsed >= _idle))
                    { entry.Closing = true; close.Add(entry); }
                }
                var current = _entries.FirstOrDefault(e => !e.Closing && !e.Retired && e.Owner == owner && e.Stamp == stamp);
                if (current is not null) { current.Users++; result = new Lease(this, current); }
                else if (_entries.Count - close.Count >= _capacity)
                {
                    var oldest = _entries.Where(e => !e.Closing && e.Users == 0).MinBy(e => e.LastUsed);
                    if (oldest is null) throw new InvalidOperationException("The MCP session limit is busy. Try again after current calls finish.");
                    oldest.Closing = true; close.Add(oldest);
                }
            }
            try { await CloseAsync(close).ConfigureAwait(false); }
            catch { if (result is not null) await result.DisposeAsync().ConfigureAwait(false); throw; }
            if (result is not null)
            {
                if (ct.IsCancellationRequested) { await result.DisposeAsync().ConfigureAwait(false); ct.ThrowIfCancellationRequested(); }
                return result;
            }
            var value = await create(ct).ConfigureAwait(false);
            lock (_sync)
            {
                if (!_disposed && !ct.IsCancellationRequested && epoch == _epoch)
                {
                    var entry = new Entry(owner, stamp, value, _clock.GetUtcNow()) { Users = 1 };
                    _entries.Add(entry);
                    return new Lease(this, entry);
                }
            }
            await value.DisposeAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (_disposed) throw new ObjectDisposedException(nameof(McpSessionPool<T>));
            throw new InvalidOperationException("The MCP connection changed while it was opening. Review the current connection and try again.");
        }
        finally { _creation.Release(); }
    }

    public async ValueTask RetireOwnerAsync(string owner)
    {
        List<Entry> close = [];
        lock (_sync)
        {
            _epoch++;
            foreach (var entry in _entries.Where(e => e.Owner == owner).ToArray())
            {
                entry.Retired = true;
                if (!entry.Closing && entry.Users == 0) { entry.Closing = true; close.Add(entry); }
            }
        }
        await CloseAsync(close).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        List<Entry> close = [];
        lock (_sync)
        {
            _disposed = true;
            _epoch++;
            foreach (var entry in _entries.ToArray())
            {
                entry.Retired = true;
                if (!entry.Closing && entry.Users == 0) { entry.Closing = true; close.Add(entry); }
            }
        }
        var closing = CloseAsync(close);
        if (await Task.WhenAny(closing, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false) == closing)
            await closing.ConfigureAwait(false);
        else
            _ = closing.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // Some host containers dispose synchronously. Match the existing connector manager's
    // thread-pool handoff so transport cleanup never captures a UI synchronization context.
    public void Dispose() => Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();

    private async Task CloseAsync(IEnumerable<Entry> entries)
    {
        var results = await Task.WhenAll(entries.Select(async entry =>
        {
            try { await entry.Value.DisposeAsync().ConfigureAwait(false); return true; }
            catch { return false; }
            finally { lock (_sync) _entries.Remove(entry); }
        })).ConfigureAwait(false);
        if (results.Any(success => !success)) throw new InvalidOperationException("An MCP session could not be closed.");
    }
}
