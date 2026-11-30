using System.Runtime.Versioning;
using SwarmCore.RemoteControl.Mac;
using SwarmCore.RemoteControl.Windows;

namespace SwarmCore.RemoteControl.Platform;

/// <summary>
/// Chooses the <see cref="IDesktopAutomation"/> for the operating system this process runs on: Windows (UI Automation
/// plus SendInput) or macOS (Accessibility plus Quartz events). macOS includes Mac Catalyst apps (which must not be App Sandboxed). Anything else, including Android and iOS
/// processes, is unsupported.
/// </summary>
public static class DesktopAutomationFactory
{
    // Generic process desktop lifetime for compositions without an explicit outer owner. Never DI-owned.
    private static readonly Lazy<NativeDesktopReadOwner> processReads = new(() => CreateReadOwner());
    public static NativeDesktopReadOwner ProcessReadOwner => processReads.Value;
    public static NativeDesktopReadOwner CreateReadOwner(IDesktopUiDispatcher? uiDispatcher = null)
        => new(() => CreateNative(uiDispatcher));
    /// <summary>The message an unsupported platform reports.</summary>
    public const string UnsupportedMessage = "Desktop control is available on Windows and macOS.";

    /// <summary>True when the platform supports the lazy native adapter returned by <see cref="Create"/>.</summary>
    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst();

    /// <summary>
    /// Creates a non-owning lease over the process desktop resource owner. The native adapter is created on first
    /// operation; unsupported-platform errors and macOS Accessibility prompting are deferred until then.
    /// Disposing a lease cancels its reads without synchronously waiting for native work or destroying the owner.
    /// </summary>
    public static IDesktopAutomation Create() => ProcessReadOwner.CreateLease();

    private static IDesktopAutomation CreateNative(IDesktopUiDispatcher? uiDispatcher)
    {
        if (OperatingSystem.IsWindows()) return CreateWindows();
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst()) return CreateMac(uiDispatcher);
        throw new PlatformNotSupportedException(UnsupportedMessage);
    }

    /// <summary>
    /// A non-owning lease whose native adapter is created on first use: hosts can list desktop tools without loading
    /// UI Automation, changing process DPI awareness or prompting for macOS permissions until an agent actually looks
    /// at or drives the desktop. <paramref name="unavailableReason"/> is consulted on every first-use attempt; when it
    /// returns text (for example "Computer access is disabled in Settings."), the operation fails with that message
    /// and nothing is created. Provider disposal closes only its lease. The supplied outer owner (or the unkeyed
    /// process owner) retains exact pending work and cleanup across provider replacement. A custom factory must
    /// be installed in an explicit outer owner, so a provider cannot silently create an unrelated resource owner.
    /// </summary>
    public static IDesktopAutomation CreateLazy(Func<string?>? unavailableReason = null, Func<IDesktopAutomation>? create = null,
        NativeDesktopReadOwner? readOwner = null)
    {
        if (create is not null)
            throw new ArgumentException("Custom native factories require an explicit NativeDesktopReadOwner constructed with that factory.", nameof(create));
        return (readOwner ?? ProcessReadOwner).CreateLease(unavailableReason);
    }

    [SupportedOSPlatform("windows")]
    private static IDesktopAutomation CreateWindows() => new WindowsDesktopAutomation();

    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("maccatalyst")]
    private static IDesktopAutomation CreateMac(IDesktopUiDispatcher? uiDispatcher)
    {
        if (!MacDesktopAutomation.IsAccessibilityTrusted) MacDesktopAutomation.RequestAccessibility();
        return new MacDesktopAutomation(uiDispatcher);
    }
}
