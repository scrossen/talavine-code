using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SwarmCore.LlmRouting.Services;

/// <summary>Public account metadata only. Authentication bytes are never read or fingerprinted.</summary>
public sealed record CodexImageAccountIdentity(string AccountId, string BackendOrigin)
{
    public string ScopeHash => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(AccountId + "\n" + BackendOrigin)));

    public static CodexImageAccountIdentity Read(JsonElement response)
    {
        // workspaceRouting is an explicitly reviewed read-only experimental field in CLI 0.164.0.
        if (!response.TryGetProperty("account", out var account) || account.ValueKind != JsonValueKind.Object
            || !account.TryGetProperty("type", out var type) || type.GetString() != "chatgpt"
            || !response.TryGetProperty("requiresOpenaiAuth", out var auth) || auth.ValueKind != JsonValueKind.True
            || !response.TryGetProperty("workspaceRouting", out var route) || route.ValueKind != JsonValueKind.Object
            || !route.TryGetProperty("chatgptAccountId", out var id) || id.ValueKind != JsonValueKind.String
            || id.GetString() is not { Length: > 0 and <= 200 } value
            || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
            || !route.TryGetProperty("backendOrigin", out var origin) || origin.ValueKind != JsonValueKind.String
            || !Uri.TryCreate(origin.GetString(), UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new UnauthorizedAccessException("The selected CLI did not prove its current ChatGPT workspace.");
        return new(value, uri.AbsoluteUri.TrimEnd('/'));
    }

    public void RequireSame(CodexImageAccountIdentity current)
    {
        if (current != this) throw new UnauthorizedAccessException("The image CLI belongs to a different current ChatGPT workspace.");
    }
}
