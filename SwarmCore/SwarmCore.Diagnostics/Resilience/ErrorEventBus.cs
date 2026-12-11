using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace SwarmCore.Diagnostics.Resilience;

/// <summary>
/// Channel-based error event bus. Singleton.
/// Subscribers register with filter predicates. Unhandled errors flow to the supervisor
/// via GetUnhandledErrorsAsync().
/// </summary>
public class ErrorEventBus : IErrorEventBus
{
    private readonly Channel<ErrorEvent> _unhandledChannel;
    private readonly ConcurrentBag<Subscription> _subscribers = [];
    private readonly ConcurrentQueue<ErrorEvent> _recentErrors = new();
    private readonly ILogger<ErrorEventBus> _logger;

    private const int MaxRecentErrors = 100;
    private const int UnhandledChannelCapacity = 200;

    public ErrorEventBus(ILogger<ErrorEventBus> logger)
    {
        _logger = logger;
        _unhandledChannel = Channel.CreateBounded<ErrorEvent>(
            new BoundedChannelOptions(UnhandledChannelCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest
            });
    }

    public void Publish(ErrorEvent error)
    {
        try
        {
            // Track recent errors for dashboard
            _recentErrors.Enqueue(error);
            while (_recentErrors.Count > MaxRecentErrors)
                _recentErrors.TryDequeue(out _);

            // Route to matching subscribers
            var handled = false;
            foreach (var sub in _subscribers)
            {
                if (sub.IsDisposed) continue;

                try
                {
                    if (sub.Filter(error))
                    {
                        // Fire-and-forget the handler — we don't await subscriber completion
                        _ = RunSubscriberAsync(sub, error);
                        handled = true;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error event bus subscriber filter threw");
                }
            }

            if (!handled)
            {
                error.WasHandled = false;
                // Write to unhandled channel for supervisor
                if (!_unhandledChannel.Writer.TryWrite(error))
                {
                    _logger.LogWarning(
                        "Unhandled error channel full, dropping oldest. Source={Source}, Operation={Op}",
                        error.Source, error.OperationName);
                }
            }

            _logger.LogDebug(
                "Published error event: Source={Source}, Operation={Op}, Classification={Class}, Handled={Handled}",
                error.Source, error.OperationName, error.Classification, handled);
        }
        catch (Exception ex)
        {
            // Publish must NEVER throw — this is a safety net
            _logger.LogError(ex, "Critical: ErrorEventBus.Publish threw unexpectedly");
        }
    }

    public IDisposable Subscribe(Func<ErrorEvent, bool> filter, Func<ErrorEvent, Task> handler)
    {
        var subscription = new Subscription(filter, handler);
        _subscribers.Add(subscription);
        _logger.LogDebug("New error event bus subscriber registered");
        return subscription;
    }

    public async IAsyncEnumerable<ErrorEvent> GetUnhandledErrorsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var error in _unhandledChannel.Reader.ReadAllAsync(ct))
        {
            yield return error;
        }
    }

    public IReadOnlyList<ErrorEvent> GetRecentErrors(int limit = 50)
    {
        return _recentErrors.Reverse().Take(limit).ToList();
    }

    private async Task RunSubscriberAsync(Subscription sub, ErrorEvent error)
    {
        try
        {
            await sub.Handler(error);
            error.WasHandled = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Error event subscriber failed for Source={Source}, Operation={Op}",
                error.Source, error.OperationName);
        }
    }

    private sealed class Subscription : IDisposable
    {
        public Func<ErrorEvent, bool> Filter { get; }
        public Func<ErrorEvent, Task> Handler { get; }
        public bool IsDisposed { get; private set; }

        public Subscription(Func<ErrorEvent, bool> filter, Func<ErrorEvent, Task> handler)
        {
            Filter = filter;
            Handler = handler;
        }

        public void Dispose() => IsDisposed = true;
    }
}
