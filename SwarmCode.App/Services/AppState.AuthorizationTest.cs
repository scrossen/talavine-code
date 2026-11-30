using SwarmCore.RemoteControl;
using SwarmCore.Coding.Computer;

namespace SwarmCode.App.Services;

public sealed partial class AppState
{
    // Shares the app's native owner, so this diagnostic cannot create a second independently acting adapter.
    public IDesktopAutomation CreateAuthorizationTestDesktop() => _desktopReads.CreateLease(() =>
        _disposing ? "The app is closing." : AnyTurnRunning ? "Wait for active agent work to finish."
        : !UserSettings.ReadCodingSection<CodingComputerOptions>("Computer").Enabled ? "Enable computer access in Settings first." : null);
}
