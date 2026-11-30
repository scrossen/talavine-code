using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.RemoteControl;
using SwarmCore.RemoteControl.Platform;

namespace SwarmCode.Hosting.Tests;

public sealed class NativeDesktopReadHostingTests
{
    [Fact]
    public async Task DisposingAndRecreatingActualDesktopProvidersCannotReplacePendingOwner()
    {
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var created = 0;
        BlockedReadProxy? original = null;
        using var owner = new NativeDesktopReadOwner(() =>
        {
            Interlocked.Increment(ref created);
            var adapter = DispatchProxy.Create<IDesktopAutomation, BlockedReadProxy>();
            original = (BlockedReadProxy)adapter; original.Entered = entered; original.Release = release;
            return adapter;
        }, TimeSpan.FromSeconds(5));
        ServiceProvider Provider()
        {
            var services = new ServiceCollection();
            services.AddSingleton(owner); // Externally owned instance, as in AppState/CLI.
            services.AddDesktopControl(_ => Path.GetTempPath());
            return services.BuildServiceProvider();
        }
        var first = Provider();
        var desktop = first.GetRequiredService<IDesktopAutomation>();
        var read = Task.Run(() => Assert.Throws<OperationCanceledException>(() => desktop.GetWindow(1)));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            first.Dispose();
            await read.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(owner.Status.Pending);
            using var second = Provider();
            Assert.Same(owner, second.GetRequiredService<NativeDesktopReadOwner>());
            var replacement = second.GetRequiredService<IDesktopAutomation>();
            Assert.Throws<DesktopAutomationException>(() => replacement.GetWindow(1));
            Assert.Throws<DesktopAutomationException>(() => replacement.PressKeys("enter"));
            Assert.Equal(1, created); Assert.Equal(0, original!.Disposals); Assert.Equal(0, original.Inputs);
        }
        finally { release.Set(); first.Dispose(); }
        Assert.True(SpinWait.SpinUntil(() => !owner.Status.Pending, TimeSpan.FromSeconds(2)));
        Assert.Equal(1, original!.Disposals);
        Assert.True(owner.Status.NeedsFreshObservation);
    }

    public class BlockedReadProxy : DispatchProxy, IDisposable
    {
        public ManualResetEventSlim Entered = null!, Release = null!;
        public int Disposals, Inputs;
        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            if (method!.Name == nameof(IDesktopAutomation.GetWindow))
            {
                Entered.Set(); Release.Wait();
                return new WindowInfo(1, "Fixture", "fixture", 1, new(0, 0, 100, 100), false, true, 1);
            }
            if (method.Name == nameof(IDesktopAutomation.PressKeys)) { Inputs++; return null; }
            throw new InvalidOperationException("Unexpected synthetic desktop method: " + method.Name);
        }
        public void Dispose() => Interlocked.Increment(ref Disposals);
    }
}
