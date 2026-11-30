using System.Text.Json;

namespace SwarmCore.Agent.Prospecting;

public sealed class WappalyzerProspectingProvider(HttpClient client) : ProspectProviderHttp(client), ITechnologyIntelligenceProvider
{
    public override ProspectProviderMetadata Metadata { get; } = new("wappalyzer", "Wappalyzer", ProspectCapability.Technologies,
        "https://www.wappalyzer.com/docs/api/v2/lookup/", "Business plan required. Synchronous non-recursive lookup only; empty results are not successful enrichment.",
        "Wappalyzer credit", 1, 600, 10, ["Domain"]);
    public async Task<IReadOnlyList<ProspectTechnology>> GetTechnologiesAsync(string domain, string credential, CancellationToken ct = default)
    {
        domain = NormalizeDomain(domain);
        var result = await SendAsync(HttpMethod.Get, Query("https://api.wappalyzer.com/v2/lookup/", ("urls", "https://" + domain), ("recursive", "false"),
            ("live", "false"), ("denoise", "true")), credential, ct: ct);
        if (result is null) return [];
        if (result.Value.ValueKind != JsonValueKind.Array) throw new ProspectProviderException(Metadata.Id, ProspectProviderError.InvalidResponse);
        var technologies = new List<ProspectTechnology>();
        foreach (var site in Items(result.Value))
        {
            var url = Text(site, "url");
            if (url is null || !MatchesDomain(url, domain)) continue;
            foreach (var tech in Items(site, "technologies"))
                if (Text(tech, "name") is { Length: > 0 } name)
                    technologies.Add(new(name, Items(tech, "categories").Select(x => Text(x, "name")).FirstOrDefault(), Metadata.Id,
                        EvidenceReference("https://api.wappalyzer.com/v2/lookup/", domain + ":" + name), DateTimeOffset.UtcNow));
        }
        return technologies.DistinctBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}

public sealed class BuiltWithProspectingProvider(HttpClient client) : ProspectProviderHttp(client), ITechnologyIntelligenceProvider, ICompanyDiscoveryProvider
{
    public override ProspectProviderMetadata Metadata { get; } = new("builtwith", "BuiltWith", ProspectCapability.Technologies | ProspectCapability.CompanyDiscovery,
        "https://api.builtwith.com/domain-api", "API credits required. Technology data must not be resold as-is or exposed as duplicate BuiltWith functionality. Lists API subscription is separate; discovery requires technology names and ISO country codes.",
        "BuiltWith API credit (Domain/List operation dependent)", null, MaxPageSize: 1000, SupportedCriteria: ["Domain", "Technologies", "Locations", "MinEmployees"],
        RetentionPolicy: "Use only under BuiltWith standard terms. No raw-data resale or duplicate service; exports require licensed permission.");
    public async Task<ProspectPage<ProspectCompany>> SearchCompaniesAsync(ProspectSearchSpec search, string credential, string? cursor = null, CancellationToken ct = default)
    {
        search.Validate();
        if (string.IsNullOrWhiteSpace(credential)) throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Authentication);
        if (search.Technologies.Length is < 1 or > 17) throw new ArgumentException("BuiltWith discovery requires one primary technology and at most sixteen additional technologies.");
        if (search.Locations.Any(x => x.Length != 2 || !x.All(char.IsAsciiLetter)))
            throw new ArgumentException("BuiltWith locations must be two-letter country codes.");
        if (cursor is not null && (cursor.Length > 4096 || cursor.Any(char.IsControl))) throw new ArgumentException("Invalid provider cursor.");
        var result = await SendAsync(HttpMethod.Get, Query("https://api.builtwith.com/lists13/api.json", ("TECH", search.Technologies[0].Replace(' ', '-')),
            ("OTHERTECHS", search.Technologies.Length > 1 ? string.Join(',', search.Technologies.Skip(1).Select(x => x.Replace(' ', '-'))) : null),
            ("META", "yes"), ("COUNTRY", search.Locations.Length > 0 ? string.Join(',', search.Locations) : null),
            ("EMPLOYEES", search.MinEmployees is { } min ? min + "|GTE" : null), ("OFFSET", cursor)), "API " + credential, header: "Authorization", ct: ct);
        if (result is null) return new([]);
        if (Items(result.Value, "Errors").Any()) throw new ProspectProviderException(Metadata.Id, ProspectProviderError.InvalidRequest);
        var companies = new List<ProspectCompany>();
        foreach (var row in Items(result.Value, "Results"))
        {
            if (Text(row, "D") is not { } domain) continue;
            try { domain = NormalizeDomain(domain); } catch (ArgumentException) { continue; }
            if (search.ExcludedDomains.Any(x => MatchesDomain(x, domain))) continue;
            var employees = Int(row, "E");
            if (search.MaxEmployees is { } max && (employees is null || employees > max)) continue;
            var name = Text(row, "META", "CompanyName") ?? domain;
            var industry = Text(row, "META", "Vertical");
            var location = string.Join(", ", new[] { Text(row, "META", "City"), Text(row, "META", "State"), Text(row, "META", "Country") }.Where(x => !string.IsNullOrEmpty(x)));
            var now = DateTimeOffset.UtcNow;
            companies.Add(new() { ProviderId = Metadata.Id, Domain = domain, Name = name, Website = "https://" + domain, Industry = industry,
                Employees = employees, Location = location, Assertions = Assertions("https://api.builtwith.com/lists13/api.json", domain, ("Name", name), ("Domain", domain), ("Industry", industry), ("Employees", employees?.ToString()), ("Location", location)),
                Technologies = search.Technologies.Select(x => new ProspectTechnology(x, null, Metadata.Id,
                    EvidenceReference("https://api.builtwith.com/lists13/api.json", domain + ":" + x), now)).ToArray() });
        }
        var next = Text(result.Value, "NextOffset");
        return new(companies.Take(search.Limit).ToArray(), next == "END" ? null : next);
    }
    public async Task<IReadOnlyList<ProspectTechnology>> GetTechnologiesAsync(string domain, string credential, CancellationToken ct = default)
    {
        domain = NormalizeDomain(domain);
        if (string.IsNullOrWhiteSpace(credential)) throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Authentication);
        var result = await SendAsync(HttpMethod.Get, Query("https://api.builtwith.com/v26/api.json", ("LOOKUP", domain),
            ("LIVEONLY", "yes"), ("NOPII", "yes")), "API " + credential, header: "Authorization", ct: ct);
        if (result is null) return [];
        if (Items(result.Value, "Errors").Any()) throw new ProspectProviderException(Metadata.Id, ProspectProviderError.InvalidRequest);
        var technologies = new List<ProspectTechnology>();
        foreach (var site in Items(result.Value, "Results"))
        {
            var lookup = Text(site, "Lookup");
            if (lookup is null || !MatchesDomain(lookup, domain)) continue;
            foreach (var path in Items(site, "Result", "Paths"))
            foreach (var tech in Items(path, "Technologies"))
            {
                if (Text(tech, "Name") is not { Length: > 0 } name) continue;
                var categories = Items(tech, "Categories").Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : null);
                var observed = ParseObserved(Get(tech, "LastDetected"));
                technologies.Add(new(name, categories.FirstOrDefault(), Metadata.Id,
                    EvidenceReference("https://api.builtwith.com/v26/api.json", domain + ":" + name), DateTimeOffset.UtcNow, observed));
            }
        }
        return technologies.DistinctBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }
    private static DateTimeOffset? ParseObserved(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(value.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var date)) return date;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) && n is > 0 and < 253402300800000)
            return DateTimeOffset.FromUnixTimeMilliseconds(n);
        return null;
    }
}
