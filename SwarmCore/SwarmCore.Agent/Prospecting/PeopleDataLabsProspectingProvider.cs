using System.Text.Json;

namespace SwarmCore.Agent.Prospecting;

public sealed class PeopleDataLabsProspectingProvider(HttpClient client) : ProspectProviderHttp(client), ICompanyDiscoveryProvider,
    ICompanyEnrichmentProvider, IPersonDiscoveryProvider, IPersonEnrichmentProvider, IEmailDiscoveryProvider
{
    private const string Root = "https://api.peopledatalabs.com/v5/";
    public override ProspectProviderMetadata Metadata { get; } = new("peopledatalabs", "People Data Labs", ProspectCapability.CompanyDiscovery
        | ProspectCapability.CompanyEnrichment | ProspectCapability.PersonDiscovery | ProspectCapability.PersonEnrichment | ProspectCapability.EmailDiscovery | ProspectCapability.BuyingSignals,
        "https://docs.peopledatalabs.com/docs/company-search-api", "Company and person dataset/field-bundle subscriptions are separate. Credits and licensed fields vary by plan. Scroll tokens expire. No technology-filter support advertised.",
        "PDL credit (dataset dependent)", 1, MaxPageSize: 100, SupportedCriteria: ["Keywords", "Industries", "ExcludedIndustries", "Locations", "MinEmployees", "MaxEmployees", "ExcludedDomains", "Titles"]);
    public async Task<ProspectPage<ProspectCompany>> SearchCompaniesAsync(ProspectSearchSpec search, string credential, string? cursor = null, CancellationToken ct = default)
    {
        search.Validate();
        if (search.Technologies.Length > 0) throw new ArgumentException("People Data Labs company search does not support this technology filter; select a provider advertising it.");
        var must = new List<object>(); var mustNot = new List<object>();
        if (search.Industries.Length > 0) must.Add(Terms("industry", search.Industries));
        if (search.Locations.Length > 0) must.Add(new { @bool = new { should = search.Locations.Select(x => Match("location.name", x)).ToArray(), minimum_should_match = 1 } });
        foreach (var keyword in search.Keywords) must.Add(Match("summary", keyword));
        if (search.MinEmployees is not null || search.MaxEmployees is not null)
        {
            var bounds = new Dictionary<string, int>(); if (search.MinEmployees is { } min) bounds["gte"] = min; if (search.MaxEmployees is { } max) bounds["lte"] = max;
            must.Add(new { range = new Dictionary<string, object> { ["employee_count"] = bounds } });
        }
        if (search.ExcludedIndustries.Length > 0) mustNot.Add(Terms("industry", search.ExcludedIndustries));
        if (search.ExcludedDomains.Length > 0) mustNot.Add(Terms("website", search.ExcludedDomains.Select(NormalizeDomain).ToArray()));
        if (must.Count == 0) throw new ArgumentException("At least one supported company search filter is required.");
        var payload = SearchPayload(new { @bool = new { must, must_not = mustNot } }, Math.Min(100, search.Limit), cursor);
        var result = await SendAsync(HttpMethod.Post, Root + "company/search", credential, payload, ct: ct);
        if (result is null) return new([]);
        return new(Items(result.Value, "data").Select(x => Company(x, Root + "company/search")).Where(x => x is not null).Cast<ProspectCompany>().ToArray(),
            Text(result.Value, "scroll_token"), Long(result.Value, "total"));
    }
    public async Task<ProspectCompany?> EnrichCompanyAsync(string domain, string credential, CancellationToken ct = default)
    {
        domain = NormalizeDomain(domain);
        var result = await SendAsync(HttpMethod.Get, Query(Root + "company/enrich", ("website", domain)), credential, ct: ct);
        var company = result is null ? null : Company(result.Value, Root + "company/enrich");
        return company is not null && MatchesDomain(company.Domain, domain) ? company : null;
    }
    public async Task<ProspectPage<ProspectPerson>> SearchPeopleAsync(string domain, IReadOnlyList<string> titles, string credential, string? cursor = null, CancellationToken ct = default)
    {
        domain = NormalizeDomain(domain); var must = new List<object> { Terms("job_company_website", [domain]) };
        if (titles.Count > 0) must.Add(new { @bool = new { should = titles.Select(x => Match("job_title", x)).ToArray(), minimum_should_match = 1 } });
        var result = await SendAsync(HttpMethod.Post, Root + "person/search", credential, SearchPayload(new { @bool = new { must } }, 100, cursor), ct: ct);
        if (result is null) return new([]);
        return new(Items(result.Value, "data").Select(x => Person(x, Root + "person/search")).Where(x => x is not null && x.CompanyDomain is not null && MatchesDomain(x.CompanyDomain, domain)).Cast<ProspectPerson>().ToArray(),
            Text(result.Value, "scroll_token"), Long(result.Value, "total"));
    }
    public async Task<ProspectPerson?> EnrichPersonAsync(ProspectPerson person, string credential, CancellationToken ct = default)
    {
        if (person.LinkedInUrl is null && (person.CompanyDomain is null || string.IsNullOrWhiteSpace(person.Name)))
            throw new ArgumentException("A professional profile or name and company domain is required.");
        var result = await SendAsync(HttpMethod.Get, Query(Root + "person/enrich", ("name", person.Name), ("profile", person.LinkedInUrl),
            ("company", person.CompanyDomain), ("min_likelihood", "6")), credential, ct: ct);
        var matched = result is null ? null : Person(Get(result.Value, "data"), Root + "person/enrich");
        if (matched is null || !MatchesPerson(person, matched) || (person.CompanyDomain is not null && (matched.CompanyDomain is null || !MatchesDomain(matched.CompanyDomain, person.CompanyDomain)))) return null;
        return matched;
    }
    public async Task<ProspectEmailResult> FindEmailAsync(ProspectPerson person, string credential, CancellationToken ct = default)
    {
        var found = await EnrichPersonAsync(person, credential, ct);
        return new(found?.Email, "ProviderReported", Metadata.Id, null, found?.Assertions ?? []);
    }
    private static object Terms(string field, IReadOnlyList<string> values) => new { terms = new Dictionary<string, object> { [field] = values.Select(x => x.ToLowerInvariant()).ToArray() } };
    private static object Match(string field, string text) => new { match = new Dictionary<string, string> { [field] = text.ToLowerInvariant() } };
    private static Dictionary<string, object> SearchPayload(object query, int size, string? cursor)
    {
        var payload = new Dictionary<string, object> { ["query"] = query, ["size"] = size, ["pretty"] = false };
        if (cursor is not null)
        {
            if (cursor.Length > 4096 || cursor.Any(char.IsControl)) throw new ArgumentException("Invalid provider cursor.");
            payload["scroll_token"] = cursor;
        }
        return payload;
    }
    private ProspectCompany? Company(JsonElement data, string source)
    {
        var domain = Text(data, "website"); var name = Text(data, "name");
        if (domain is null || string.IsNullOrEmpty(name)) return null;
        try { domain = NormalizeDomain(domain); } catch (ArgumentException) { return null; }
        var industry = Text(data, "industry"); var employees = Int(data, "employee_count"); var location = Text(data, "location", "name");
        return new() { ProviderId = Metadata.Id, ProviderRecordId = Text(data, "id"), Name = name, Domain = domain, Website = "https://" + domain,
            Industry = industry, Employees = employees, Location = location, MetadataJson = RecordMetadata(data),
            Assertions = Assertions(source, (Text(data, "id") ?? "") + "@" + domain, ("Name", name), ("Domain", domain), ("Industry", industry),
                ("Employees", employees?.ToString()), ("Location", location), ("Description", Text(data, "summary")))
                .Concat(SignalAssertions(data, source, domain)).ToArray() };
    }
    private IEnumerable<ProspectAssertion> SignalAssertions(JsonElement data, string endpoint, string domain)
    {
        var now = DateTimeOffset.UtcNow; var identity = Text(data, "id") ?? domain;
        if (DateTimeOffset.TryParse(Text(data, "last_funding_date"), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var fundingDate) && fundingDate <= now
            && Text(data, "latest_funding_stage") is { Length: > 0 } stage)
            yield return new("Signal.Funding", JsonSerializer.Serialize(new { stage, date = fundingDate.ToString("O") }), Metadata.Id,
                EvidenceReference(endpoint, identity + ":funding:" + fundingDate.ToString("O")), now,
                VerificationStatus: "ProviderReported", ObservedAt: fundingDate);
        DateTimeOffset? observed = null;
        var history = Get(data, "employee_count_by_month");
        if (history.ValueKind == JsonValueKind.Object)
            foreach (var month in history.EnumerateObject())
                if (month.Value.ValueKind == JsonValueKind.Number && month.Value.TryGetInt32(out var count) && count >= 0
                    && DateTime.TryParseExact(month.Name, "yyyy-MM", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var start))
                {
                    var end = new DateTimeOffset(start, TimeSpan.Zero).AddMonths(1).AddTicks(-1);
                    if (end <= now && (observed is null || end > observed)) observed = end;
                }
        foreach (var period in new[] { "3_month", "6_month", "12_month", "24_month" })
        {
            var growth = Get(data, "employee_growth_rate", period);
            if (growth.ValueKind == JsonValueKind.Number && growth.TryGetDecimal(out var ratio) && ratio >= -1)
                yield return new("Signal.EmployeeGrowth." + period, ratio.ToString(System.Globalization.CultureInfo.InvariantCulture), Metadata.Id,
                    EvidenceReference(endpoint, identity + ":employee_growth_rate:" + period), now,
                    VerificationStatus: "ProviderReported", ObservedAt: observed);
        }
    }
    private ProspectPerson? Person(JsonElement data, string source)
    {
        var name = Text(data, "full_name"); if (string.IsNullOrEmpty(name)) return null;
        var domain = Text(data, "job_company_website");
        if (domain is not null) { try { domain = NormalizeDomain(domain); } catch (ArgumentException) { return null; } }
        var email = SafeEmail(Text(data, "work_email")); var title = Text(data, "job_title");
        return new() { ProviderId = Metadata.Id, ProviderRecordId = Text(data, "id"), Name = name, FirstName = Text(data, "first_name"),
            LastName = Text(data, "last_name"), CompanyDomain = domain, Title = title, Email = email, EmailStatus = "ProviderReported", LinkedInUrl = Text(data, "linkedin_url"),
            Assertions = Assertions(source, Text(data, "id") ?? (name + "@" + domain), ("Name", name), ("CompanyDomain", domain), ("Title", title), ("Email", email)), MetadataJson = RecordMetadata(data) };
    }
}
