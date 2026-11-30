using System.Text.Json;
using System.Text.Json.Nodes;

namespace SwarmCore.LlmRouting.Services;

public sealed partial class CodexImageJobExchange
{
    /// <summary>One ordinary official browser OAuth flow in a NEW controlled home. No thread or turn is admitted.</summary>
    public async Task<CodexImageAccountIdentity> EnrollAsync(string expectedCanonicalScopeHash,
        Func<CodexImageBrowserAuthorization, CancellationToken, Task> browserHandoff,
        Func<CancellationToken, Task> requireCurrentAuthority, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(browserHandoff); ArgumentNullException.ThrowIfNull(requireCurrentAuthority);
        if (expectedCanonicalScopeHash is not { Length: 64 } || !expectedCanonicalScopeHash.All(Uri.IsHexDigit))
            throw new UnauthorizedAccessException("A current canonical subscription account is required before sign-in.");
        Begin();
        await requireCurrentAuthority(ct).ConfigureAwait(false);
        await InitializeAsync(ct).ConfigureAwait(false);
        await requireCurrentAuthority(ct).ConfigureAwait(false);
        await SendAsync(2, "account/login/start", new JsonObject
        {
            ["type"] = "chatgpt", ["appBrand"] = "codex", ["codexStreamlinedLogin"] = false,
            ["useHostedLoginSuccessPage"] = false
        }, ct).ConfigureAwait(false);
        var login = await ReplyAsync(2, null, ct).ConfigureAwait(false);
        if (!login.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "chatgpt"
            || !login.TryGetProperty("loginId", out var id) || id.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(id.GetString(), "D", out var loginId) || loginId == Guid.Empty
            || !login.TryGetProperty("authUrl", out var url) || url.ValueKind != JsonValueKind.String)
            throw new UnauthorizedAccessException("The official CLI did not return its exact browser sign-in admission.");
        var authorization = CodexImageOAuthAuthorization.Require(url.GetString()!);
        // Every earlier event must remain harmless metadata before the host opens the official browser surface.
        DrainMetadataOnly();
        await requireCurrentAuthority(ct).ConfigureAwait(false);
        await browserHandoff(authorization, ct).ConfigureAwait(false);
        await requireCurrentAuthority(ct).ConfigureAwait(false);
        while (true)
        {
            var frame = await ReadAsync(ct).ConfigureAwait(false);
            if (frame.TryGetProperty("id", out _)) throw new UnauthorizedAccessException("The sign-in exchange requested an unapproved host action.");
            if (!frame.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("The official sign-in notification has no supported method.");
            if (method.GetString() != "account/login/completed") { RequireMetadataOnly(frame); continue; }
            RequireLoginCompletion(frame, loginId);
            break;
        }
        await requireCurrentAuthority(ct).ConfigureAwait(false);
        var account = await ReadAccountAsync(3, ct).ConfigureAwait(false);
        if (!account.ScopeHash.Equals(expectedCanonicalScopeHash, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The signed-in CLI belongs to a different subscription workspace. No image job was started.");
        DrainMetadataOnly();
        await requireCurrentAuthority(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return account;
    }

    private static void RequireLoginCompletion(JsonElement frame, Guid loginId)
    {
        var fields = frame.EnumerateObject().ToArray();
        if (fields.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length
            || frame.TryGetProperty("result", out _) || frame.TryGetProperty("error", out _)
            || frame.TryGetProperty("jsonrpc", out var rpc) && (rpc.ValueKind != JsonValueKind.String || rpc.GetString() != "2.0")
            || !frame.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object)
            throw new UnauthorizedAccessException("The official sign-in completion is not an exact notification.");
        var values = parameters.EnumerateObject().ToArray();
        if (values.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != values.Length
            || values.Any(p => p.Name is not ("loginId" or "success" or "error" or "onboardingEntrypoint"))
            || !parameters.TryGetProperty("loginId", out var id) || id.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(id.GetString(), "D", out var completedId) || completedId != loginId
            || !parameters.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True
            || parameters.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null
            || parameters.TryGetProperty("onboardingEntrypoint", out var onboarding)
                && onboarding.ValueKind != JsonValueKind.Null
                && (onboarding.ValueKind != JsonValueKind.String || onboarding.GetString() != "life_sciences"))
            throw new UnauthorizedAccessException("The exact browser sign-in did not complete successfully. No image job was started.");
    }
}
