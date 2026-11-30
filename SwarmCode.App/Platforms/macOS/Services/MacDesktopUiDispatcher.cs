using AppKit;
using Foundation;
using SwarmCore.RemoteControl;

namespace SwarmCode.App.Platforms.macOS.Services;

/// <summary>AppKit owns the main queue; shared desktop policy owns admission and completion.</summary>
public sealed class MacDesktopUiDispatcher : IDesktopUiDispatcher
{
    public bool CheckAccess => NSThread.IsMain;
    public void Post(Action action) => NSApplication.SharedApplication.BeginInvokeOnMainThread(action);
}
