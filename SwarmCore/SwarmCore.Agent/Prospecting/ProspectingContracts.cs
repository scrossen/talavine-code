namespace SwarmCore.Agent.Prospecting;

[Flags]
public enum ProspectCapability { None = 0, CompanyDiscovery = 1, CompanyEnrichment = 2, PersonDiscovery = 4, PersonEnrichment = 8, EmailDiscovery = 16, EmailVerification = 32, Technologies = 64, BuyingSignals = 128 }

public sealed record ProspectProviderMetadata(string Id, string Name, ProspectCapability Capabilities,
    string DocumentationUrl, string Restrictions, string CostUnit, decimal? EstimatedUnitsPerLookup = null,
    int? RequestsPerMinute = null, int MaxPageSize = 100, string[]? SupportedCriteria = null,
    string RetentionPolicy = "Customer must review the provider agreement before export or redistribution.")
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CacheSemanticVersion { get; init; }
}

public sealed record ProspectSearchSpec
{
    public string Query { get; init; } = "";
    public string[] Keywords { get; init; } = [];
    public string[] Industries { get; init; } = [];
    public string[] ExcludedIndustries { get; init; } = [];
    public string[] Locations { get; init; } = [];
    public string[] Technologies { get; init; } = [];
    public string[] Titles { get; init; } = [];
    public string[] ExcludedDomains { get; init; } = [];
    public int? MinEmployees { get; init; }
    public int? MaxEmployees { get; init; }
    public decimal? MinRevenue { get; init; }
    public decimal? MaxRevenue { get; init; }
    public int Limit { get; init; } = 50;
    public int MinimumScore { get; init; }
    public bool RequireEmail { get; init; }
    public bool ExcludeExistingCustomers { get; init; }
    public string[] Signals { get; init; } = [];
    public string? SimilarToDomain { get; init; }
    public ProspectSimilarityOptions Similarity { get; init; } = new();
    public void Validate()
    {
        if (Similarity is null) throw new ArgumentException("Lookalike configuration is required.");
        Similarity.Validate();
        if (SimilarToDomain is { } seed && (seed.Length > 253 || seed.Any(char.IsControl) || string.IsNullOrWhiteSpace(seed)))
            throw new ArgumentException("Choose a valid company domain as the lookalike seed.");
        if (Limit is < 1 or > 1000 || MinimumScore is < 0 or > 100 || MinEmployees < 0 || MaxEmployees < 0 || MaxEmployees < MinEmployees
            || MinRevenue < 0 || MaxRevenue < 0 || MaxRevenue < MinRevenue || Query is null || Query.Length > 4000)
            throw new ArgumentException("Invalid search limits, score or ranges.");
        foreach (var values in new[] { Keywords, Industries, ExcludedIndustries, Locations, Technologies, Titles, ExcludedDomains, Signals })
            if (values is null || values.Length > 100 || values.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 300 || x.Any(char.IsControl)))
                throw new ArgumentException("Search lists must contain at most 100 bounded nonempty values.");
    }
}

public sealed record ProspectAssertion(string Field, string Value, string ProviderId, string SourceReference,
    DateTimeOffset RetrievedAt, double? Confidence = null, string VerificationStatus = "ProviderReported",
    DateTimeOffset? ObservedAt = null, DateTimeOffset? ExpiresAt = null);

public sealed record ProspectCompany
{
    public string ProviderId { get; init; } = "";
    public string? ProviderRecordId { get; init; }
    public string Name { get; init; } = "";
    public string Domain { get; init; } = "";
    public string Website { get; init; } = "";
    public string? Industry { get; init; }
    public int? Employees { get; init; }
    public string? Location { get; init; }
    public decimal? Revenue { get; init; }
    public ProspectPerson[] People { get; init; } = [];
    /// <summary>Provider previews awaiting identity and current-employer verification. Never
    /// count these as decision-makers, CRM relationships or email-enrichment targets.</summary>
    public ProspectPerson[] PendingPeople { get; init; } = [];
    public ProspectTechnology[] Technologies { get; init; } = [];
    public ProspectAssertion[] Assertions { get; init; } = [];
    public string? MetadataJson { get; init; }
}

