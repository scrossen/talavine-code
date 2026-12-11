using System.Text.Json;

namespace SwarmCore.Agent.Prospecting;

/// <summary>
/// MillionVerifier v3 real-time SMTP and catch-all email verification provider.
/// API documentation: https://developer.millionverifier.com/
/// Note: The host registers the ProspectingData HttpClient with RemoveAllLoggers() and AllowAutoRedirect=false
/// so query-string credentials and prospect addresses are never logged or forwarded across redirects.
/// </summary>
public sealed class MillionVerifierProspectingProvider(HttpClient client) : ProspectProviderHttp(client), IEmailVerificationProvider
{
    private const string Endpoint = "https://api.millionverifier.com/api/v3/";

    public override ProspectProviderMetadata Metadata { get; } = new(
        "millionverifier",
        "MillionVerifier",
        ProspectCapability.EmailVerification,
        "https://developer.millionverifier.com/",
        "Real-time SMTP and catch-all verification to keep cold outreach bounce rates below 2%. Catch-all and disposable addresses are reported separately from verified mailboxes.",
        "1 credit per email check",
        1m,
        600,
        MaxPageSize: 1,
        SupportedCriteria: ["Email"]);

    public async Task<int> GetAvailableCreditsAsync(string credential, CancellationToken ct)
    {
        var url = Query(Endpoint + "credits", ("api", credential));
        var root = await SendAsync(HttpMethod.Get, url, credential, header: null, ct: ct).ConfigureAwait(false);
        if (root is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("credits", out var credits)
            && credits.TryGetInt32Safe() is int balance && balance >= 0) return balance;
        throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Authentication);
    }

    public async Task<ProspectEmailResult> VerifyEmailAsync(string email, string credential, CancellationToken ct = default)
    {
        var normalized = SafeEmail(email?.Trim())
            ?? throw new ArgumentException("A valid email address is required.", nameof(email));

        var url = Query(Endpoint, ("api", credential), ("email", normalized), ("timeout", "20"));
        var root = await SendAsync(HttpMethod.Get, url, credential, header: null, ct: ct).ConfigureAwait(false);
        if (root is null)
            return new(null, "Unknown", Metadata.Id, null, []);

        var errorText = Text(root.Value, "error");
        if (!string.IsNullOrWhiteSpace(errorText))
        {
            var category = ClassifyProviderErrorMessage(errorText);
            throw new ProspectProviderException(Metadata.Id, category);
        }

        var returnedEmail = SafeEmail(Text(root.Value, "email")) ?? normalized;
        if (!string.Equals(returnedEmail, normalized, StringComparison.OrdinalIgnoreCase))
            throw new ProspectProviderException(Metadata.Id, ProspectProviderError.InvalidResponse);

        var rawResult = Text(root.Value, "result")?.Trim().ToLowerInvariant() ?? "unknown";
        var isDisposable = BoolFlag(root.Value, "disposable");
        var isRole = BoolFlag(root.Value, "role");

        var (status, confidence) = rawResult switch
        {
            _ when isDisposable => ("Invalid", 0.0),
            "ok" when isRole => ("RoleAccount", 0.65),
            "ok" => ("Verified", 0.98),
            "catch_all" => ("CatchAll", 0.55),
            "invalid" or "disposable" => ("Invalid", 0.0),
            _ => ("Unknown", 0.30)
        };

        var assertions = new[]
        {
            new ProspectAssertion(
                "Email",
                normalized,
                Metadata.Id,
                EvidenceReference(Endpoint, normalized),
                DateTimeOffset.UtcNow,
                confidence,
                status)
        };

        return new(normalized, status, Metadata.Id, confidence, assertions);
    }

    internal static ProspectProviderError ClassifyProviderErrorMessage(string message)
    {
        var lower = message.ToLowerInvariant();
        if (lower.Contains("credit") || lower.Contains("insufficient") || lower.Contains("balance") || lower.Contains("quota"))
            return ProspectProviderError.PlanRestriction;
        if (lower.Contains("rate") || lower.Contains("too many") || lower.Contains("limit"))
            return ProspectProviderError.RateLimited;
        if (lower.Contains("api") || lower.Contains("key") || lower.Contains("auth") || lower.Contains("invalid"))
            return ProspectProviderError.Authentication;
        return ProspectProviderError.InvalidRequest;
    }

    private static bool BoolFlag(JsonElement element, string property)
    {
        var v = Get(element, property);
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => string.Equals(v.GetString(), "true", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(v.GetString(), "1", StringComparison.Ordinal),
            JsonValueKind.Number => v.TryGetInt32(out var n) && n != 0,
            _ => false
        };
    }
}

