using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SwarmCore.Agent.Prospecting;

public sealed record ProspectSimilarityOptions
{
    public int IndustryWeight { get; init; } = 35;
    public int EmployeeWeight { get; init; } = 25;
    public int RevenueWeight { get; init; } = 15;
    public int TechnologyWeight { get; init; } = 25;
    public int MinimumCoveragePercent { get; init; } = 50;
    public int MaximumEvidenceAgeDays { get; init; } = 90;
    public void Validate()
    {
        var weights = new[] { IndustryWeight, EmployeeWeight, RevenueWeight, TechnologyWeight };
        if (weights.Any(x => x is < 0 or > 1000) || weights.Sum() == 0 || MinimumCoveragePercent is < 0 or > 100
            || MaximumEvidenceAgeDays is < 1 or > 3650) throw new ArgumentException("Invalid lookalike weights, evidence age or coverage requirement.");
    }
}

public sealed record ProspectSimilarityBaseline(string Domain, ProspectCompany? Company, string SourceReference,
    string Version, string? MissingReason = null);
public sealed record ProspectSimilarityAspect(string Dimension, int Weight, int? Score, string Status,
    string? CandidateValue, string? SeedValue, string[] SourceReferences);
public sealed record ProspectSimilarityResult(string SeedDomain, string BaselineVersion, int? Score,
    int CoveragePercent, string Explanation, ProspectSimilarityAspect[] Aspects, string[] Unknowns,
    string[] SourceReferences, string PolicyVersion = ProspectSimilarityPolicy.Version, string? InputVersion = null);

