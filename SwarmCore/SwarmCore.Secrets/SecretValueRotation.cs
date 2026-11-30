using System.Security.Cryptography;
using System.Text;

namespace SwarmCore.Secrets;

public sealed record SecretValueRotationRequest(string Name, string Value, string ExpectedValueSha256)
{
    public override string ToString() => "SecretValueRotationRequest(redacted)";
}

/// <summary>Host-only token replacement. The caller supplies a digest, never receives either secret value.</summary>
public static class SecretValueRotation
{
    public static async Task<bool> RotateAsync(ISecretVault vault, SecretValueRotationRequest request,
        CancellationToken ct = default)
    {
        if (vault is not IConditionalSecretVault conditional || request is null
            || string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrEmpty(request.Value)
            || request.ExpectedValueSha256?.Length != 64) return false;
        byte[] expectedHash;
        try { expectedHash = Convert.FromHexString(request.ExpectedValueSha256); }
        catch (FormatException) { return false; }
        var baseline = await vault.GetEntryAsync(request.Name, ct).ConfigureAwait(false);
        if (baseline is null || baseline.Kind is not (SecretKinds.Token or SecretKinds.ApiKey)) return false;
        var current = await vault.GetValueAsync(baseline.Name, ct).ConfigureAwait(false);
        if (current is null) return false;
        var currentBytes = Encoding.UTF8.GetBytes(current);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(expectedHash, SHA256.HashData(currentBytes))) return false;
            return await conditional.TryRotateValueAsync(request.Value, baseline, ct).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(currentBytes); }
    }
}
