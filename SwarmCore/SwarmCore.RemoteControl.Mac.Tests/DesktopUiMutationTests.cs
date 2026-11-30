using System.Collections.Concurrent;

namespace SwarmCore.RemoteControl.Mac.Tests;

public sealed class DesktopUiMutationTests
{
    private sealed class Queue : IDesktopUiDispatcher
    {
        public bool CheckAccess { get; set; }
        public bool ThrowAfterPost { get; set; }
        public BlockingCollection<Action> Pending { get; } = new();
        public void Post(Action action)
        {
            Pending.Add(action);
            if (ThrowAfterPost) throw new InvalidOperationException("post failed");
        }
    }

    [Fact]
    public async Task Worker_posts_without_holding_gate_and_main_callback_can_reenter()
    {
        var queue = new Queue(); var gate = new object(); var workerThread = 0;
        var task = Task.Run(() => { workerThread = Environment.CurrentManagedThreadId;
            return DesktopUiMutation.Run(queue, gate, () =>
            {
                Assert.NotEqual(workerThread, Environment.CurrentManagedThreadId);
                Assert.True(Monitor.IsEntered(gate));
                lock (gate) return 42;
            }); });
        var callback = queue.Pending.Take();
        Assert.True(Monitor.TryEnter(gate)); Monitor.Exit(gate);
        callback();
        Assert.Equal(42, await task);
    }

    [Fact]
    public void Main_thread_runs_inline_without_post()
    {
        var queue = new Queue { CheckAccess = true }; var thread = Environment.CurrentManagedThreadId;
        Assert.Equal(thread, DesktopUiMutation.Run(queue, new object(), () => Environment.CurrentManagedThreadId));
        Assert.Empty(queue.Pending);
    }

    [Fact]
    public async Task Queue_timeout_prevents_late_action()
    {
        var queue = new Queue(); var called = 0;
        var task = Task.Run(() => DesktopUiMutation.Run(queue, new object(), () => ++called, TimeSpan.FromMilliseconds(20)));
        var callback = queue.Pending.Take();
        await Assert.ThrowsAsync<DesktopAutomationException>(async () => await task);
        callback(); Assert.Equal(0, called);
    }

    [Fact]
    public async Task Post_that_enqueues_then_throws_cancels_callback()
    {
        var queue = new Queue { ThrowAfterPost = true }; var called = 0;
        var task = Task.Run(() => DesktopUiMutation.Run(queue, new object(), () => ++called));
        var callback = queue.Pending.Take();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await task);
        callback(); Assert.Equal(0, called);
    }

    [Fact]
    public async Task Entered_native_call_does_not_return_early_after_queue_deadline()
    {
        var queue = new Queue(); using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var task = Task.Run(() => DesktopUiMutation.Run(queue, new object(), () =>
        { entered.Set(); release.Wait(); return 7; }, TimeSpan.FromSeconds(1)));
        var callback = queue.Pending.Take();
        var native = Task.Factory.StartNew(callback, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        await Task.Delay(1100); Assert.False(task.IsCompleted);
        release.Set(); Assert.Equal(7, await task); await native;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Main_admission_never_waits_for_a_worker_held_gate(bool inline)
    {
        var queue = new Queue { CheckAccess = inline }; var gate = new object();
        using var locked = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var holder = Task.Run(() => { lock (gate) { locked.Set(); release.Wait(); } });
        Assert.True(locked.Wait(TimeSpan.FromSeconds(2)));
        var task = Task.Run(() => DesktopUiMutation.Run<int>(queue, gate, () => throw new Exception("must not enter")));
        if (!inline) queue.Pending.Take()();
        try { await Assert.ThrowsAsync<DesktopAutomationException>(async () => await task.WaitAsync(TimeSpan.FromSeconds(2))); }
        finally { release.Set(); await holder; }
    }

    [Fact]
    public async Task Queued_identity_and_disposal_are_rechecked_at_entry()
    {
        var queue = new Queue(); var identity = 1;
        var task = Task.Run(() => DesktopUiMutation.Run(queue, new object(), () =>
        { if (identity != 1) throw new ObjectDisposedException("native target"); return 1; }));
        var callback = queue.Pending.Take(); identity = 2; callback();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await task);
    }

    [Fact]
    public async Task Entered_error_is_preserved_without_no_effect_claim()
    {
        var queue = new Queue(); var expected = new InvalidOperationException("possibly acted");
        var task = Task.Run(() => DesktopUiMutation.Run<int>(queue, new object(), () => throw expected));
        queue.Pending.Take()();
        Assert.Same(expected, await Assert.ThrowsAsync<InvalidOperationException>(async () => await task));
    }

    [Fact]
    public void Missing_host_dispatcher_refuses_self_mutation()
    {
        var called = false;
        Assert.Throws<DesktopAutomationException>(() => DesktopUiMutation.Run(null, new object(), () => called = true));
        Assert.False(called);
    }
}
