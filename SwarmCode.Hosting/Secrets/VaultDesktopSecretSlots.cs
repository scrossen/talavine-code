using SwarmCore.RemoteControl.Agent;
using SwarmCore.Secrets;

namespace SwarmCode.Hosting.Secrets;

/// <summary>
/// Resolves only bindings supplied by a host for a particular desktop task. This object does not
/// authorize a destination: a caller must bind and check the destination before it dispatches a
/// secret, and must not register these slots globally for arbitrary desktop input.
/// </summary>
public sealed class VaultDesktopSecretSlots : IDesktopSecretSlots
{
    private readonly ISecretVault vault;
    private readonly Dictionary<string, string> bindings;
    private readonly IReadOnlyCollection<string> names;

    public VaultDesktopSecretSlots(ISecretVault vault, IReadOnlyDictionary<string, string> bindings)
    {
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(bindings);
        this.vault = vault;
        this.bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (slot, name) in bindings)
        {
            if (string.IsNullOrWhiteSpace(slot) || !SecretNames.TryNormalize(name, out var normalized)
                || !string.Equals(name, normalized, StringComparison.Ordinal))
                throw new ArgumentException("Slot names and canonical vault names are required.", nameof(bindings));
            this.bindings.Add(slot, normalized);
        }
        names = Array.AsReadOnly(this.bindings.Keys.ToArray());
    }

    public IReadOnlyCollection<string> SlotNames => names;

    public Task<string?> ResolveAsync(string slot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return bindings.TryGetValue(slot, out var name)
            ? vault.GetValueAsync(name, ct)
            : Task.FromResult<string?>(null);
    }
}
