#if DEBUG
using AppKit;
using CoreGraphics;
using Foundation;
using Microsoft.Extensions.DependencyInjection;
using SwarmCode.App.Services;
using SwarmCore.RemoteControl;
using SwarmCore.RemoteControl.Agent;
using SwarmCore.RemoteControl.Mac;
using SwarmCore.RemoteControl.Platform;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace SwarmCode.App.Platforms.macOS.Services;

/// <summary>Signed native test of an owned secure field. Never accesses an OS authorization dialog or a user's vault.</summary>
internal static class MacSecretDispatchVerification
{
    private sealed class Slots(DesktopSecretRequirement requirement, string value) : IDesktopSecretSlots
    {
        public int Reads;
        public IReadOnlyCollection<string> SlotNames => ["fixture"];
        public DesktopSecretRequirement? GetRequirement(string slot) => slot == "fixture" ? requirement : null;
        public Task<string?> ResolveAsync(string slot, CancellationToken ct) => throw new InvalidOperationException();
        public Task<string?> ResolveBoundAsync(string slot, DesktopSecretRequirement target, CancellationToken ct)
        {
            if (slot != "fixture" || target != requirement) return Task.FromResult<string?>(null);
            Reads++;
            return Task.FromResult<string?>(value);
        }
    }

    public static int Run(string reportPath)
    {
        var checks = new Dictionary<string, bool>();
        var exit = 1;
        string? error = null;
        NSWindow? window = null;
        NSSecureTextField? field = null;
        NSTextField? ordinary = null;
        NSButton? confirm = null;
        var confirmations = 0;
        void Start()
        {
            window = new NSWindow(new CGRect(240, 240, 460, 200), NSWindowStyle.Titled | NSWindowStyle.Closable,
                NSBackingStore.Buffered, false) { Title = "Talavine private dispatch test", ReleasedWhenClosed = false, Level = NSWindowLevel.Floating };
            field = new NSSecureTextField(new CGRect(20, 100, 400, 30));
            ordinary = new NSTextField(new CGRect(20, 50, 400, 30)) { StringValue = "ordinary field" };
            window.ContentView!.AddSubview(field);
            window.ContentView.AddSubview(ordinary);
            confirm = new NSButton(new CGRect(280, 10, 140, 30)) { Title = "Confirm fixture", KeyEquivalent = "\r", Enabled = false };
            confirm.Activated += (_, _) => confirmations++;
            window.ContentView.AddSubview(confirm);
            window.MakeKeyAndOrderFront(null);
            NSApplication.SharedApplication.ActivationPolicy = NSApplicationActivationPolicy.Regular;
            NSApplication.SharedApplication.ActivateIgnoringOtherApps(true);
            var handle = (long)window.WindowNumber;
            NSApplication.SharedApplication.BeginInvokeOnMainThread(() => _ = Task.Run(async () =>
            {
                try
                {
                    checks["accessibilityTrusted"] = MacDesktopAutomation.IsAccessibilityTrusted;
                    checks["nativeAuthorizationInterop"] = SwarmCode.Hosting.Secrets.MacAuthorizationNativeRequest.VerifyInteropContract();
                    if (!checks["accessibilityTrusted"]) throw new InvalidOperationException("Accessibility unavailable");
                    var services = new ServiceCollection();
                    var dispatcher = new MacDesktopUiDispatcher();
                    services.AddSingleton<IDesktopUiDispatcher>(dispatcher);
                    using var nativeOwner = DesktopAutomationFactory.CreateReadOwner(dispatcher);
                    services.AddSingleton(nativeOwner);
                    services.AddDesktopControl(_ => Path.GetTempPath());
                    using var provider = services.BuildServiceProvider();
                    var native = provider.GetRequiredService<IDesktopAutomation>();
                    checks["floatingWindowDiscovered"] = native.GetWindows().Any(w => w.Handle == handle && w.ProcessId == Environment.ProcessId);
                    var controls = native.GetControls(handle, new ControlQuery { IncludeUnnamed = true });
                    var secure = controls.Single(c => c.IsPassword);
                    var plain = controls.Single(c => c.ControlType == "edit" && !c.IsPassword);
                    checks["nativeSecureFieldWritable"] = !secure.IsReadOnly && secure.SupportedActions.Contains(ControlAction.SetValue);
                    var requirement = MacDesktopAutomation.CurrentProcessRequirement();
                    var canary = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
                    var slots = new Slots(requirement, canary);
                    var session = new RemoteControlSession(native, new RemoteControlSessionOptions { CaptureDirectory = Path.GetTempPath(), UserIdleRequired = TimeSpan.Zero });
                    var tools = new DesktopControlTools(session, slots);
                    var listed = session.Execute(new RemoteCommand(CommandKind.ListControls) { Window = new WindowSelector(Handle: handle) });
                    var listing = listed.Data as ControlListing ?? throw new InvalidOperationException("No native control listing");
                    var secureAlias = listing.Controls.Single(c => c.Control.IsPassword).Alias;
                    var plainAlias = listing.Controls.Single(c => c.Control.ControlType == "edit" && !c.Control.IsPassword).Alias;
                    checks["rawRefused"] = !(await tools.InputAsync(new("type", Secret: "fixture"))).Ok && slots.Reads == 0;
                    checks["ordinaryRefusedBeforeRead"] = !(await tools.ActAsync(new(plainAlias, "set", handle.ToString(), Secret: "fixture"))).Ok && slots.Reads == 0;
                    var wrongSlots = new Slots(new("anchor apple and identifier \"com.apple.SecurityAgent\""), canary);
                    var wrongTools = new DesktopControlTools(session, wrongSlots);
                    checks["wrongSignatureRefusedBeforeRead"] = !(await wrongTools.ActAsync(new(secureAlias, "set", handle.ToString(), Secret: "fixture"))).Ok && wrongSlots.Reads == 0;
                    var target = native.InspectSecretTarget(handle, secure.RuntimeKey, secure.InstanceId!, requirement);
                    checks["expiredRefused"] = !native.DeliverSecret(target with { ObservedTimestamp = Stopwatch.GetTimestamp() - 30 * Stopwatch.Frequency }, canary).Dispatched;
                    try { checks["replacedInstanceRefused"] = !native.DeliverSecret(target with { InstanceId = "obsolete-instance" }, canary).Dispatched; }
                    catch (DesktopAutomationException) { checks["replacedInstanceRefused"] = true; }
                    var initialButton = native.GetDefaultControl(handle);
                    checks["confirmationInitiallyDisabled"] = initialButton is { IsEnabled: false };
                    checks["disabledConfirmationAllowsPasswordEntry"] = AuthorizationPromptControls.CanEnterPassword(secure, initialButton);
                    checks["disabledConfirmationCannotSubmit"] = !AuthorizationPromptControls.CanConfirm(initialButton);
                    var result = await tools.ActAsync(new(secureAlias, "set", handle.ToString(), Secret: "fixture"));
                    checks["boundDispatchSucceeded"] = result.Ok && result.Dispatched && slots.Reads == 1;
                    checks["doesNotClaimAuthentication"] = result.OutcomeUncertain && result.Outcome == "issued, not verified";
                    checks["receiptRedacted"] = !JsonSerializer.Serialize(result).Contains(canary, StringComparison.Ordinal);
                    checks["nativePasswordMatches"] = await DesktopPlatform.InvokeAsync(() => field.StringValue == canary);
                    checks["observationRedacted"] = !JsonSerializer.Serialize(session.Execute(new RemoteCommand(CommandKind.ListControls)
                        { Window = new WindowSelector(Handle: handle) })).Contains(canary, StringComparison.Ordinal);
                    checks["ordinaryUnchanged"] = await DesktopPlatform.InvokeAsync(() => ordinary.StringValue == "ordinary field");
                    // The fixture owns this dependency: confirmation becomes available only after verified input.
                    await DesktopPlatform.InvokeAsync(() => confirm.Enabled = field.StringValue == canary);
                    var defaultButton = native.GetDefaultControl(handle);
                    checks["confirmationIdentityPreserved"] = initialButton is not null && AuthorizationPromptControls.IsSame(initialButton, defaultButton);
                    checks["confirmationReadyAfterEntry"] = AuthorizationPromptControls.CanConfirm(defaultButton);
                    checks["nativeDefaultButton"] = defaultButton is { Name: "Confirm fixture", InstanceId: not null };
                    checks["defaultButtonInvoked"] = defaultButton is not null && native.PerformActionOnInstance(handle,
                        defaultButton.RuntimeKey, defaultButton.InstanceId!, ControlAction.Invoke).Succeeded;
                    checks["nativeConfirmationCount"] = await DesktopPlatform.InvokeAsync(() => confirmations == 1);
                    checks["mainQueueResponsive"] = await DesktopPlatform.InvokeAsync(() => NSThread.IsMain);
                    await DesktopPlatform.InvokeAsync(() => field.StringValue = "");
                    exit = checks.Values.All(x => x) ? 0 : 1;
                }
                catch (Exception ex) { error = ex.GetType().Name + ":" + (ex as DesktopAutomationException)?.Category + ":" + ex.StackTrace; }
                finally
                {
                    try
                    {
                        var assembly = typeof(MacDesktopAutomation).Assembly;
                        File.WriteAllText(reportPath, JsonSerializer.Serialize(new { passed = exit == 0, checks, error,
                            scope = "Owned floating native password fixture with disposable password; no SecurityAgent interaction or authentication claim.",
                            bundle = NSBundle.MainBundle.BundleIdentifier,
                            assemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location)))
                        }, new JsonSerializerOptions { WriteIndented = true }));
                    }
                    finally
                    {
                        await DesktopPlatform.InvokeAsync(() =>
                        {
                            NSApplication.SharedApplication.Stop(null);
                            using var wake = NSEvent.OtherEvent(NSEventType.ApplicationDefined, CGPoint.Empty, (NSEventModifierMask)0, 0, IntPtr.Zero, null, 0, IntPtr.Zero, IntPtr.Zero);
                            NSApplication.SharedApplication.PostEvent(wake, true);
                        });
                    }
                }
            }));
        }
        using var appDelegate = new FixtureDelegate(Start);
        NSApplication.SharedApplication.Delegate = appDelegate;
        try { NSApplication.Main([]); }
        finally
        {
            NSApplication.SharedApplication.Delegate = null;
            window?.OrderOut(null);
            confirm?.Dispose(); ordinary?.Dispose(); field?.Dispose(); window?.Dispose();
        }
        return exit;
    }
    private sealed class FixtureDelegate(Action start) : NSApplicationDelegate
    {
        public override void DidFinishLaunching(NSNotification notification) => start();
    }
}
#endif
