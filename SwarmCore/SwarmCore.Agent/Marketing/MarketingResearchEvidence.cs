using System.Text.Json;
using SwarmCore.Agent.Prospecting;

namespace SwarmCore.Agent.Marketing;

public sealed record MarketingResearchCandidateEvidence(Guid ProspectId, string Domain, string SourceUrl, ProspectCompany Company);

/// <summary>Read-only adaptation of the existing prospecting.results protocol, bound to an exact research receipt.</summary>
public static class MarketingResearchEvidence
{
    public const string Tool = "prospecting.results";
    private sealed record Candidate(int TenantId, Guid CampaignId, Guid ProspectId);
    private sealed record Prospect(Guid Id, string Domain);
    private sealed record Row(Candidate Candidate, Prospect Prospect, ProspectCompany Company);
    private sealed record Response(bool Ok, Row[]? Value);

    public static MarketingResearchCandidateEvidence[] Read(string json, MarketingResearchReceipt expected)
    {
        MarketingResearchPolicy.ValidateReceipt(expected.Request, expected);
        if (json.Length > 512_000) throw new InvalidOperationException("The saved research evidence exceeds the bounded response.");
        using (var document = JsonDocument.Parse(json))
        {
            var root = document.RootElement;
            if (root.TryGetProperty("operationId", out _))
            {
                if (!root.TryGetProperty("tool", out var tool) || tool.GetString() != Tool
                    || !root.TryGetProperty("state", out var state) || state.GetString() != "Completed"
                    || !root.TryGetProperty("wasDispatched", out var dispatched) || dispatched.ValueKind != JsonValueKind.True
                    || !root.TryGetProperty("isError", out var error) || error.ValueKind != JsonValueKind.False
                    || !root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException("CRM has not completed this read-only candidate evidence request.");
                json = result.GetString()!;
            }
        }
        var response = JsonSerializer.Deserialize<Response>(json, MarketingCoordinationPolicy.Json);
        if (response is not { Ok: true, Value: { } rows } || rows.Length != expected.Matches.Length
            || rows.Any(r => r is null || r.Candidate is null || r.Prospect is null || r.Company is null)
            || rows.Select(r => r.Candidate.ProspectId).Distinct().Count() != rows.Length)
            throw new InvalidOperationException("CRM did not return the complete saved candidate evidence for this research.");
        foreach (var row in rows)
        {
            var match = expected.Matches.SingleOrDefault(m => m.ProspectId == row.Candidate.ProspectId);
            if (match is null || row.Candidate.TenantId != expected.Request.Binding.TenantId
                || row.Candidate.CampaignId != expected.Request.ResearchId || row.Prospect.Id != match.ProspectId
                || row.Prospect.Domain != match.Domain || row.Company.Domain != match.Domain
                || row.Company.Website != match.SourceUrl)
                throw new UnauthorizedAccessException("The candidate evidence does not belong to this goal's saved research.");
        }
        return rows.Select(r => new MarketingResearchCandidateEvidence(r.Candidate.ProspectId,
            r.Company.Domain!, r.Company.Website!, r.Company)).ToArray();
    }
}
