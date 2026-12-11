using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace SwarmCore.Mcp.ExternalClients;

public record OutreachPerson(string Id, string Email, string FirstName, string LastName, string Company);
public record SendingAccount(string Email, int Warmup);

/// <summary>Provider operations used by the first-draft workflow. No send or campaign activation operation.</summary>
public class OutreachProviderClient(HttpClient http)
{
    public virtual async Task<string[]> VerifiedGoogleDomainsAsync(string token, CancellationToken ct)
    {
        var data = await GoogleAsync(HttpMethod.Get, "customer/my_customer/domains", token, null, ct);
        return (data?["domains"] as JsonArray ?? throw Unexpected("Google"))
            .Where(d => (bool?)d?["verified"] == true).Select(d => (string?)d!["domainName"]).OfType<string>().ToArray();
    }
    public virtual async Task<bool> HasGoogleUserAsync(string token, string email, CancellationToken ct)
    {
        var user = await GoogleAsync(HttpMethod.Get, "users/" + Uri.EscapeDataString(email), token, null, ct);
        if (user == null) return false;
        if (!string.Equals((string?)user["primaryEmail"], email, StringComparison.OrdinalIgnoreCase) || (bool?)user["suspended"] == true)
            throw new InvalidOperationException("This address is an alias or a suspended user. Choose an active sending mailbox.");
        return true;
    }

