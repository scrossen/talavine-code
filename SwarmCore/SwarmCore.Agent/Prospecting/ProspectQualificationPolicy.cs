using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Globalization;

namespace SwarmCore.Agent.Prospecting;

public sealed record ProspectCriterionAssessment(string Criterion, string Status, int? Score,
    string? SourceReference = null, string? Quote = null);
public sealed record ProspectQualificationResult(int? Score, string Method, string Explanation,
    ProspectCriterionAssessment[] Criteria, string[] Unknowns, string[] SourceReferences,
    string? Model, string PromptVersion, string CriteriaVersion, DateTimeOffset EvaluatedAt,
    string? EvidenceVersion = null, ProspectSimilarityResult? Similarity = null);

/// <summary>Only exact, current source assertions may support a model assessment. Missing evidence
/// remains unknown and is never converted to a negative finding or a personal connection.</summary>
public static class ProspectQualificationPolicy
{
    public const string PromptVersion = "prospect-qualification.v1";
    public static string CriteriaVersion(ProspectSearchSpec spec) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(spec))));
    public static string EvidenceVersion(ProspectCompany company, string? baselineVersion = null) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(company) + (baselineVersion is null ? "" : "|lookalike:" + baselineVersion))));
    /// <summary>Stable while effective evidence eligibility is unchanged; freshness, future-date
    /// and expiry transitions invalidate replay even if stored source bytes are identical.</summary>
    public static string EvaluationEvidenceVersion(ProspectCompany company, DateTimeOffset now, string? similarityInputVersion = null)
    {
        var eligibility = JsonSerializer.Serialize(new
        {
            Assertions = company.Assertions.Select(a => Valid(a, now)).ToArray(),
            People = company.People.Select(p => p.Assertions.Select(a => Valid(a, now)).ToArray()).ToArray(),
            Technologies = company.Technologies.Select(t => ValidTechnology(t, now)).ToArray(),
        });
        return EvidenceVersion(company, "qualification-input.v1:" + ProspectSimilarityPolicy.Hash(eligibility) + ":" + similarityInputVersion);
    }

    public static ProspectQualificationResult Evaluate(ProspectSearchSpec spec, ProspectCompany company,
        DateTimeOffset now, ProspectCriterionAssessment[]? proposed = null, string? model = null, ProspectSimilarityResult? similarity = null)
    {
        spec.Validate();
        var criteria = new List<ProspectCriterionAssessment>();
        bool Aligned(ProspectAssertion assertion, string? field) => field?.ToLowerInvariant() switch
        {
            "employees" => company.Employees is { } count && int.TryParse(assertion.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var reportedCount) && reportedCount == count,
            "revenue" => company.Revenue is { } revenue && decimal.TryParse(assertion.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var reportedRevenue) && reportedRevenue == revenue,
            "industry" => string.Equals(assertion.Value.Trim(), company.Industry?.Trim(), StringComparison.OrdinalIgnoreCase),
            "location" => string.Equals(assertion.Value.Trim(), company.Location?.Trim(), StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
        void Add(string name, bool? matches, string? field = null)
        {
            var evidence = company.Assertions.FirstOrDefault(x => x.Field.Equals(field, StringComparison.OrdinalIgnoreCase)
                && Valid(x, now) && Aligned(x, field));
            criteria.Add(new(name, matches is null || evidence is null ? "Unknown" : matches.Value ? "Match" : "Mismatch",
                matches is null || evidence is null ? null : matches.Value ? 100 : 0,
                evidence?.SourceReference, evidence?.Value));
        }
        if (spec.MinEmployees is not null || spec.MaxEmployees is not null)
            Add("Employee range", company.Employees is null ? null :
                (spec.MinEmployees is null || company.Employees >= spec.MinEmployees)
                && (spec.MaxEmployees is null || company.Employees <= spec.MaxEmployees), "employees");
        if (spec.MinRevenue is not null || spec.MaxRevenue is not null)
            Add("Revenue range", company.Revenue is null ? null :
                (spec.MinRevenue is null || company.Revenue >= spec.MinRevenue)
                && (spec.MaxRevenue is null || company.Revenue <= spec.MaxRevenue), "revenue");
        if (spec.Industries.Length > 0) Add("Industry", company.Industry is null ? null :
            spec.Industries.Any(x => company.Industry.Equals(x, StringComparison.OrdinalIgnoreCase)), "industry");
        if (spec.ExcludedIndustries.Length > 0) Add("Industry exclusions", company.Industry is null ? null :
            !spec.ExcludedIndustries.Any(x => company.Industry.Equals(x, StringComparison.OrdinalIgnoreCase)), "industry");
        if (spec.Locations.Length > 0) Add("Location", company.Location is null ? null :
            spec.Locations.Any(x => company.Location.Contains(x, StringComparison.OrdinalIgnoreCase)), "location");
        foreach (var name in spec.Technologies)
        {
            var technology = company.Technologies.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                && ValidTechnology(t, now));
            criteria.Add(new("Technology: " + name, technology is null ? "Unknown" : "Match",
                technology is null ? null : 100, technology?.SourceReference, technology?.Name));
        }
        foreach (var title in spec.Titles)
        {
            var person = company.People.FirstOrDefault(p => p.Title?.Contains(title, StringComparison.OrdinalIgnoreCase) == true
                && p.Assertions.Any(a => a.Field.Equals("title", StringComparison.OrdinalIgnoreCase) && Valid(a, now)
                    && a.Value.Equals(p.Title, StringComparison.Ordinal)));
            var assertion = person?.Assertions.First(a => a.Field.Equals("title", StringComparison.OrdinalIgnoreCase) && Valid(a, now)
                && a.Value.Equals(person.Title, StringComparison.Ordinal));
            criteria.Add(new("Decision maker: " + title, person is null ? "Unknown" : "Match", person is null ? null : 100,
                assertion?.SourceReference, assertion?.Value));
        }
        // An unknown requirement can be assessed semantically, but only with an exact quote
        // from an assertion actually supplied to this evaluation, with a valid source and age.
        foreach (var text in spec.Keywords.Concat(spec.Signals).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var suggestion = proposed?.SingleOrDefault(x => x.Criterion == text);
            var source = suggestion is null ? null : company.Assertions.FirstOrDefault(x => Valid(x, now)
                && x.SourceReference == suggestion.SourceReference && !string.IsNullOrWhiteSpace(suggestion.Quote)
                && x.Value.Contains(suggestion.Quote, StringComparison.Ordinal));
            if (source is not null && suggestion!.Status is "Match" or "Mismatch"
                && suggestion.Score is >= 0 and <= 100)
                criteria.Add(suggestion);
            else criteria.Add(new(text, "Unknown", null));
        }
        if (spec.RequireEmail)
        {
            var person = company.People.FirstOrDefault(x => ProspectEmailStatus.IsVerified(x.EmailStatus)
                && x.Email is not null && x.Assertions.Any(a => a.Field.Equals("Email", StringComparison.OrdinalIgnoreCase) && a.Value == x.Email && Valid(a, now)));
            criteria.Add(new("Verified business email", person is null ? "Unknown" : "Match",
                person is null ? null : 100, person?.Assertions.FirstOrDefault(a => a.Field.Equals("Email", StringComparison.OrdinalIgnoreCase) && a.Value == person.Email && Valid(a, now))?.SourceReference, person?.Email));
        }
        if (spec.ExcludeExistingCustomers) criteria.Add(new("Not an existing customer", "Unknown", null));
        if (spec.SimilarToDomain is not null) criteria.Add(new("Similarity to " + spec.SimilarToDomain,
            similarity?.Score is null ? "Unknown" : similarity.Score >= spec.MinimumScore ? "Match" : "Mismatch", similarity?.Score,
            similarity?.SourceReferences.FirstOrDefault(), null));
        var known = criteria.Where(x => x.Score.HasValue).ToArray();
        int? score = known.Length == 0 ? null : (int)Math.Round(known.Average(x => x.Score!.Value));
        // A requested lookalike is a required gate: unrelated known criteria cannot
        // hide an unknown comparison or compensate for a low resemblance score.
        if (spec.SimilarToDomain is not null)
            score = similarity?.Score is { } resemblance && score is { } qualification ? Math.Min(resemblance, qualification) : null;
        var unknown = criteria.Where(x => x.Score is null).Select(x => x.Criterion).ToArray();
        return new(score, model is null ? "Evidence rules" : "Evidence rules + AI assessment",
            $"{known.Length} of {criteria.Count} criteria have supporting observations. Score covers observed criteria; {unknown.Length} remain unknown.",
            criteria.ToArray(), unknown, criteria.Where(x => x.SourceReference is not null).Select(x => x.SourceReference!)
                .Concat(similarity?.SourceReferences ?? []).Distinct().ToArray(),
            model, PromptVersion, CriteriaVersion(spec), now, EvaluationEvidenceVersion(company, now, similarity?.InputVersion ?? similarity?.BaselineVersion), similarity);
    }

    private static bool Valid(ProspectAssertion assertion, DateTimeOffset now) =>
        !string.IsNullOrWhiteSpace(assertion.Value) && assertion.Value.Length <= 10000
        && assertion.RetrievedAt <= now && assertion.RetrievedAt >= now.AddDays(-90)
        && (assertion.ObservedAt is null || assertion.ObservedAt <= now && assertion.ObservedAt >= now.AddDays(-90))
        && (assertion.ExpiresAt is null || assertion.ExpiresAt > now)
        && Uri.TryCreate(assertion.SourceReference, UriKind.Absolute, out var uri)
        && uri.Scheme is "https" or "http";
    private static bool ValidTechnology(ProspectTechnology technology, DateTimeOffset now) =>
        !string.IsNullOrWhiteSpace(technology.Name) && technology.RetrievedAt <= now && technology.RetrievedAt >= now.AddDays(-90)
        && (technology.ObservedAt is null || technology.ObservedAt <= now && technology.ObservedAt >= now.AddDays(-90))
        && Uri.TryCreate(technology.SourceReference, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http";
}

public static class ProspectEmailStatus
{
    public static bool IsVerified(string? value) => value?.ToLowerInvariant() is "valid" or "verified" or "deliverable";
}
