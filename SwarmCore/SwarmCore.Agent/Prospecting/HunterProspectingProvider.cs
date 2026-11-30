using System.Text.Json;

namespace SwarmCore.Agent.Prospecting;

public sealed class HunterProspectingProvider(HttpClient client) : ProspectProviderHttp(client),
    ICompanyEnrichmentProvider, IPersonDiscoveryProvider, IEmailDiscoveryProvider, IEmailVerificationProvider
{
    private const string Root = "https://api.hunter.io/v2/";
    public override ProspectProviderMetadata Metadata { get; } = new("hunter", "Hunter", ProspectCapability.CompanyEnrichment
        | ProspectCapability.PersonDiscovery | ProspectCapability.EmailDiscovery | ProspectCapability.EmailVerification,
        "https://hunter.io/api-documentation/v2", "Plan quotas apply. Domain results are published mailboxes; accept-all is not verified. Email verification can return Pending.",
        "Hunter credit (operation dependent)", null, 500, SupportedCriteria: ["Domain", "Name", "Email"]);

    public async Task<ProspectCompany?> EnrichCompanyAsync(string domain, string credential, CancellationToken ct = default)
    {
        domain = NormalizeDomain(domain);
        var result = await SendAsync(HttpMethod.Get, Query(Root + "companies/find", ("domain", domain)), credential, ct: ct);
        if (result is null) return null;
        var data = Get(result.Value, "data"); var found = Text(data, "domain");
        if (found is null || !MatchesDomain(found, domain) || Text(data, "name") is not { Length: > 0 } name) return null;
        var industry = Text(data, "category", "industry"); var employees = Int(data, "metrics", "employees");
        return new() { ProviderId = Metadata.Id, ProviderRecordId = Text(data, "id"), Name = name, Domain = domain, Website = "https://" + domain,
            Industry = industry, Employees = employees, Location = Text(data, "location"), MetadataJson = RecordMetadata(data),
            Assertions = Assertions(Root + "companies/find", (Text(data, "id") ?? "") + "@" + domain, ("Name", name), ("Domain", domain), ("Industry", industry),
                ("Employees", employees?.ToString()), ("Location", Text(data, "location")), ("Description", Text(data, "description"))) };
    }
    public async Task<ProspectPage<ProspectPerson>> SearchPeopleAsync(string domain, IReadOnlyList<string> titles, string credential, string? cursor = null, CancellationToken ct = default)
    {
        domain = NormalizeDomain(domain); var offset = cursor is null ? 0 : int.TryParse(cursor, out var n) && n >= 0 ? n : throw new ArgumentException("Invalid offset.");
        var result = await SendAsync(HttpMethod.Get, Query(Root + "domain-search", ("domain", domain), ("limit", "100"), ("offset", offset.ToString()), ("type", "personal")), credential, ct: ct);
        if (result is null) return new([]);
        var data = Get(result.Value, "data");
        if (Text(data, "domain") is not { } actual || !MatchesDomain(actual, domain)) return new([]);
        var raw = Items(data, "emails").ToArray();
        var people = raw.Select(x =>
        {
            var first = Text(x, "first_name"); var last = Text(x, "last_name"); var email = SafeEmail(Text(x, "value"));
            var title = Text(x, "position");
            var assertions = EmailAssertions(x, email, "ProviderReported", Root + "domain-search");
            return new ProspectPerson { ProviderId = Metadata.Id, FirstName = first, LastName = last,
                Name = string.Join(" ", new[] { first, last }.Where(x => !string.IsNullOrEmpty(x))), CompanyDomain = domain,
                Title = title, Email = email, EmailStatus = Text(x, "verification", "status") ?? "Unknown", Assertions = assertions, MetadataJson = RecordMetadata(x) };
        }).Where(x => x.Name.Length > 0 && (titles.Count == 0 || titles.Any(t => x.Title?.Contains(t, StringComparison.OrdinalIgnoreCase) == true))).ToArray();
        var total = Long(result.Value, "meta", "results");
        return new(people, raw.Length == 100 && (total is null || offset + raw.Length < total) ? (offset + 100).ToString() : null, total);
    }
    public async Task<ProspectEmailResult> FindEmailAsync(ProspectPerson person, string credential, CancellationToken ct = default)
    {
        var domain = NormalizeDomain(person.CompanyDomain ?? "");
        if (string.IsNullOrWhiteSpace(person.Name) && (string.IsNullOrWhiteSpace(person.FirstName) || string.IsNullOrWhiteSpace(person.LastName)))
            throw new ArgumentException("A full name is required for email discovery.");
        var url = Query(Root + "email-finder", ("domain", domain), ("first_name", person.FirstName), ("last_name", person.LastName),
            ("full_name", string.IsNullOrWhiteSpace(person.Name) ? null : person.Name));
        var result = await SendAsync(HttpMethod.Get, url, credential, ct: ct);
        if (result is null) return new(null, "Unknown", Metadata.Id, null, []);
        var data = Get(result.Value, "data"); var email = SafeEmail(Text(data, "email"));
        if (email is not null && !MatchesDomain(email.Split('@')[1], domain)) email = null;
        var status = Text(data, "verification", "status") ?? "Unknown";
        return new(email, status, Metadata.Id, Int(data, "score") / 100d, EmailAssertions(data, email, status, Root + "email-finder"));
    }
    public async Task<ProspectEmailResult> VerifyEmailAsync(string email, string credential, CancellationToken ct = default)
    {
        if (SafeEmail(email) is null) throw new ArgumentException("A valid email address is required.");
        var result = await SendAsync(HttpMethod.Get, Query(Root + "email-verifier", ("email", email)), credential, ct: ct);
        if (result is null) return new(null, "Unknown", Metadata.Id, null, []);
        var data = Get(result.Value, "data"); var returned = SafeEmail(Text(data, "email"));
        if (!string.Equals(email, returned, StringComparison.OrdinalIgnoreCase)) throw new ProspectProviderException(Metadata.Id, ProspectProviderError.InvalidResponse);
        var status = Text(data, "status") ?? "Unknown";
        return new(email, status, Metadata.Id, Int(data, "score") / 100d, EmailAssertions(data, email, status, Root + "email-verifier"));
    }
    private ProspectAssertion[] EmailAssertions(JsonElement data, string? email, string status, string sourceEndpoint)
    {
        if (email is null) return [];
        var sources = Items(data, "sources").Select(x => Text(x, "uri")).Where(x => x is not null && Uri.TryCreate(x, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https").ToArray();
        return (sources.Length == 0 ? [EvidenceReference(sourceEndpoint, email)] : sources).Select(x => new ProspectAssertion("Email", email, Metadata.Id, x!,
            DateTimeOffset.UtcNow, Int(data, "confidence") / 100d, status)).ToArray();
    }
}
