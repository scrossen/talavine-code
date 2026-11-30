namespace SwarmCore.RemoteControl;

/// <summary>The native host's UI queue. Post must not execute on a worker thread.</summary>
public interface IDesktopUiDispatcher
{
    bool CheckAccess { get; }
    void Post(Action action);
}

/// <summary>
/// Admits a synchronous native mutation on the UI queue without holding the adapter lock while waiting.
/// Only work that has not entered may expire. Once entered, completion (including errors) is awaited:
/// returning early would allow an unowned native action to happen after a reported timeout.
/// </summary>
public static class DesktopUiMutation
{
    public static T Run<T>(IDesktopUiDispatcher? dispatcher, object gate, Func<T> mutation,
        TimeSpan? queueTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(mutation);
        var timeout = queueTimeout ?? TimeSpan.FromSeconds(2);
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(queueTimeout));
        if (dispatcher is null)
            throw new DesktopAutomationException("This host has no UI dispatcher for actions on its own process.", FailureCategories.Unsupported);
        if (dispatcher.CheckAccess) return Enter();

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = 0; // queued=0, entered=1, cancelled=2
        void Posted()
        {
            if (Interlocked.CompareExchange(ref state, 1, 0) != 0) return;
            try { completion.TrySetResult(Enter()); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }
        try { dispatcher.Post(Posted); }
        catch
        {
            // A dispatcher may enqueue and then throw. Never let that callback act later.
            if (Interlocked.CompareExchange(ref state, 2, 0) == 0) throw;
            return completion.Task.GetAwaiter().GetResult();
        }
        using var timer = new CancellationTokenSource();
        var deadline = Task.Delay(timeout, timer.Token);
        if (Task.WhenAny(completion.Task, deadline).GetAwaiter().GetResult() != completion.Task)
        {
            if (Interlocked.CompareExchange(ref state, 2, 0) == 0)
                throw new DesktopAutomationException("The host UI queue did not admit the action in time; the queued action was cancelled.", FailureCategories.AppBusy);
        }
        timer.Cancel();
        return completion.Task.GetAwaiter().GetResult();

        T Enter()
        {
            // Never block the UI thread on an AX read whose callback could itself need the UI thread.
            if (!Monitor.TryEnter(gate))
                throw new DesktopAutomationException("Desktop automation is busy; the UI action was not admitted.", FailureCategories.AppBusy);
            try { return mutation(); }
            finally { Monitor.Exit(gate); }
        }
    }
}
