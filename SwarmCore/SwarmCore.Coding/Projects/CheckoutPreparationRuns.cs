namespace SwarmCore.Coding.Projects;

/// <summary>One bounded operation per owned task. The caller can leave the view without cancelling its work.</summary>
public sealed class CheckoutPreparationRuns
{
    private readonly object _gate = new();
    private CheckoutPreparationActivity? _activity;
    private CancellationTokenSource? _stop;
    public CheckoutPreparationActivity? Activity { get { lock (_gate) return _activity; } }

    public (Guid Id, Task<CheckoutPreparationResult> Completion) Start(string directory, CancellationToken lifetime,
        Func<Action<string, int, int>, CancellationToken, Task<CheckoutPreparationResult>> run)
    {
        lock (_gate)
        {
            if (_stop is not null) throw new InvalidOperationException("A checkout preparation is already running for this task.");
            lifetime.ThrowIfCancellationRequested();
            var id = Guid.NewGuid();
            var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            _stop = stop;
            _activity = new(id, directory, "checking", 0, 0);
            var completion = Task.Run(async () =>
            {
                try
                {
                    var result = await run((phase, step, total) =>
                    {
                        lock (_gate) _activity = _activity! with { Phase = phase, Step = step, TotalSteps = total };
                    }, stop.Token).ConfigureAwait(false);
                    lock (_gate) _activity = _activity! with { Phase = "passed", Result = result };
                    return result;
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    lock (_gate) _activity = _activity! with { Phase = "stopped", Message = "Checkout preparation stopped." };
                    throw;
                }
                catch
                {
                    lock (_gate) _activity = _activity! with { Phase = "failed", Message = "Preparation could not complete. Check the reviewed commands, test report and task permissions." };
                    throw;
                }
                finally
                {
                    lock (_gate) { _stop = null; stop.Dispose(); }
                }
            });
            _ = completion.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return (id, completion);
        }
    }

    public void Stop(Guid id)
    {
        lock (_gate)
        {
            if (_activity?.RunId != id || _stop is null) throw new InvalidOperationException("The selected preparation is no longer running.");
            _stop.Cancel();
        }
    }
}
