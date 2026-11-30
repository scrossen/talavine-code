using System.Diagnostics;
using SwarmCode.App.Services;
using SwarmCode.Hosting.Secrets;
using SwarmCore.Coding.Computer;
using SwarmCore.RemoteControl;
using SwarmCore.RemoteControl.Agent;
using SwarmCore.RemoteControl.Mac;
using SwarmCore.Secrets;

namespace SwarmCode.App.Platforms.macOS.Services;

/// <summary>User-started diagnostic. No generic command, password argument, model call or persistent grant.</summary>
internal sealed class MacAuthorizationTestHost(AppState state) : IDesktopAuthorizationTestHost
{
    public async Task<string?> UnavailableReasonAsync(CancellationToken ct)
    {
        if (state.AnyTurnRunning) return "Wait for active agent work to finish, then run the test.";
        if (!state.UserSettings.ReadCodingSection<CodingComputerOptions>("Computer").Enabled)
            return "Enable computer access in Settings first.";
        if (!MacDesktopAutomation.IsAccessibilityTrusted)
            return "Enable this app in macOS Privacy & Security → Accessibility before testing.";
        var entry = await state.Vault.GetEntryAsync(MacAuthorizationSecretSlots.VaultName, ct).ConfigureAwait(false);
        if (entry is not { IsEncrypted: true, Kind: SecretKinds.Password } || entry.Site != MacAuthorizationSecretSlots.LocalAccountSite)
            return "A saved Mac password for this account is required. Configure the authorization credential before testing.";
        var desktop = state.CreateAuthorizationTestDesktop();
        try
        {
            if (desktop.GetWindows().Any(w => w.ProcessName.Equals("SecurityAgent", StringComparison.OrdinalIgnoreCase)))
                return "Close any existing macOS authorization dialog before starting this test.";
        }
        finally { (desktop as IDisposable)?.Dispose(); }
        return null;
    }

