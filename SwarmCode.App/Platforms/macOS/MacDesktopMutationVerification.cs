#if DEBUG
using AppKit;
using CoreGraphics;
using Foundation;
using SwarmCode.App.Platforms.macOS.Services;
using SwarmCode.App.Services;
using SwarmCore.RemoteControl;
using SwarmCore.RemoteControl.Mac;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.RemoteControl.Platform;

namespace SwarmCode.App.Platforms.macOS;

/// <summary>Explicit native fixture: no profile, model, browser, network or real message send.</summary>
internal static class MacDesktopMutationVerification
{
    public static int Run(string reportPath)
    {
        var checks = new Dictionary<string, bool>();
        var dispatcher = new RecordingDispatcher();
        NSWindow? window = null;
        NSTextField? field = null;
        NSButton? button = null;
        var exit = 1;
        string? error = null;
        var stopwatch = Stopwatch.StartNew();
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        void Start()
        {
            try { StartCore(); }
            catch (Exception ex) { error = ex.ToString(); _ = Task.Run(FinishAsync); }
        }
        async Task FinishAsync()
        {
            try
            {
                var assembly = typeof(MacDesktopAutomation).Assembly;
                var elapsed = stopwatch.Elapsed;
                File.WriteAllText(reportPath, JsonSerializer.Serialize(new
                {
                    passed = exit == 0, checks, error, pid = Environment.ProcessId,
                    scope = "Visible owned native fixture only; minimized-window capture/restore remains unqualified and parked.",
                    elapsedSeconds = elapsed.TotalSeconds,
                    cpuSeconds = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalSeconds,
                    nativeCallbackCount = dispatcher.ThreadChecks.Count,
                    assemblyLocation = assembly.Location,
                    assemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location))).ToLowerInvariant(),
                    profileCalls = 0, modelCalls = 0, networkCalls = 0, realMessageSends = 0,
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex) { exit = 1; Console.Error.WriteLine("Fixture report failed: " + ex); }
            finally
            {
                await DesktopPlatform.InvokeAsync(() =>
                {
                    NSApplication.SharedApplication.Stop(null);
                    // Stop changes the run-loop flag; wake an idle nextEvent wait so Main reaches its cleanup.
                    using var wake = NSEvent.OtherEvent(NSEventType.ApplicationDefined, CGPoint.Empty,
                        (NSEventModifierMask)0, 0, IntPtr.Zero, null, 0, IntPtr.Zero, IntPtr.Zero);
                    NSApplication.SharedApplication.PostEvent(wake, true);
                });
            }
        }
        void StartCore()
        {
        window = new NSWindow(new CGRect(200, 200, 480, 220),
            NSWindowStyle.Titled | NSWindowStyle.Closable | NSWindowStyle.Miniaturizable,
            NSBackingStore.Buffered, false) { Title = "Desktop mutation owned fixture", ReleasedWhenClosed = false };
        field = new NSTextField(new CGRect(20, 110, 400, 30)) { StringValue = "owned fixture initial" };
        button = new NSButton(new CGRect(20, 50, 180, 30)) { Title = "Owned fixture invoke" };
        var invoked = 0;
        button.Activated += (_, _) => invoked++;
        window.ContentView!.AddSubview(field);
        window.ContentView.AddSubview(button);
        window.MakeKeyAndOrderFront(null);
        NSApplication.SharedApplication.ActivationPolicy = NSApplicationActivationPolicy.Regular;
        NSApplication.SharedApplication.ActivateIgnoringOtherApps(true);
        var ownedHandle = (long)window.WindowNumber;
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() => _ = Task.Run(async () =>
        {
            try
            {
                if (!MacDesktopAutomation.IsAccessibilityTrusted)
                    throw new InvalidOperationException("Existing Accessibility permission is unavailable; fixture does not request a grant.");
                var services = new ServiceCollection();
                services.AddSingleton<IDesktopUiDispatcher>(dispatcher);
                using var nativeOwner = DesktopAutomationFactory.CreateReadOwner(dispatcher);
                services.AddSingleton(nativeOwner);
                services.AddDesktopControl(_ => Path.GetTempPath()); // no capture files/session constructed
                using var provider = services.BuildServiceProvider();
                var desktop = provider.GetRequiredService<IDesktopAutomation>();
                var owned = desktop.GetWindow(ownedHandle) ?? throw new InvalidOperationException("Owned fixture window is not published.");
                if (owned.ProcessId != Environment.ProcessId) throw new InvalidOperationException("Owned fixture window identity changed.");
                checks["ownedWindowIdentity"] = owned.Handle == ownedHandle;
                checks["workerIsNotMain"] = !NSThread.IsMain;
                checks["focus"] = desktop.FocusWindow(owned.Handle);
                var controls = desktop.GetControls(owned.Handle, new ControlQuery { IncludeUnnamed = true });
                var edit = controls.Single(c => c.ControlType == "edit");
                var press = controls.Single(c => c.Name == "Owned fixture invoke");
                var root = controls.First(c => c.ControlType == "window");
                checks["descendantTrue"] = desktop.IsControlDescendant(owned.Handle, root.RuntimeKey, edit.RuntimeKey);
                checks["descendantFalse"] = !desktop.IsControlDescendant(owned.Handle, press.RuntimeKey, edit.RuntimeKey);
                checks["instanceBound"] = !string.IsNullOrEmpty(edit.InstanceId);
                const string canary = "OWNED_UI_THREAD_FIXTURE";
                var set = desktop.PerformActionOnInstance(owned.Handle, edit.RuntimeKey, edit.InstanceId!, ControlAction.SetValue, canary);
                checks["set"] = set.Succeeded;
                checks["nativeValue"] = await DesktopPlatform.InvokeAsync(() => field.StringValue == canary);
                var focused = desktop.PerformActionOnInstance(owned.Handle, edit.RuntimeKey, edit.InstanceId!, ControlAction.Focus);
                checks["controlFocus"] = focused.Succeeded;
                try
                {
                    desktop.PerformActionOnInstance(owned.Handle, edit.RuntimeKey, Guid.NewGuid().ToString("N"), ControlAction.SetValue, "MUST_NOT_APPEAR");
                    checks["staleRefused"] = false;
                }
                catch (DesktopAutomationException) { checks["staleRefused"] = true; }
                checks["staleDidNotMutate"] = await DesktopPlatform.InvokeAsync(() => field.StringValue == canary);
                checks["invoke"] = desktop.PerformActionOnInstance(owned.Handle, press.RuntimeKey, press.InstanceId!, ControlAction.Invoke).Succeeded;
                checks["nativeInvokeCount"] = await DesktopPlatform.InvokeAsync(() => invoked == 1);
                checks["clear"] = desktop.PerformActionOnInstance(owned.Handle, edit.RuntimeKey, edit.InstanceId!, ControlAction.SetValue, "").Succeeded;
                checks["nativeCleared"] = await DesktopPlatform.InvokeAsync(() => field.StringValue.Length == 0);
                var image = desktop.CaptureWindow(owned.Handle);
                checks["visibleOwnedCapture"] = image.Width > 0 && image.Height > 0;
                checks["nativeStillVisible"] = await DesktopPlatform.InvokeAsync(() => !window.IsMiniaturized);
                checks["allMutationCallbacksMain"] = dispatcher.ThreadChecks.Count > 0 && dispatcher.ThreadChecks.All(x => x);
                checks["mainQueueResponsive"] = await DesktopPlatform.InvokeAsync(() => NSThread.IsMain);
                exit = checks.Values.All(x => x) ? 0 : 1;
            }
            catch (Exception ex) { error = ex.ToString(); }
            finally
            {
                await FinishAsync();
            }
        }));
        }
        using var applicationDelegate = new FixtureDelegate(Start);
        NSApplication.SharedApplication.Delegate = applicationDelegate;
        try { NSApplication.Main([]); }
        finally
        {
            NSApplication.SharedApplication.Delegate = null;
            window?.OrderOut(null);
            button?.Dispose();
            field?.Dispose();
            window?.Dispose();
        }
        return exit;
    }

    private sealed class FixtureDelegate(Action start) : NSApplicationDelegate
    {
        public override void DidFinishLaunching(NSNotification notification) => start();
    }

    private sealed class RecordingDispatcher : IDesktopUiDispatcher
    {
        private readonly MacDesktopUiDispatcher inner = new();
        public List<bool> ThreadChecks { get; } = [];
        public bool CheckAccess => inner.CheckAccess;
        public void Post(Action action) => inner.Post(() => { ThreadChecks.Add(NSThread.IsMain); action(); });
    }
}
#endif
