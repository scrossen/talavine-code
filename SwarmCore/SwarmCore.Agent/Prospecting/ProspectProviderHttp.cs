using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace SwarmCore.Agent.Prospecting;

/// <summary>One transport attempt per call: the durable host reserves cost and owns retries/cooldowns.</summary>
public abstract class ProspectProviderHttp(HttpClient client) : IProspectingProvider
{
    public abstract ProspectProviderMetadata Metadata { get; }
    protected async Task<JsonElement?> SendAsync(HttpMethod method, string url, string credential,
        object? body = null, string? header = "X-Api-Key", CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(credential) || credential.Length > 8192 || credential.Any(char.IsControl))
            throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Authentication);
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.ParseAdd("application/json");
        if (header is not null && !request.Headers.TryAddWithoutValidation(header, credential))
            throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Authentication);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        HttpResponseMessage response;
        try { response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false); }
        catch (HttpRequestException) { throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Unavailable); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Unavailable); }
        using (response)
        {
            var retry = response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
            if (retry < TimeSpan.Zero) retry = TimeSpan.Zero;
            if (response.StatusCode == HttpStatusCode.NotFound || response.StatusCode == HttpStatusCode.NoContent) return null;
            if (response.StatusCode == HttpStatusCode.Accepted)
                throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Pending, retry ?? TimeSpan.FromMinutes(1));
            if (!response.IsSuccessStatusCode)
            {
                var error = response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => ProspectProviderError.Authentication,
                    HttpStatusCode.Forbidden => Metadata.Id == "hunter" ? ProspectProviderError.RateLimited : ProspectProviderError.PlanRestriction,
                    HttpStatusCode.TooManyRequests => ProspectProviderError.RateLimited,
                    _ when (int)response.StatusCode >= 500 => ProspectProviderError.Unavailable,
                    _ => ProspectProviderError.InvalidRequest
                };
                throw new ProspectProviderException(Metadata.Id, error, retry);
            }
            try
            {
                // Refuse unexpectedly large provider bodies before retaining source metadata.
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                var chunk = new byte[16384];
                int count;
                while ((count = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) != 0)
                {
                    if (buffer.Length + count > 8 * 1024 * 1024) throw new JsonException();
                    buffer.Write(chunk, 0, count);
                }
                using var parsed = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
                return parsed.RootElement.Clone();
            }
            catch (JsonException) { throw new ProspectProviderException(Metadata.Id, ProspectProviderError.InvalidResponse); }
            catch (HttpRequestException) { throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Unavailable); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Unavailable); }
        }
    }

    protected static JsonElement Get(JsonElement value, params string[] path)
    {
        foreach (var part in path)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(part, out value)) return default;
        }
        return value;
    }
    protected static string? Text(JsonElement value, params string[] path)
    {
        var v = Get(value, path);
        return v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
    protected static int? Int(JsonElement value, params string[] path)
    { var v = Get(value, path); return v.TryGetInt32Safe(); }
    protected static long? Long(JsonElement value, params string[] path)
    { var v = Get(value, path); return v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null; }
    protected static IEnumerable<JsonElement> Items(JsonElement value, params string[] path)
    { var v = path.Length == 0 ? value : Get(value, path); return v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : []; }
    protected static string Query(string url, params (string Key, string? Value)[] pairs)
        => url + "?" + string.Join("&", pairs.Where(x => x.Value is not null).Select(x => Uri.EscapeDataString(x.Key) + "=" + Uri.EscapeDataString(x.Value!)));
    public static string NormalizeDomain(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain) || domain.Length > 2048 || domain.Any(char.IsControl)) throw new ArgumentException("A public company domain is required.");
        if (!Uri.TryCreate(domain.Contains("://", StringComparison.Ordinal) ? domain : "https://" + domain, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort
            || uri.HostNameType != UriHostNameType.Dns || !uri.Host.Contains('.') || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("A public company domain is required.");
        return uri.IdnHost.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.IdnHost[4..].ToLowerInvariant() : uri.IdnHost.ToLowerInvariant();
    }
    protected ProspectAssertion[] Assertions(string endpoint, string? recordIdentity, params (string Field, string? Value)[] fields)
        => fields.Where(x => !string.IsNullOrWhiteSpace(x.Value)).Select(x => new ProspectAssertion(x.Field, x.Value!, Metadata.Id,
            EvidenceReference(endpoint, recordIdentity), DateTimeOffset.UtcNow)).ToArray();
    protected static string EvidenceReference(string endpoint, string? recordIdentity)
        => endpoint + (string.IsNullOrEmpty(recordIdentity) ? "" : "#record=" + Uri.EscapeDataString(recordIdentity));
    protected static int Page(string? cursor, int max = 500)
        => cursor is null ? 1 : int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value is > 0 && value <= max
            ? value : throw new ArgumentException("Invalid provider page cursor.");
    protected static bool MatchesDomain(string actual, string expected) => NormalizeDomain(actual) == NormalizeDomain(expected);
    protected static bool MatchesPerson(ProspectPerson requested, ProspectPerson returned)
    {
        static string Normalize(string value) => string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        if (!string.IsNullOrEmpty(requested.FirstName) && !string.IsNullOrEmpty(returned.FirstName) && Normalize(requested.FirstName) != Normalize(returned.FirstName)) return false;
        if (!string.IsNullOrEmpty(requested.LastName) && !string.IsNullOrEmpty(returned.LastName) && Normalize(requested.LastName) != Normalize(returned.LastName)) return false;
        if (requested.LinkedInUrl is not null && returned.LinkedInUrl is not null && !string.Equals(requested.LinkedInUrl.TrimEnd('/'), returned.LinkedInUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }
    protected static string? RecordMetadata(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        var raw = value.GetRawText();
        return raw.Length <= 64 * 1024 ? raw : null;
    }
    protected static string? SafeEmail(string? email) => email is not null && System.Net.Mail.MailAddress.TryCreate(email, out var parsed)
        && parsed.Address == email && !email.Any(char.IsControl) && !email.EndsWith("@emailneedscredits.com", StringComparison.OrdinalIgnoreCase) ? email : null;
}

internal static class ProspectJsonExtensions
{
    public static int? TryGetInt32Safe(this JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
}