    public Task<IDesktopAuthorizationProbe> OpenAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IDesktopAuthorizationProbe>(new Probe(state.CreateAuthorizationTestDesktop(), new MacAuthorizationSecretSlots(state.Vault)));
    }

    private sealed class Probe : IDesktopAuthorizationProbe
    {
        private readonly IDesktopAutomation desktop;
        private readonly DesktopControlTools tools;
        private readonly Process process;
        private readonly Guid challenge = Guid.NewGuid();
        private string Marker => MacAuthorizationProbeCommand.Marker(challenge);
        private WindowInfo? window;
        private ControlInfo? password;
        private ControlInfo? confirmation;
        private string? passwordAlias;
        public Task<AuthorizationProbeCompletion> Completion { get; }
        public AuthorizationPromptObservation Observation { get; private set; }
        public bool ConfirmationAttempted { get; private set; }

        public Probe(IDesktopAutomation desktop, IDesktopSecretSlots slots)
        {
            this.desktop = desktop;
            tools = new(new RemoteControlSession(desktop, new RemoteControlSessionOptions
            { CaptureDirectory = Path.GetTempPath(), UserIdleRequired = TimeSpan.FromSeconds(1) }), slots);
            var start = MacAuthorizationProbeCommand.CreateStartInfo(challenge, Foundation.NSBundle.MainBundle.ExecutablePath);
            process = new Process { StartInfo = start };
            try
            {
                if (!process.Start()) throw new InvalidOperationException();
                Completion = CompleteAsync();
            }
            catch { process.Dispose(); (desktop as IDisposable)?.Dispose(); throw; }
        }
        private async Task<AuthorizationProbeCompletion> CompleteAsync()
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().ConfigureAwait(false);
            var text = await output.ConfigureAwait(false);
            await errors.ConfigureAwait(false); // Never put OS error text or UI text into diagnostic receipts.
            return MacAuthorizationProbeCommand.ParseCompletion(process.ExitCode, text);
        }
        public Task<bool> ObservePromptAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var matches = new List<(WindowInfo Window, ControlListing Listing)>();
            Observation = AuthorizationPromptObservation.NoWindow;
            foreach (var candidate in desktop.GetWindows().Where(w => w.ProcessName.Equals("SecurityAgent", StringComparison.OrdinalIgnoreCase)))
            {
                Observation = AuthorizationPromptObservation.MarkerMissing;
                var result = tools.Session.Execute(new RemoteCommand(CommandKind.ListControls)
                { Window = new WindowSelector(Handle: candidate.Handle), Verbose = true });
                if (!result.Succeeded || result.Data is not ControlListing listing)
                { Observation = AuthorizationPromptObservation.ControlReadFailed; continue; }
                if (listing.Controls.Count == 0)
                { Observation = AuthorizationPromptObservation.NoControls; continue; }
                if (HasMarker(listing)) matches.Add((candidate, listing));
            }
            if (matches.Count != 1)
            {
                if (matches.Count > 1) Observation = AuthorizationPromptObservation.Ambiguous;
                return Task.FromResult(false);
            }
            var match = matches[0];
            var fields = match.Listing.Controls.Where(c => c.Control.IsPassword && c.Control.IsEnabled && !c.Control.IsReadOnly).ToList();
            Observation = AuthorizationPromptObservation.PasswordUnavailable;
            if (fields.Count != 1) return Task.FromResult(false);
            var button = desktop.GetDefaultControl(match.Window.Handle);
            Observation = AuthorizationPromptObservation.ConfirmationUnavailable;
            if (!AuthorizationPromptControls.CanEnterPassword(fields[0].Control, button)) return Task.FromResult(false);
            // Signature, process lifetime and exact secure-field identity are checked before any vault resolution.
            desktop.InspectSecretTarget(match.Window.Handle, fields[0].Control.RuntimeKey, fields[0].Control.InstanceId!, MacAuthorizationSecretSlots.Destination);
            window = match.Window; password = fields[0].Control; passwordAlias = fields[0].Alias; confirmation = button;
            Observation = AuthorizationPromptObservation.Ready;
            return Task.FromResult(true);
        }
        private bool HasMarker(ControlListing listing) => listing.Controls.Any(c => !c.Control.IsPassword
            && ((c.Control.Name?.Contains(Marker, StringComparison.Ordinal) ?? false)
                || (c.Control.Value?.Contains(Marker, StringComparison.Ordinal) ?? false)));
        private bool StillOwnPrompt()
        {
            if (window is null || password is null || confirmation is null || Completion.IsCompleted) return false;
            var current = desktop.GetWindow(window.Handle);
            if (current?.ProcessId != window.ProcessId) return false;
            var result = tools.Session.Execute(new RemoteCommand(CommandKind.ListControls)
            { Window = new WindowSelector(Handle: window.Handle), Verbose = true });
            if (result.Data is not ControlListing listing || !HasMarker(listing)) return false;
            var field = desktop.RefreshControl(window.Handle, password.RuntimeKey);
            var button = desktop.GetDefaultControl(window.Handle);
            return AuthorizationPromptControls.CanEnterPassword(field, button)
                && AuthorizationPromptControls.IsSame(password, field)
                && AuthorizationPromptControls.IsSame(confirmation, button);
        }
        public async Task<DesktopToolResult> EnterPasswordAsync(CancellationToken ct)
        {
            // Let the click that started this diagnostic leave the ordinary agent input-idle window.
            while (desktop.GetUserIdleTime() is { } idle && idle < TimeSpan.FromSeconds(1)) await Task.Delay(100, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!StillOwnPrompt()) throw new InvalidOperationException();
            return await tools.ActAsync(new(passwordAlias!, "set", window!.Handle.ToString(), Secret: MacAuthorizationSecretSlots.Slot), ct).ConfigureAwait(false);
        }
        public async Task<bool> ConfirmAsync(CancellationToken ct)
        {
            Observation = AuthorizationPromptObservation.WaitingForConfirmation;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (desktop.GetUserIdleTime() is { } idle && idle < TimeSpan.FromSeconds(1)) return false;
                if (!StillOwnPrompt()) return false;
                if (AuthorizationPromptControls.CanConfirm(desktop.GetDefaultControl(window!.Handle))) break;
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            desktop.InspectSecretTarget(window!.Handle, password!.RuntimeKey, password.InstanceId!, MacAuthorizationSecretSlots.Destination);
            // Use the observed native default button, not localized text, Enter or a guessed coordinate.
            Observation = AuthorizationPromptObservation.Ready;
            ConfirmationAttempted = true;
            return desktop.PerformActionOnInstance(window.Handle, confirmation!.RuntimeKey,
                confirmation.InstanceId!, ControlAction.Invoke).Succeeded;
        }
        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await Completion.ConfigureAwait(false);
            }
            finally { process.Dispose(); (desktop as IDisposable)?.Dispose(); }
        }
    }
}
