using SwarmCore.RemoteControl;
using SwarmCore.RemoteControl.Agent;
using SwarmCore.Secrets;

namespace SwarmCode.Hosting.Secrets;

/// <summary>One local-account credential, scoped to this host/profile and Apple's signed authorization UI.</summary>
public sealed class MacAuthorizationSecretSlots(ISecretVault vault) : IDesktopSecretSlots
{
    public const string Slot = "macos.password";
    public const string VaultName = "desktop.macos.password";
    public static string LocalAccountSite => "macos-local://" + Uri.EscapeDataString(Environment.MachineName)
        + "/" + Uri.EscapeDataString(Environment.UserName);
    public static readonly DesktopSecretRequirement Destination = new("anchor apple and identifier \"com.apple.SecurityAgent\"");
    public IReadOnlyCollection<string> SlotNames { get; } = Array.AsReadOnly(new[] { Slot });
    public DesktopSecretRequirement? GetRequirement(string slot) => slot == Slot ? Destination : null;
    // This provider can never supply a credential to the legacy raw-input path.
    public Task<string?> ResolveAsync(string slot, CancellationToken ct) => Task.FromResult<string?>(null);

    public async Task<string?> ResolveBoundAsync(string slot, DesktopSecretRequirement requirement, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (slot != Slot || requirement != Destination) return null;
        var before = await vault.GetEntryAsync(VaultName, ct).ConfigureAwait(false);
        if (before is not { IsEncrypted: true, Kind: SecretKinds.Password } || before.Site != LocalAccountSite) return null;
        var login = await vault.GetLoginAsync(VaultName, ct).ConfigureAwait(false);
        var after = await vault.GetEntryAsync(VaultName, ct).ConfigureAwait(false);
        // GetLogin records LastUsedUtc. Ignore only that field when checking the read baseline.
        if (after is null || before with { LastUsedUtc = after.LastUsedUtc } != after
            || login?.Username != Environment.UserName || login.Name != VaultName || string.IsNullOrEmpty(login.Password)) return null;
        return login.Password;
    }
}
