using Microsoft.Extensions.Logging;
using SwarmCore.Coding.Files;

namespace SwarmCode.Hosting;

/// <summary>One profile's process-local drafts and the private copies imported for them.</summary>
public sealed class SessionComposerDraftHost : IAsyncDisposable
{
    private readonly SwarmCodeDataPaths _paths;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _sweep;
    private readonly object _gate = new();
    private readonly HashSet<Task> _cleanups = [];
    private readonly HashSet<Task> _imports = [];
    private readonly HashSet<ImportHold> _reservations = [];
    private bool _closed, _cleanupSealed;
    public int PendingCleanupCount { get { lock (_gate) return _cleanups.Count; } }
    public int LateReleaseAdoptions { get; private set; }
    private Task? _disposeTask;
    private readonly List<Exception> _cleanupFailures = [];
    public SessionComposerDraftStore Store { get; }
    public SessionComposerDraftHost(SwarmCodeDataPaths paths, ILogger logger, SessionComposerDraftStore? store = null)
    {
        _paths = paths; _logger = logger; Store = store ?? new();
        _sweep = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
            try { while (await timer.WaitForNextTickAsync(_lifetime.Token).ConfigureAwait(false)) Store.Sweep(); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        });
    }
    public sealed record Import(CodingAttachment File, IDisposable Reservation) : IDisposable
    { public void Dispose() => Reservation.Dispose(); }
    public Task<Import> ImportAsync(string conversationId, string name, Stream input, CodingAttachmentOptions? limits = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            var task = Task.Run(async () =>
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
                var file = await new AttachmentStore(_paths, limits).ImportAsync(conversationId, name, input, lifetime.Token).ConfigureAwait(false);
                // Only this fresh import grants deletion authority. Arbitrary descriptors do not.
                Action release = () => QueueRelease(file);
                IDisposable reservation;
                try { reservation = Store.RegisterAttachment(conversationId, file, release); }
                catch { release(); throw; }
                var hold = new ImportHold(this, reservation);
                lock (_gate)
                {
                    if (!_closed) { _reservations.Add(hold); return new Import(file, hold); }
                }
                hold.Dispose();
                throw new OperationCanceledException(_lifetime.Token);
            });
            _imports.Add(task);
            _ = task.ContinueWith(done => { lock (_gate) _imports.Remove(done); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }
    }
    private sealed class ImportHold(SessionComposerDraftHost owner, IDisposable reservation) : IDisposable
    {
        private IDisposable? _reservation = reservation;
        public void Dispose()
        {
            var held = Interlocked.Exchange(ref _reservation, null);
            if (held is null) return;
            lock (owner._gate) owner._reservations.Remove(this);
            held.Dispose();
        }
    }
    private void QueueRelease(CodingAttachment file)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            // Shutdown adopted outstanding/uncertain sends into the session lifetime.
            // A defensive late release also adopts its own copy; never start new cleanup
            // after the host has sealed/drained its owned producers.
            if (_cleanupSealed) { LateReleaseAdoptions++; return; }
            _cleanups.Add(completion.Task);
        }
        _ = Task.Run(() =>
        {
            Exception? failure = null;
            try
            {
                var path = file.LocalPath;
                var folder = Path.GetDirectoryName(path)!;
                for (var part = new DirectoryInfo(folder); part is not null; part = part.Parent)
                    if (part.LinkTarget is not null) throw new IOException("An unsent attachment path was replaced by a link.");
                if (File.Exists(path))
                {
                    if (new FileInfo(path).LinkTarget is not null) throw new IOException("An unsent attachment was replaced by a link.");
                    CodingAttachments.VerifyAsync(file).GetAwaiter().GetResult();
                    File.Delete(path);
                }
                if (Directory.Exists(folder)) Directory.Delete(folder);
            }
            catch (Exception exception) { failure = exception; }
            finally
            {
                if (failure is not null)
                    try { _logger.LogError(failure, "Could not clean an unsent attachment copy"); } catch { /* logging cannot break ownership bookkeeping */ }
                lock (_gate)
                {
                    if (failure is not null && _cleanupFailures.Count < 20) _cleanupFailures.Add(failure);
                    completion.TrySetResult();
                    _cleanups.Remove(completion.Task);
                }
            }
        });
    }
    public async Task DrainCleanupAsync()
    {
        while (true)
        {
            Task[] tasks;
            lock (_gate)
            {
                tasks = _cleanups.ToArray();
                if (tasks.Length == 0)
                {
                    if (_cleanupFailures.Count > 0) throw new AggregateException("Unsent attachment cleanup failed.", _cleanupFailures);
                    return;
                }
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
    }
    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_disposeTask ??= CloseAsync());
    }
    private async Task CloseAsync()
    {
        _closed = true;
        _lifetime.Cancel();
        Task[] imports;
        lock (_gate) imports = _imports.ToArray();
        var failures = new List<Exception>();
        try
        {
            try { await _sweep.ConfigureAwait(false); } catch (Exception exception) { failures.Add(exception); }
            // Intake callers receive their own import failures; still drain each admitted producer.
            try { await Task.WhenAll(imports).ConfigureAwait(false); } catch { }
            try { Store.Dispose(); } catch (Exception exception) { failures.Add(exception); }
            ImportHold[] holds;
            lock (_gate) holds = _reservations.ToArray();
            foreach (var hold in holds)
                try { hold.Dispose(); } catch (Exception exception) { failures.Add(exception); }
            lock (_gate) _cleanupSealed = true;
            try { await DrainCleanupAsync().ConfigureAwait(false); } catch (Exception exception) { failures.Add(exception); }
        }
        finally { _lifetime.Dispose(); }
        if (failures.Count > 0) throw new AggregateException("Draft host shutdown cleanup failed.", failures);
    }
}
