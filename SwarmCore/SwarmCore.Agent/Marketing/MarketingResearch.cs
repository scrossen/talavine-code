using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwarmCore.Agent.Prospecting;

namespace SwarmCore.Agent.Marketing;

public sealed class MarketingResearchUnavailableException(string message) : InvalidOperationException(message);

public sealed record MarketingResearchRequest(Guid ResearchId, Guid GoalId, Guid CampaignId,
    Guid WorkerRunId, MarketingGoalBinding Binding, ProspectSearchSpec Criteria)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int RecoveryAttempt { get; init; }
}
public sealed record MarketingResearchExecution(Guid Id, string ProviderId, string Operation, string Status,
    DateTimeOffset StartedAt, DateTimeOffset? CompletedAt, string? ErrorCategory);
public sealed record MarketingResearchMatch(Guid ProspectId, string Domain, string SourceUrl, string Status,
    long? ContactId, long? TaskId, Guid? CaseId = null, bool HasPublishedRoute = false, string HandoffStatus = "NeedsContactRoute");
public sealed record MarketingResearchReceipt(MarketingResearchRequest Request, string RequestHash,
    int CampaignRevision, string Status, DateTimeOffset AcceptedAt, DateTimeOffset? CompletedAt,
    MarketingResearchExecution[] Executions, MarketingResearchMatch[] Matches, ProspectDiscoveryCoverage? Coverage)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public MarketingResearchMatch[]? CurrentMatches { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }
}

/// <summary>Fresh bounded public research, backed by the existing CRM prospecting execution journal.</summary>
public static class MarketingResearchPolicy
{
    public const string StartTool = "crm.marketing_research_start";
    public const string ReadTool = "crm.marketing_research_read";
    public const string Capability = "research-receipts.v1";
    public const string RecoveryCapability = "research-recovery.v1";
    public const int MaximumRecoveryAttempts = 6;
    public const int MaximumReceiptBytes = 32768;
    public const int MaximumHistoryBytes = 262144;
    public static Guid ResearchId(Guid goalId, Guid campaignId, Guid workerRunId, int recoveryAttempt = 0)
        => new(SHA256.HashData(Encoding.UTF8.GetBytes($"marketing-research.v1:{goalId:N}:{campaignId:N}:{workerRunId:N}"
            + (recoveryAttempt == 0 ? "" : $":recovery:{recoveryAttempt}")))[..16]);

    public static bool CanRecover(MarketingResearchReceipt receipt)
        => receipt.Status is "NeedsReview" or "Failed" && receipt.Matches.Length == 0
            && receipt.Executions.Length > 0 && receipt.Executions.All(item => item.CompletedAt is not null
                && (item.Status is "Completed" or "NoData" or "Failed" || IsFinishedPublicReadFailure(item)))
            && receipt.Request.RecoveryAttempt < MaximumRecoveryAttempts;

    // Historical workers called every provider outage "Uncertain". This exact public
    // discovery operation only reads websites; Unavailable is raised before returning
    // a page to the host's transactional save. An ended read may have a DIFFERENT query
    // successor, while interruption, pending work and all other uncertain actions stay held.
    private static bool IsFinishedPublicReadFailure(MarketingResearchExecution item)
        => item.ProviderId == "public-web" && item.Operation == "Discover"
            && item.Status == "Uncertain" && item.ErrorCategory == "Unavailable";