public sealed record ProspectPerson
{
    public string ProviderId { get; init; } = "";
    public string? ProviderRecordId { get; init; }
    public string Name { get; init; } = "";
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
    public string? Title { get; init; }
    public string? CompanyDomain { get; init; }
    public string? Email { get; init; }
    public string? EmailStatus { get; init; }
    public string? LinkedInUrl { get; init; }
    public ProspectAssertion[] Assertions { get; init; } = [];
    public string? MetadataJson { get; init; }
}

public sealed record ProspectTechnology(string Name, string? Category, string ProviderId, string SourceReference, DateTimeOffset RetrievedAt,
    DateTimeOffset? ObservedAt = null);
public sealed record ProspectEmailResult(string? Email, string Status, string ProviderId, double? Confidence,
    ProspectAssertion[] Assertions);
public sealed record ProspectDiscoveryCoverage(int SearchHits, int PagesRead, int ReadFailures, int NoFit)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ProspectPageAttempt[]? Attempts { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int ContactPagesRead { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int ContactReadFailures { get; init; }
}
public sealed record ProspectPageAttempt(string Url, string Outcome);
public sealed record ProspectPage<T>(IReadOnlyList<T> Items, string? NextCursor = null, long? Total = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ProspectDiscoveryCoverage? DiscoveryCoverage { get; init; }
}

public interface IProspectingProvider { ProspectProviderMetadata Metadata { get; } }
public interface ICompanyDiscoveryProvider : IProspectingProvider
{ Task<ProspectPage<ProspectCompany>> SearchCompaniesAsync(ProspectSearchSpec search, string credential, string? cursor = null, CancellationToken ct = default); }
/// <summary>The host captures current canonical write baselines before a known domain is fetched.
/// The callback is host-private execution state, never provider data or model arguments.</summary>
public interface IObservedCompanyDiscoveryProvider : ICompanyDiscoveryProvider
{
    Task<ProspectPage<ProspectCompany>> SearchCompaniesObservedAsync(ProspectSearchSpec search, string credential,
        Func<string, CancellationToken, Task> beforeRead, string? cursor = null, CancellationToken ct = default);
}
public interface ICompanyEnrichmentProvider : IProspectingProvider
{ Task<ProspectCompany?> EnrichCompanyAsync(string domain, string credential, CancellationToken ct = default); }
public interface IPersonDiscoveryProvider : IProspectingProvider
{ Task<ProspectPage<ProspectPerson>> SearchPeopleAsync(string domain, IReadOnlyList<string> titles, string credential, string? cursor = null, CancellationToken ct = default); }
public interface IPersonEnrichmentProvider : IProspectingProvider
{ Task<ProspectPerson?> EnrichPersonAsync(ProspectPerson person, string credential, CancellationToken ct = default); }
public interface IEmailDiscoveryProvider : IProspectingProvider
{ Task<ProspectEmailResult> FindEmailAsync(ProspectPerson person, string credential, CancellationToken ct = default); }
public interface IEmailVerificationProvider : IProspectingProvider
{ Task<ProspectEmailResult> VerifyEmailAsync(string email, string credential, CancellationToken ct = default); }
public interface ITechnologyIntelligenceProvider : IProspectingProvider
{ Task<IReadOnlyList<ProspectTechnology>> GetTechnologiesAsync(string domain, string credential, CancellationToken ct = default); }

public enum ProspectProviderError { Authentication, PlanRestriction, RateLimited, Unavailable, InvalidRequest, InvalidResponse, Pending }
public sealed class ProspectProviderException(string providerId, ProspectProviderError category, TimeSpan? retryAfter = null)
    : Exception($"{providerId}: {category}." )
{
    public string ProviderId { get; } = providerId;
    public ProspectProviderError Category { get; } = category;
    public TimeSpan? RetryAfter { get; } = retryAfter;
    /// <summary>Provider-owned proof that this failed operation made no external change.
    /// Never infer this from an HTTP status for paid or mutating operations.</summary>
    public bool NoExternalEffect { get; init; }
}
