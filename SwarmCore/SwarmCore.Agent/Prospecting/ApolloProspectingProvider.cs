using System.Text.Json;

namespace SwarmCore.Agent.Prospecting;

public sealed class ApolloProspectingProvider(HttpClient client) : ProspectProviderHttp(client),
    ICompanyDiscoveryProvider, ICompanyEnrichmentProvider, IPersonDiscoveryProvider, IPersonEnrichmentProvider, IEmailDiscoveryProvider, ITechnologyIntelligenceProvider
{
    private const string Root = "https://api.apollo.io/api/v1/";
    public override ProspectProviderMetadata Metadata { get; } = new("apollo", "Apollo", ProspectCapability.CompanyDiscovery
        | ProspectCapability.CompanyEnrichment | ProspectCapability.PersonDiscovery | ProspectCapability.PersonEnrichment | ProspectCapability.EmailDiscovery
        | ProspectCapability.Technologies | ProspectCapability.BuyingSignals,
        "https://docs.apollo.io/reference/organization-search", "Endpoint-scoped API key and eligible account required. People search is redacted; enrichment consumes additional credits. No phone or personal-email reveal requested.",
        "Apollo credit", 1, SupportedCriteria: ["Keywords", "Locations", "MinEmployees", "MaxEmployees", "Technologies", "Titles", "ExcludedDomains"]);

    public async Task<ProspectPage<ProspectCompany>> SearchCompaniesAsync(ProspectSearchSpec search, string credential, string? cursor = null, CancellationToken ct = default)
    {
        search.Validate(); var page = Page(cursor); var size = Math.Min(100, search.Limit);
        var payload = new Dictionary<string, object?> { ["page"] = page, ["per_page"] = size };
        if (search.Keywords.Length > 0) payload["q_organization_keyword_tags"] = search.Keywords;
        if (search.Locations.Length > 0) payload["organization_locations"] = search.Locations;
        if (search.Technologies.Length > 1) throw new ArgumentException("Apollo company search supports any-of technology filtering. Use a single technology or qualify all-of matches after enrichment.");
        if (search.Technologies.Length > 0) payload["currently_using_any_of_technology_uids"] = search.Technologies;
        if (search.Industries.Length > 0) payload["q_organization_keyword_tags"] = search.Keywords.Concat(search.Industries).ToArray();
        if (search.ExcludedIndustries.Length > 0) payload["q_not_organization_keyword_tags"] = search.ExcludedIndustries;
        if (search.MinRevenue is not null || search.MaxRevenue is not null)
        {
            var range = new Dictionary<string, decimal>();
            if (search.MinRevenue is { } minRevenue) range["min"] = minRevenue;
            if (search.MaxRevenue is { } maxRevenue) range["max"] = maxRevenue;
            payload["revenue_range"] = range;
        }
        if (search.MinEmployees is not null || search.MaxEmployees is not null)
            payload["organization_num_employees_ranges"] = new[] { $"{search.MinEmployees ?? 1},{search.MaxEmployees ?? 1000000}" };
        if (search.ExcludedDomains.Length > 0) payload["not_organization_websites_list"] = search.ExcludedDomains;
        var result = await SendAsync(HttpMethod.Post, Root + "mixed_companies/search", credential, payload, ct: ct);
        if (result is null) return new([]);
        var raw = Items(result.Value, "organizations").ToArray();
        var companies = raw.Select(x => Company(x, Root + "mixed_companies/search")).Where(x => x is not null).Cast<ProspectCompany>().ToArray();
        var total = Long(result.Value, "pagination", "total_entries");
        return new(companies, raw.Length == size && page < 500 && (total is null || page * size < total) ? (page + 1).ToString() : null, total);
    }
    public async Task<ProspectCompany?> EnrichCompanyAsync(string domain, string credential, CancellationToken ct = default)
    {
        domain = NormalizeDomain(domain);
        var result = await SendAsync(HttpMethod.Get, Query(Root + "organizations/enrich", ("domain", domain)), credential, ct: ct);
        var company = result is null ? null : Company(Get(result.Value, "organization"), Root + "organizations/enrich");
        return company is not null && MatchesDomain(company.Domain, domain) ? company : null;
    }
    public async Task<ProspectPage<ProspectPerson>> SearchPeopleAsync(string domain, IReadOnlyList<string> titles, string credential, string? cursor = null, CancellationToken ct = default)
    {
        domain = NormalizeDomain(domain); var page = Page(cursor);
        var result = await SendAsync(HttpMethod.Post, Root + "mixed_people/api_search", credential, new
        { q_organization_domains_list = new[] { domain }, person_titles = titles, page, per_page = 100 }, ct: ct);
        if (result is null) return new([]);
        var raw = Items(result.Value, "people").ToArray();
        // Search may report obscured surnames; never treat them as complete names for matching.
        var people = raw.Select(x => Person(x, domain, Root + "mixed_people/api_search")).Where(x => x is not null).Cast<ProspectPerson>().ToArray();
        var total = Long(result.Value, "total_entries");
        return new(people, raw.Length == 100 && page < 500 && (total is null || page * 100 < total) ? (page + 1).ToString() : null, total);
    }
    public async Task<ProspectPerson?> EnrichPersonAsync(ProspectPerson person, string credential, CancellationToken ct = default)
    {
        var ownId = person.ProviderId == Metadata.Id && !string.IsNullOrWhiteSpace(person.ProviderRecordId);
        if (!ownId && person.LinkedInUrl is null && (string.IsNullOrEmpty(person.Name) || person.CompanyDomain is null))
            throw new ArgumentException("A person identifier or name and company domain is required.");
        var payload = new Dictionary<string, object?> { ["reveal_personal_emails"] = false, ["reveal_phone_number"] = false };
        if (ownId) payload["id"] = person.ProviderRecordId;
        else
        {
            if (person.LinkedInUrl is not null) payload["linkedin_url"] = person.LinkedInUrl;
            if (person.FirstName is not null) payload["first_name"] = person.FirstName;
            if (person.LastName is not null) payload["last_name"] = person.LastName;
            if ((string.IsNullOrWhiteSpace(person.FirstName) || string.IsNullOrWhiteSpace(person.LastName)) && !string.IsNullOrWhiteSpace(person.Name))
                payload["name"] = person.Name;
            if (person.CompanyDomain is not null) payload["domain"] = NormalizeDomain(person.CompanyDomain);
        }
        var result = await SendAsync(HttpMethod.Post, Root + "people/match", credential, payload, ct: ct);
        if (result is null || Text(result.Value, "match_confidence") is "none" or "low") return null;
        var match = Person(Get(result.Value, "person"), source: Root + "people/match");
        if (match is null || ownId && match.ProviderRecordId != person.ProviderRecordId || !MatchesPerson(person, match)
            || (person.CompanyDomain is not null && (match.CompanyDomain is null || !MatchesDomain(match.CompanyDomain, person.CompanyDomain)))) return null;
        return match;
    }
    public async Task<ProspectEmailResult> FindEmailAsync(ProspectPerson person, string credential, CancellationToken ct = default)
    {
        var match = await EnrichPersonAsync(person, credential, ct);
        return new(match?.Email, match?.EmailStatus ?? "Unknown", Metadata.Id, null, match?.Assertions ?? []);
    }
    public async Task<IReadOnlyList<ProspectTechnology>> GetTechnologiesAsync(string domain, string credential, CancellationToken ct = default)
        => (await EnrichCompanyAsync(domain, credential, ct))?.Technologies ?? [];
    private ProspectCompany? Company(JsonElement value, string source)
    {
        var domain = Text(value, "primary_domain") ?? Text(value, "website_url");
        if (domain is null) return null;
        try { domain = NormalizeDomain(domain); } catch (ArgumentException) { return null; }
        var name = Text(value, "name"); if (string.IsNullOrWhiteSpace(name)) return null;
        var industry = Text(value, "industry"); var employees = Int(value, "estimated_num_employees");
        var location = string.Join(", ", new[] { Text(value, "city"), Text(value, "state"), Text(value, "country") }.Where(x => !string.IsNullOrEmpty(x)));
        var revenueValue = Get(value, "annual_revenue");
        decimal? revenue = revenueValue.ValueKind == JsonValueKind.Number && revenueValue.TryGetDecimal(out var amount) ? amount : null;
        var assertions = Assertions(source, (Text(value, "id") ?? "") + "@" + domain, ("Name", name), ("Domain", domain), ("Industry", industry),
            ("Employees", employees?.ToString()), ("Location", location), ("Description", Text(value, "short_description")), ("Revenue", revenue?.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return new() { ProviderId = Metadata.Id, ProviderRecordId = Text(value, "id"), Name = name, Domain = domain, Website = "https://" + domain,
            Industry = industry, Employees = employees, Location = location, Revenue = revenue,
            Technologies = Items(value, "current_technologies").Where(x => Text(x, "name") is { Length: > 0 }).Select(x =>
                new ProspectTechnology(Text(x, "name")!, Text(x, "category"), Metadata.Id,
                    EvidenceReference(source, (Text(value, "id") ?? domain) + ":technology:" + (Text(x, "uid") ?? Text(x, "name"))), DateTimeOffset.UtcNow))
                .DistinctBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Take(500).ToArray(),
            Assertions = assertions.Concat(FundingAssertions(value, source, domain)).ToArray(), MetadataJson = RecordMetadata(value) };
    }
    private IEnumerable<ProspectAssertion> FundingAssertions(JsonElement value, string endpoint, string domain)
    {
        var now = DateTimeOffset.UtcNow; var found = false;
        foreach (var funding in Items(value, "funding_events").Take(100))
        {
            var dateText = Text(funding, "date");
            if (!DateTimeOffset.TryParse(dateText, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var observed) || observed > now) continue;
            var stage = Text(funding, "type"); if (string.IsNullOrEmpty(stage)) continue;
            var source = Text(funding, "news_url");
            if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(uri.UserInfo))
                source = EvidenceReference(endpoint, (Text(value, "id") ?? domain) + ":funding:" + (Text(funding, "id") ?? observed.ToString("O")));
            var amount = Get(funding, "amount");
            var assertion = JsonSerializer.Serialize(new { stage, amount = amount.ValueKind is JsonValueKind.String ? amount.GetString()
                : amount.ValueKind is JsonValueKind.Number ? amount.GetRawText() : null, currency = Text(funding, "currency"), date = observed.ToString("O") });
            found = true;
            yield return new("Signal.Funding", assertion, Metadata.Id, source!, now, VerificationStatus: "ProviderReported", ObservedAt: observed);
        }
        if (!found && DateTimeOffset.TryParse(Text(value, "latest_funding_round_date"), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var latest) && latest <= now && Text(value, "latest_funding_stage") is { Length: > 0 } latestStage)
            yield return new("Signal.Funding", JsonSerializer.Serialize(new { stage = latestStage, date = latest.ToString("O") }), Metadata.Id,
                EvidenceReference(endpoint, (Text(value, "id") ?? domain) + ":funding:" + latest.ToString("O")), now,
                VerificationStatus: "ProviderReported", ObservedAt: latest);
    }
    private ProspectPerson? Person(JsonElement value, string? searchedDomain = null, string? source = null)
    {
        var id = Text(value, "id"); var first = Text(value, "first_name"); var last = Text(value, "last_name");
        var name = Text(value, "name") ?? string.Join(" ", new[] { first, last }.Where(x => !string.IsNullOrEmpty(x)));
        if (string.IsNullOrEmpty(id) && string.IsNullOrEmpty(name)) return null;
        // The search filter can match previous employers. Do not invent current employment
        // from the requested domain when the result's organization has no domain evidence.
        var domain = Text(value, "organization", "primary_domain");
        if (domain is not null) { try { domain = NormalizeDomain(domain); } catch (ArgumentException) { return null; } }
        var email = SafeEmail(Text(value, "email")); var title = Text(value, "title");
        return new() { ProviderId = Metadata.Id, ProviderRecordId = id, Name = name, FirstName = first, LastName = last,
            CompanyDomain = domain, Title = title, Email = email, EmailStatus = Text(value, "email_status"), LinkedInUrl = Text(value, "linkedin_url"),
            Assertions = Assertions(source ?? Root + "people/match", id ?? (name + "@" + domain), ("Name", name), ("Title", title), ("Email", email), ("CompanyDomain", domain)), MetadataJson = RecordMetadata(value) };
    }
}