    public static MarketingResearchRequest Recovery(MarketingResearchReceipt prior, ProspectSearchSpec criteria)
    {
        ValidateReceipt(prior.Request, prior);
        if (!CanRecover(prior) || criteria.Query.Trim().Equals(prior.Request.Criteria.Query.Trim(), StringComparison.OrdinalIgnoreCase)
            || criteria.Limit > prior.Request.Criteria.Limit
            || prior.Request.Criteria.ExcludedDomains.Except(criteria.ExcludedDomains, StringComparer.OrdinalIgnoreCase).Any())
            throw new InvalidOperationException("The earlier search must be finished with no saved prospects before a bounded recovery search can start.");
        var attempt = prior.Request.RecoveryAttempt + 1;
        var next = prior.Request with { RecoveryAttempt = attempt, Criteria = criteria,
            ResearchId = ResearchId(prior.Request.GoalId, prior.Request.CampaignId, prior.Request.WorkerRunId, attempt) };
        ValidateRequest(next);
        return next;
    }
    public static string RequestHash(MarketingResearchRequest request)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, MarketingCoordinationPolicy.Json)));
    public static string ReceiptHash(MarketingResearchReceipt receipt)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(receipt with { CurrentMatches = null }, MarketingCoordinationPolicy.Json)));
    public static void ValidateRequest(MarketingResearchRequest request)
    {
        if (request is null || request.Binding is null || request.Criteria is null || request.GoalId == Guid.Empty
            || request.CampaignId == Guid.Empty || request.WorkerRunId == Guid.Empty
            || request.RecoveryAttempt is < 0 or > MaximumRecoveryAttempts
            || request.ResearchId != ResearchId(request.GoalId, request.CampaignId, request.WorkerRunId, request.RecoveryAttempt))
            throw new ArgumentException("Research must belong to this exact marketing worker.");
        request.Criteria.Validate(); var spec = request.Criteria;
        if (string.IsNullOrWhiteSpace(spec.Query) || spec.Query.Length > 1000 || spec.Query.Any(char.IsControl)
            || spec.Limit is < 1 or > 5 || spec.Keywords.Length > 8 || spec.ExcludedDomains.Length > 8
            || spec.Keywords.Any(value => value.Length > 100)
            || spec.Industries.Length != 0 || spec.ExcludedIndustries.Length != 0 || spec.Locations.Length != 0
            || spec.Technologies.Length != 0 || spec.Titles.Length != 0 || spec.Signals.Length != 0
            || spec.MinEmployees is not null || spec.MaxEmployees is not null || spec.MinRevenue is not null
            || spec.MaxRevenue is not null || spec.MinimumScore != 0 || spec.RequireEmail || spec.SimilarToDomain is not null)
            throw new ArgumentException("Use a bounded public search query, up to eight keywords/excluded domains and at most five results. Other filters need separate evidence.");
    }
    public static void ValidateReceipt(MarketingResearchRequest expected, MarketingResearchReceipt receipt)
    {
        ValidateRequest(expected);
        if (receipt is null || receipt.Request is null || RequestHash(receipt.Request) != RequestHash(expected)
            || receipt.RequestHash != RequestHash(expected) || receipt.CampaignRevision < 1
            || receipt.AcceptedAt == default || receipt.AcceptedAt > DateTimeOffset.UtcNow.AddMinutes(1)
            || receipt.Executions is null || receipt.Matches is null
            || receipt.Executions.Length > 8 || receipt.Executions.Any(item => item is null) || receipt.Matches.Length > expected.Criteria.Limit
            || receipt.Error?.Length > 500
            || receipt.Coverage?.Attempts is { } attempts && (attempts.Length > 10
                || attempts.Any(attempt => attempt is null || attempt.Url.Length > 2048
                    || !LeadResearchUrlPolicy.TryGetBusinessUri(attempt.Url, out _)
                    || string.IsNullOrWhiteSpace(attempt.Outcome) || attempt.Outcome.Length > 160))
            || receipt.Matches.Any(match => match is null || match.ProspectId == Guid.Empty
                || string.IsNullOrWhiteSpace(match.Domain) || match.Domain.Length > 253
                || !LeadResearchUrlPolicy.TryGetBusinessUri(match.SourceUrl, out _)
                || match.HandoffStatus is not ("NeedsContactRoute" or "ReadyForReview" or "HandedOff"))
            || receipt.Matches.Select(match => match.ProspectId).Distinct().Count() != receipt.Matches.Length
            || JsonSerializer.SerializeToUtf8Bytes(receipt, MarketingCoordinationPolicy.Json).Length > MaximumReceiptBytes)
            throw new InvalidOperationException("CRM research readback does not match this exact bounded worker request.");
        if (receipt.CurrentMatches is { } current && (current.Length != receipt.Matches.Length
            || current.Any(match => match is null || !receipt.Matches.Any(saved => saved.ProspectId == match.ProspectId
                && saved.Domain == match.Domain && saved.SourceUrl == match.SourceUrl)
                || match.HandoffStatus is not ("NeedsContactRoute" or "ReadyForReview" or "HandedOff"))
            || current.Select(match => match.ProspectId).Distinct().Count() != current.Length))
            throw new InvalidOperationException("Current handoff status does not belong to the saved research prospects.");
    }
    public static void RequireCompleted(MarketingResearchRequest expected, MarketingResearchReceipt receipt)
    {
        ValidateReceipt(expected, receipt);
        var coverage = receipt.Coverage;
        if (receipt.Status is not ("Completed" or "CompletedWithIssues") || receipt.CompletedAt is null
            || receipt.CompletedAt < receipt.AcceptedAt || receipt.CompletedAt > DateTimeOffset.UtcNow.AddMinutes(1) || receipt.Executions.Length == 0
            || receipt.Executions.Select(item => item.Id).Distinct().Count() != receipt.Executions.Length
            || receipt.Executions.Any(item => item is null || item.Id == Guid.Empty || item.ProviderId != "public-web"
                || item.Operation != "Discover" || item.Status is not ("Completed" or "NoData")
                || item.ErrorCategory is not null || item.StartedAt < receipt.AcceptedAt
                || item.CompletedAt is null || item.CompletedAt < item.StartedAt || item.CompletedAt > receipt.CompletedAt)
            || coverage is null || coverage.SearchHits < 0 || coverage.SearchHits > expected.Criteria.Limit
            || coverage.PagesRead < 0 || coverage.ReadFailures < 0 || coverage.NoFit < 0
            || coverage.ContactPagesRead < 0 || coverage.ContactReadFailures < 0
            || coverage.PagesRead + coverage.ReadFailures + coverage.ContactPagesRead + coverage.ContactReadFailures > expected.Criteria.Limit
            || coverage.PagesRead + coverage.ReadFailures > coverage.SearchHits || coverage.NoFit > coverage.PagesRead
            || receipt.Matches.Length + coverage.NoFit > coverage.PagesRead
            || (receipt.Status == "CompletedWithIssues") != (coverage.ReadFailures + coverage.ContactReadFailures > 0)
            || receipt.Matches.Length == 0 && coverage.SearchHits != 0
                && (coverage.PagesRead != coverage.SearchHits || coverage.NoFit != coverage.PagesRead)
            || receipt.Matches.Length == 0 && (coverage.ReadFailures != 0 || receipt.Status != "Completed"))
            throw new InvalidOperationException("Fresh public research is not complete. Provider failures, cached results and earlier work cannot prove a zero-result search.");
    }
}