/// <summary>Deterministic, evidence-weighted resemblance. Similarity is not buying intent.
/// Unknown dimensions contribute no score and never silently become a mismatch.</summary>
public static class ProspectSimilarityPolicy
{
    public const string Version = "prospect-similarity.v1";
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool CurrentAssertion(ProspectAssertion a, ProspectSimilarityOptions options, DateTimeOffset now) =>
        a.RetrievedAt <= now && a.RetrievedAt >= now.AddDays(-options.MaximumEvidenceAgeDays)
        && (a.ObservedAt is null || a.ObservedAt <= now && a.ObservedAt >= now.AddDays(-options.MaximumEvidenceAgeDays))
        && (a.ExpiresAt is null || a.ExpiresAt > now)
        && Uri.TryCreate(a.SourceReference, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
    private static bool CurrentTechnology(ProspectTechnology t, ProspectSimilarityOptions options, DateTimeOffset now) =>
        !string.IsNullOrWhiteSpace(t.Name) && t.RetrievedAt <= now && t.RetrievedAt >= now.AddDays(-options.MaximumEvidenceAgeDays)
        && (t.ObservedAt is null || t.ObservedAt <= now && t.ObservedAt >= now.AddDays(-options.MaximumEvidenceAgeDays))
        && Uri.TryCreate(t.SourceReference, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http";
    /// <summary>Changes only when source identity or effective eligibility changes, never on a
    /// clock bucket. A source crossing age/future/expiry boundaries invalidates replay.</summary>
    public static string InputVersion(ProspectCompany candidate, ProspectSimilarityBaseline baseline, ProspectSimilarityOptions options, DateTimeOffset now)
        => Hash(JsonSerializer.Serialize(new { Policy = Version, Baseline = baseline.Version, options.MaximumEvidenceAgeDays,
            Assertions = candidate.Assertions.Select(a => CurrentAssertion(a, options, now)).ToArray(),
            CandidateTechnologies = candidate.Technologies.Select(t => CurrentTechnology(t, options, now)).ToArray(),
            SeedTechnologies = baseline.Company?.Technologies.Select(t => CurrentTechnology(t, options, now)).ToArray() ?? [] }));
    public static ProspectSimilarityResult Evaluate(ProspectCompany candidate, ProspectSimilarityBaseline baseline,
        ProspectSimilarityOptions options, DateTimeOffset now)
    {
        options.Validate(); var seed = baseline.Company; var aspects = new List<ProspectSimilarityAspect>();
        static string Normal(string value) => string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        ProspectAssertion? Evidence(ProspectCompany? company, string field, string? actual, bool canonical)
        {
            if (company is null || string.IsNullOrWhiteSpace(actual)) return null;
            return company.Assertions.FirstOrDefault(a => a.Field.Equals(field, StringComparison.OrdinalIgnoreCase)
                && Normal(a.Value) == Normal(actual) && !string.IsNullOrWhiteSpace(a.SourceReference)
                && (canonical && a.ProviderId == "crm" && a.SourceReference == baseline.SourceReference
                    || CurrentAssertion(a, options, now)));
        }
        void Add(string dimension, int weight, string? left, string? right, int? score, string field)
        {
            if (weight == 0) return;
            var leftEvidence = Evidence(candidate, field, left, false); var rightEvidence = Evidence(seed, field, right, true);
            if (leftEvidence is null || rightEvidence is null) score = null;
            aspects.Add(new(dimension, weight, score, score is null ? "Unknown" : score >= 70 ? "Similar" : "Different", left, right,
                new[] { leftEvidence?.SourceReference, rightEvidence?.SourceReference }.Where(x => x is not null).Cast<string>().Distinct().ToArray()));
        }
        var candidateIndustry = candidate.Industry; var seedIndustry = seed?.Industry;
        Add("Industry", options.IndustryWeight, candidateIndustry, seedIndustry,
            candidateIndustry is null || seedIndustry is null ? null : Normal(candidateIndustry) == Normal(seedIndustry) ? 100 : 0, "Industry");
        static int? Ratio(decimal? left, decimal? right) => left is > 0 && right is > 0
            ? (int)Math.Round(100m * (Math.Min(left.Value, right.Value) / Math.Max(left.Value, right.Value)), MidpointRounding.AwayFromZero) : null;
        Add("Employees", options.EmployeeWeight, candidate.Employees?.ToString(CultureInfo.InvariantCulture), seed?.Employees?.ToString(CultureInfo.InvariantCulture),
            Ratio(candidate.Employees, seed?.Employees), "Employees");
        Add("Revenue", options.RevenueWeight, candidate.Revenue?.ToString(CultureInfo.InvariantCulture), seed?.Revenue?.ToString(CultureInfo.InvariantCulture),
            Ratio(candidate.Revenue, seed?.Revenue), "Revenue");
        if (options.TechnologyWeight > 0)
        {
            bool Current(ProspectTechnology t) => CurrentTechnology(t, options, now);
            var left = candidate.Technologies.Where(Current).DistinctBy(t => Normal(t.Name)).ToArray();
            var right = seed?.Technologies.Where(Current).DistinctBy(t => Normal(t.Name)).ToArray() ?? [];
            int? score = left.Length == 0 || right.Length == 0 ? null : (int)Math.Round(100d
                * left.Select(t => Normal(t.Name)).Intersect(right.Select(t => Normal(t.Name))).Count()
                / left.Select(t => Normal(t.Name)).Union(right.Select(t => Normal(t.Name))).Count(), MidpointRounding.AwayFromZero);
            aspects.Add(new("Technologies", options.TechnologyWeight, score, score is null ? "Unknown" : score >= 70 ? "Similar" : "Different",
                left.Length == 0 ? null : string.Join(", ", left.Select(t => t.Name)), right.Length == 0 ? null : string.Join(", ", right.Select(t => t.Name)),
                left.Concat(right).Select(t => t.SourceReference).Distinct().ToArray()));
        }
        var known = aspects.Where(x => x.Score.HasValue).ToArray();
        var coverage = (int)Math.Round(100d * known.Sum(x => x.Weight) / aspects.Sum(x => x.Weight), MidpointRounding.AwayFromZero);
        int? overall = known.Length == 0 || coverage < options.MinimumCoveragePercent ? null
            : (int)Math.Round(known.Sum(x => (double)x.Score!.Value * x.Weight) / known.Sum(x => x.Weight), MidpointRounding.AwayFromZero);
        var unknown = aspects.Where(x => x.Score is null).Select(x => x.Dimension).ToArray();
        var explanation = baseline.MissingReason ?? $"Compared with {baseline.Domain}: {coverage}% weighted evidence coverage. "
            + (overall is null ? $"At least {options.MinimumCoveragePercent}% coverage is required for a score." : $"Similarity score covers observed dimensions; {unknown.Length} remain unknown.");
        return new(baseline.Domain, baseline.Version, overall, coverage, explanation, aspects.ToArray(), unknown,
            aspects.SelectMany(x => x.SourceReferences).Distinct().ToArray(), InputVersion: InputVersion(candidate, baseline, options, now));
    }
}
