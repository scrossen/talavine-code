namespace SwarmCore.LlmRouting.Services;

/// <summary>
/// One private browser handoff from the official CLI. The host separately binds its login ID, current
/// authority and controlled home. OAuth URL/state never becomes a model result or ordinary diagnostic.
/// </summary>
public sealed class CodexImageBrowserAuthorization
{
    private Uri? _uri;
    internal CodexImageBrowserAuthorization(Uri uri) => _uri = uri;

    public async Task OpenOnceAsync(Func<Uri, CancellationToken, Task> approvedBrowserAdapter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(approvedBrowserAdapter);
        ct.ThrowIfCancellationRequested();
        var uri = Interlocked.Exchange(ref _uri, null)
            ?? throw new InvalidOperationException("This browser sign-in handoff was already used.");
        try { await approvedBrowserAdapter(uri, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw new OperationCanceledException("Browser sign-in was interrupted.", ct); }
        catch { throw new InvalidOperationException("The browser sign-in page could not be opened."); }
    }

    public override string ToString() => "Official CLI browser sign-in handoff";
}

internal static class CodexImageOAuthAuthorization
{
    // Pinned official 0.164 login/auth/manager.rs. This is a public OAuth client identifier, not a secret.
    internal const string ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
    internal const string Scope = "openid profile email offline_access api.connectors.read api.connectors.invoke";

    internal static CodexImageBrowserAuthorization Require(string value)
    {
        if (value is not { Length: > 0 and <= 8192 } || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != "https" || uri.Host != "auth.openai.com" || !uri.IsDefaultPort
            || uri.AbsolutePath != "/oauth/authorize" || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw Invalid();
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length != 2) throw Invalid();
            string name, content;
            try
            {
                name = Uri.UnescapeDataString(parts[0].Replace('+', ' '));
                content = Uri.UnescapeDataString(parts[1].Replace('+', ' '));
            }
            catch (UriFormatException) { throw Invalid(); }
            if (name is not ("response_type" or "client_id" or "redirect_uri" or "code_challenge" or "code_challenge_method"
                or "state" or "scope" or "id_token_add_organizations" or "codex_cli_simplified_flow" or "originator" or "allowed_workspace_id")
                || !parameters.TryAdd(name, content)) throw Invalid();
        }
        if (!Equal("response_type", "code") || !Equal("client_id", ClientId) || !Equal("code_challenge_method", "S256")
            || !Equal("scope", Scope) || !Equal("id_token_add_organizations", "true") || !Equal("codex_cli_simplified_flow", "true")
            || !UrlToken("state", 43, 43) || !UrlToken("code_challenge", 43, 43) || !UrlToken("originator", 1, 160, allowDot: true)
            || !parameters.TryGetValue("redirect_uri", out var redirect) || !Uri.TryCreate(redirect, UriKind.Absolute, out var callback)
            || callback.Scheme != "http" || callback.Host != "127.0.0.1" || callback.Port is < 1 or > 65535
            || callback.AbsolutePath != "/auth/callback" || callback.Query.Length != 0 || callback.Fragment.Length != 0 || callback.UserInfo.Length != 0)
            throw Invalid();
        if (parameters.TryGetValue("allowed_workspace_id", out var workspace)
            && (workspace.Length is < 1 or > 200 || workspace.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))))
            throw Invalid(); // This adapter supports one exact workspace, never a comma-separated scope expansion.
        return new(uri);

        bool Equal(string name, string expected) => parameters.TryGetValue(name, out var actual) && actual == expected;
        bool UrlToken(string name, int minimum, int maximum, bool allowDot = false) => parameters.TryGetValue(name, out var text)
            && text.Length >= minimum && text.Length <= maximum && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' || allowDot && c == '.');
    }

    private static UnauthorizedAccessException Invalid() => new("The official CLI browser sign-in request could not be validated.");
}
