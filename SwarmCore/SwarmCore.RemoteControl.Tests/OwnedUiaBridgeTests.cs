using System.Reflection;
using SwarmCore.RemoteControl.Windows;

namespace SwarmCore.RemoteControl.Tests;

public sealed class OwnedUiaBridgeTests
{
    [Fact]
    public async Task OriginalUiaQueueFetchAndApartmentCleanupStayOwnedAfterCallerTimeout()
    {
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var adapter = DispatchProxy.Create<IDesktopAutomation, UiaReadProxy>();
        var proxy = (UiaReadProxy)adapter; proxy.Entered = entered; proxy.Release = release;
        using var owner = new NativeDesktopReadOwner(() => adapter, TimeSpan.FromMilliseconds(80));
        var lease = owner.CreateLease();
        var read = Task.Run(() => Assert.Throws<DesktopAutomationException>(() => lease.GetControls(1, new())));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            await read.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(owner.Status.Pending); Assert.Equal(0, proxy.Cleanups);
            Assert.False(proxy.FetchReturned);
            Assert.Throws<DesktopAutomationException>(() => owner.CreateLease().GetControls(1, new()));
        }
        finally { release.Set(); }
        Assert.True(SpinWait.SpinUntil(() => !owner.Status.Pending, TimeSpan.FromSeconds(3)));
        Assert.True(proxy.FetchReturned); Assert.Equal(1, proxy.Cleanups);
        Assert.Equal(proxy.FetchThread, proxy.CleanupThread);
    }

    public class UiaReadProxy : DispatchProxy, IDisposable
    {
        private readonly UiaWorker worker = new("pure blocked UIA queue regression");
        public ManualResetEventSlim Entered = null!, Release = null!;
        public int FetchThread, CleanupThread, Cleanups;
        public bool FetchReturned;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IDesktopAutomation.GetControls))
                return worker.Invoke<IReadOnlyList<ControlInfo>>(() =>
                {
                    FetchThread = Environment.CurrentManagedThreadId;
                    Entered.Set(); Release.Wait(); FetchReturned = true;
                    return [];
                });
            if (method.Name == "get_LastWalkWasTruncated") return false;
            if (method.Name == "get_LastWalkTruncationReason") return null;
            throw new InvalidOperationException("Unexpected synthetic UIA method.");
        }
        public void Dispose() => worker.Dispose(() => { CleanupThread = Environment.CurrentManagedThreadId; Interlocked.Increment(ref Cleanups); });
    }
}
