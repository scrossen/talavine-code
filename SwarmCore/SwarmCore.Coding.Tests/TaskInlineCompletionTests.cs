using SwarmCore.Coding.TaskControl;

namespace SwarmCore.Coding.Tests;

public sealed class TaskInlineCompletionTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancel_or_deadline_releases_the_editor_while_a_late_provider_still_occupies_the_only_dispatch_slot(bool stop)
    {
        var completions = new TaskInlineCompletions();
        var owner = completions.Open();
        var other = completions.Open();
        var request = new InlineRequest(2, "completion.request", new("p","t","root","binding",Guid.NewGuid()), owner.ClientId, 1,
            Guid.NewGuid(), stop ? 5000 : 200, new(Guid.NewGuid(),"f.cs","csharp",1,new string('a',64),new(0,1),"a",""), null);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        async Task<InlineOutcome> IgnoreCancellation(CancellationToken _)
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await release.Task;
            return new("ready", "late");
        }
        var generating = completions.RunAsync(request, IgnoreCancellation, default);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            completions.Cancel(other.ClientId, 1);
            if (stop) completions.Cancel(owner.ClientId, 1);
            var result = await generating.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(stop ? "cancelled" : "held", result.State);
            if (!stop) Assert.Contains("timed out", result.Reason);
            Assert.Null(result.InsertText);
            Assert.Equal("held", (await completions.RunAsync(request with { ClientId = other.ClientId, Sequence = 2 }, IgnoreCancellation, default)).State);
            Assert.Equal("stale", (await completions.RunAsync(request, IgnoreCancellation, default)).State);
            var closing = completions.CloseAsync();
            Assert.False(closing.IsCompleted);
            release.SetResult();
            await closing.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, calls);
        }
        finally { release.TrySetResult(); await completions.CloseAsync(); }
    }

    [Fact]
    public void Expired_clients_cannot_reopen_old_requests_or_exhaust_the_client_limit()
    {
        var clock = new Clock();
        var completions = new TaskInlineCompletions(clock);
        var first = completions.Open();
        for (var i = 1; i < 32; i++) completions.Open();
        Assert.Throws<TaskControlConflictException>(() => completions.Open());
        clock.Now = first.ExpiresAt.AddSeconds(1);
        Assert.Throws<InlineLeaseExpiredException>(() => completions.Cancel(first.ClientId, 100));
        Assert.NotEqual(first.ClientId, completions.Open().ClientId);
    }
}