    public virtual async Task EnsureVerifiedDomainAsync(string token, string domain, CancellationToken ct)
    {
        var result = await GoogleAsync(HttpMethod.Get, "customer/my_customer/domains/" + Uri.EscapeDataString(domain), token, null, ct);
        if ((bool?)result?["verified"] != true || !string.Equals((string?)result["domainName"], domain, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Verify ownership of this sending domain in Google Admin, then continue.");
    }

    public virtual async Task CreateGoogleUserAsync(string token, string email, string password, string given, string family, CancellationToken ct)
    {
        await GoogleAsync(HttpMethod.Post, "users", token, new { primaryEmail = email, password, changePasswordAtNextLogin = true,
            name = new { givenName = given, familyName = family } }, ct);
    }

    private async Task<JsonNode?> GoogleAsync(HttpMethod method, string path, string token, object? payload, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, "https://admin.googleapis.com/admin/directory/v1/" + path);
        request.Headers.Authorization = new("Bearer", token);
        if (payload != null) request.Content = JsonContent.Create(payload);
        using var response = await http.SendAsync(request, ct);
        if (method == HttpMethod.Get && response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Google Workspace returned HTTP {(int)response.StatusCode}. Check administrator access, available licenses and domain verification.");
        return await response.Content.ReadFromJsonAsync<JsonNode>(ct);
    }

    public async Task VerifyInstantlyKeyAsync(string token, CancellationToken ct)
    {
        var data = await ToolAsync("instantly", token, "list_accounts", new() { ["limit"] = 1 }, ct, apiKey: true);
        if (data is not JsonArray && data["items"] is not JsonArray) throw Unexpected("Instantly");
    }

    public virtual async Task<SendingAccount?> FindSenderAsync(string token, string email, CancellationToken ct, bool apiKey = false)
    {
        var data = await ToolAsync("instantly", token, "list_accounts", new() { ["search"] = email, ["limit"] = 100, ["provider_code"] = 2 }, ct, apiKey);
        var rows = data is JsonArray a ? a : data["items"]?.AsArray() ?? throw Unexpected("Instantly");
        foreach (var row in rows)
        {
            if (!string.Equals((string?)row?["email"], email, StringComparison.OrdinalIgnoreCase)) continue;
            if ((int?)row!["provider_code"] != 2 || (int?)row["status"] != 1 || (int?)row["warmup_status"] is not (0 or 1))
                throw new InvalidOperationException("Instantly reports an inactive mailbox or a warmup error. Check the account before continuing.");
            return new(email, (int)row["warmup_status"]!);
        }
        return null;
    }

    public virtual async Task<string> BeginMailboxConsentAsync(string token, CancellationToken ct, bool apiKey = false)
    {
        var result = await ToolAsync("instantly", token, "init_google_oauth", new(), ct, apiKey);
        if (!Uri.TryCreate((string?)result["auth_url"], UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.Host != "accounts.google.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0) throw Unexpected("Instantly");
        return uri.AbsoluteUri;
    }

    public virtual async Task EnableWarmupAsync(string token, string email, CancellationToken ct, bool apiKey = false) =>
        _ = await ToolAsync("instantly", token, "enable_warmup_for_accounts", new() { ["emails"] = new JsonArray(email) }, ct, apiKey);

    public virtual async Task<string?> SearchPersonAsync(string token, string title, string area, CancellationToken ct)
    {
        var result = await ToolAsync("apollo", token, "mixed_people_api_search",
            new() { ["person_titles"] = new JsonArray(title), ["person_locations"] = new JsonArray(area), ["page"] = 1, ["per_page"] = 1 }, ct);
        var people = result["people"]?.AsArray() ?? throw Unexpected("Apollo");
        return people.Count == 0 ? null : (string?)people[0]?["id"] ?? throw Unexpected("Apollo");
    }

    public virtual async Task<OutreachPerson?> EnrichPersonAsync(string token, string id, CancellationToken ct)
    {
        var result = await ToolAsync("apollo", token, "people_match", new() { ["id"] = id, ["reveal_personal_emails"] = false, ["reveal_phone_number"] = false }, ct);
        var p = result["person"];
        if (p is null) return null;
        if ((string?)p["id"] != id) throw Unexpected("Apollo");
        var email = (string?)p["email"];
        if (string.IsNullOrWhiteSpace(email) || email.EndsWith("@emailneedscredits.com", StringComparison.OrdinalIgnoreCase)
            || !System.Net.Mail.MailAddress.TryCreate(email,out var address) || address.Address != email) return null;
        return new(id, email, (string?)p["first_name"] ?? "", (string?)p["last_name"] ?? "", (string?)p["organization"]?["name"] ?? "");
    }

    private static InvalidOperationException Unexpected(string service) => new($"{service} returned an unrecognized result. Check the connection before retrying.");

    private async Task<JsonNode> ToolAsync(string provider, string token, string operation, JsonObject args, CancellationToken ct, bool apiKey = false)
    {
        var endpoint = provider == "apollo" ? "https://mcp.apollo.io/mcp" : apiKey ? "https://mcp.instantly.ai/mcp" : "https://mcp.instantly.ai";
        var options = new HttpClientTransportOptions { Endpoint = new(endpoint), TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token } };
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(options, http, ownsHttpClient: false), cancellationToken: ct);
        var tools = await client.ListToolsAsync(cancellationToken: ct);
        static string Normalize(string value) => string.Concat(value.Where(char.IsLetterOrDigit)).ToLowerInvariant();
        var tool = tools.SingleOrDefault(t => Normalize(t.Name) == Normalize(provider + operation) || Normalize(t.Name) == Normalize(operation))
            ?? throw new InvalidOperationException($"{provider} has not enabled the {operation} tool for this account.");
        var arguments = FitArguments(tool.JsonSchema, args);
        var result = await client.CallToolAsync(tool.Name, arguments, cancellationToken: ct);
        if (result.IsError == true) throw new InvalidOperationException($"{provider} could not complete {operation}. Check the provider account for details.");
        var node = result.StructuredContent is JsonElement json ? JsonNode.Parse(json.GetRawText()) : null;
        if (node is null && result.Content.OfType<TextContentBlock>().FirstOrDefault() is { } content) node = JsonNode.Parse(content.Text);
        return node is JsonObject obj ? obj["data"] ?? obj["result"] ?? obj : node ?? throw Unexpected(provider);
    }

    private static Dictionary<string, object?> FitArguments(JsonElement schema, JsonObject supplied)
    {
        var result = new Dictionary<string, object?>();
        if (supplied.Count == 0) return result;
        var props = schema.GetProperty("properties");
        if (supplied.All(e => props.TryGetProperty(e.Key, out _)))
            return supplied.ToDictionary(e => e.Key, e => (object?)e.Value);
        foreach (var group in new[] { "body", "query", "params" })
            if (props.TryGetProperty(group, out var nested) && nested.TryGetProperty("properties", out var fields)
                && supplied.All(e => fields.TryGetProperty(e.Key, out _))) { result[group] = supplied; return result; }
        throw new InvalidOperationException("The provider changed its tool inputs. No request was submitted.");
    }
}