/// <summary>
/// ZeroBounce v2 real-time email validation, spam-trap, abuse, disposable, and catch-all verification provider.
/// API documentation: https://www.zerobounce.net/docs/email-validation-api-quickstart/
/// </summary>
public sealed class ZeroBounceProspectingProvider(HttpClient client) : ProspectProviderHttp(client), IEmailVerificationProvider
{
    private const string Endpoint = "https://api.zerobounce.net/v2/validate";

    public override ProspectProviderMetadata Metadata { get; } = new(
        "zerobounce",
        "ZeroBounce",
        ProspectCapability.EmailVerification,
        "https://www.zerobounce.net/docs/email-validation-api-quickstart/",
        "Real-time SMTP validation plus spam-trap, abuse, do-not-mail, disposable, and catch-all filtering for sub-2% bounce rates.",
        "1 credit per email check",
        1m,
        600,
        MaxPageSize: 1,
        SupportedCriteria: ["Email"]);

    public async Task<ProspectEmailResult> VerifyEmailAsync(string email, string credential, CancellationToken ct = default)
    {
        var normalized = SafeEmail(email?.Trim())
            ?? throw new ArgumentException("A valid email address is required.", nameof(email));

        var url = Query(Endpoint, ("api_key", credential), ("email", normalized), ("ip_address", ""));
        var root = await SendAsync(HttpMethod.Get, url, credential, header: null, ct: ct).ConfigureAwait(false);
        if (root is null)
            return new(null, "Unknown", Metadata.Id, null, []);

        var errorText = Text(root.Value, "error");
        if (!string.IsNullOrWhiteSpace(errorText))
        {
            var category = MillionVerifierProspectingProvider.ClassifyProviderErrorMessage(errorText);
            throw new ProspectProviderException(Metadata.Id, category);
        }

        var returnedAddress = SafeEmail(Text(root.Value, "address")) ?? normalized;
        if (!string.Equals(returnedAddress, normalized, StringComparison.OrdinalIgnoreCase))
            throw new ProspectProviderException(Metadata.Id, ProspectProviderError.InvalidResponse);

        var rawStatus = Text(root.Value, "status")?.Trim().ToLowerInvariant() ?? "unknown";
        var subStatus = Text(root.Value, "sub_status")?.Trim().ToLowerInvariant() ?? string.Empty;

        var (status, confidence) = rawStatus switch
        {
            "valid" when subStatus is "role_based" or "role_based_catch_all" => ("RoleAccount", 0.65),
            "valid" => ("Verified", 0.98),
            "catch-all" => ("CatchAll", 0.55),
            "invalid" or "spamtrap" or "abuse" or "do_not_mail" => ("Invalid", 0.0),
            _ when subStatus.Contains("disposable") || subStatus.Contains("toxic") => ("Invalid", 0.0),
            _ => ("Unknown", 0.30)
        };

        var assertions = new[]
        {
            new ProspectAssertion(
                "Email",
                normalized,
                Metadata.Id,
                EvidenceReference(Endpoint, normalized),
                DateTimeOffset.UtcNow,
                confidence,
                status)
        };

        return new(normalized, status, Metadata.Id, confidence, assertions);
    }
}
