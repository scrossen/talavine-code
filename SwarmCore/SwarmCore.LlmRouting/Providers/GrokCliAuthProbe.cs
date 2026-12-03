using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SwarmCore.LlmRouting.Providers;

/// <summary>
/// File-based subscription-session probe for the Grok Build CLI (<c>grok</c>).
/// Grok Build stores its active session credentials under <c>$GROK_HOME/auth.json</c>
/// (default <c>~/.grok/auth.json</c>). Reading that file is free, safe, and never
/// launches the CLI.
///
/// Only an OAuth/account session counts as an authenticated subscription session:
/// a bare API key (or explicit API-key auth mode) is metered API access and stays
/// off the subscription CLI lane so it cannot silently incur API spend.
/// </summary>
public static class GrokCliAuthProbe
{
    internal const int MaximumAuthCharacters = 64 * 1024;
    private static readonly TimeSpan ExpirationClockSkew = TimeSpan.FromMinutes(1);

    private static readonly JsonDocumentOptions LenientJson = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    public static (bool IsAuthenticated, string Detail) Probe(string? configDirectory = null, DateTimeOffset? utcNow = null)
    {
        var now = utcNow ?? DateTimeOffset.UtcNow;
        var directory = ResolveConfigDirectory(configDirectory);
        var authPath = Path.Combine(directory, "auth.json");
        if (!File.Exists(authPath))
        {
            return (false,
                "Grok Build CLI is installed but has no cached sign-in (~/.grok/auth.json). " +
                "Run `grok login` in a terminal to sign in with your xAI account.");
        }

        try
        {
            var raw = ReadBounded(authPath);
            if (raw is null)
            {
                return (false, "Grok Build CLI auth.json exceeded the safe size limit; run `grok login` to repair its session.");
            }

            using var doc = JsonDocument.Parse(raw, LenientJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (false, "Grok Build CLI auth.json could not be read; run `grok login` to re-authenticate.");
            }

            // If auth.json explicitly selects metered API-key mode, do not accept stale OAuth fields.
            if (IsExplicitApiKeyMode(root))
            {
                return (false,
                    "Grok Build CLI is configured for metered API-key mode instead of an xAI account session. " +
                    "Run `grok login` to authenticate your subscription, or configure the Grok API provider directly.");
            }

            var oauthState = InspectOAuthSession(root, now);
            if (oauthState == OAuthState.Valid)
            {
                return (true, "Grok Build CLI has an authenticated xAI account session.");
            }

            if (oauthState == OAuthState.Expired)
            {
                return (false,
                    "Grok Build CLI subscription session has expired and cannot be refreshed automatically. " +
                    "Run `grok login` in a terminal to sign in again.");
            }

            if (HasNonEmptyString(root, "api_key") || HasNonEmptyString(root, "apiKey"))
            {
                return (false,
                    "Grok Build CLI is configured with a metered API key instead of an xAI account session. " +
                    "Run `grok login` to authenticate your subscription, or configure the Grok API provider directly.");
            }

            return (false,
                "Grok Build CLI auth.json has no active OAuth session. Run `grok login` in a terminal to sign in.");
        }
        catch (Exception)
        {
            return (false, "Grok Build CLI auth.json could not be read; run `grok login` to repair its session.");
        }
    }

    internal static string ResolveConfigDirectory(string? configDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(configDirectory))
        {
            return configDirectory;
        }

        var grokHome = Environment.GetEnvironmentVariable("GROK_HOME");
        if (!string.IsNullOrWhiteSpace(grokHome))
        {
            return grokHome.Trim();
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok");
    }

    private static string? ReadBounded(string path)
    {
        using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var buffer = new char[4096];
        var builder = new StringBuilder();
        while (true)
        {
            var read = reader.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            if (builder.Length + read > MaximumAuthCharacters)
            {
                return null;
            }
            builder.Append(buffer, 0, read);
        }
        return builder.ToString();
    }

    private static bool IsExplicitApiKeyMode(JsonElement element)
    {
        foreach (var key in new[] { "auth_mode", "authMode", "auth_type", "authType", "mode", "type", "method" })
        {
            var value = ReadString(element, key);
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (value.Equals("api_key", StringComparison.OrdinalIgnoreCase)
                || value.Equals("apiKey", StringComparison.OrdinalIgnoreCase)
                || value.Equals("api-key", StringComparison.OrdinalIgnoreCase)
                || value.Equals("api", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private enum OAuthState { None, Valid, Expired }

    private static OAuthState InspectOAuthSession(JsonElement element, DateTimeOffset now)
    {
        var hasRefresh = HasNonEmptyString(element, "refresh_token")
                         || HasNonEmptyString(element, "refreshToken");
        var hasToken = hasRefresh
                       || HasNonEmptyString(element, "access_token")
                       || HasNonEmptyString(element, "accessToken")
                       || HasNonEmptyString(element, "session_token")
                       || HasNonEmptyString(element, "sessionToken")
                       || HasNonEmptyString(element, "id_token")
                       || HasNonEmptyString(element, "idToken");
        if (hasToken)
        {
            // A refresh token allows the CLI to renew an expired access token; without one,
            // an explicitly expired timestamp proves the session is no longer usable.
            if (!hasRefresh && TryReadExpiry(element, out var expiresAt) && expiresAt <= now + ExpirationClockSkew)
            {
                return OAuthState.Expired;
            }
            return OAuthState.Valid;
        }

        // Support nested auth containers (e.g. {"oauth": {...}}, {"tokens": {...}}, {"session": {...}}).
        var sawExpired = false;
        foreach (var nestedName in new[] { "oauth", "tokens", "session", "credentials" })
        {
            if (element.TryGetProperty(nestedName, out var nested) && nested.ValueKind == JsonValueKind.Object)
            {
                var nestedState = InspectOAuthSession(nested, now);
                if (nestedState == OAuthState.Valid) return OAuthState.Valid;
                if (nestedState == OAuthState.Expired) sawExpired = true;
            }
        }

        return sawExpired ? OAuthState.Expired : OAuthState.None;
    }

    private static bool TryReadExpiry(JsonElement element, out DateTimeOffset expiresAt)
    {
        foreach (var key in new[] { "expires_at", "expiresAt", "expiry", "expiry_date" })
        {
            if (!element.TryGetProperty(key, out var prop)) continue;
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var numeric) && numeric > 0)
            {
                // Epoch milliseconds (>= 1e11) vs epoch seconds.
                expiresAt = numeric >= 100_000_000_000L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(numeric)
                    : DateTimeOffset.FromUnixTimeSeconds(numeric);
                return true;
            }
            if (prop.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(prop.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            {
                expiresAt = parsed;
                return true;
            }
        }

        expiresAt = default;
        return false;
    }

    private static string? ReadString(JsonElement obj, string propertyName)
        => obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim()
            : null;

    private static bool HasNonEmptyString(JsonElement obj, string propertyName)
        => !string.IsNullOrWhiteSpace(ReadString(obj, propertyName));
}
