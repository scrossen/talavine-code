using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SwarmCore.Agent.Marketing;

public sealed record MarketingSource(string Id, string Label, string Reference, string? Quote = null);
/// <summary>A current, host-authorized read of CRM authority, never a second editable brand record.</summary>
public sealed record MarketingCrmContext(int TenantId, string ActorId, int BriefRevision, string ContextHash,
    string Name, string Offer, string Audience, string[] AllowedClaims, string Culture, string TimeZoneId,
    MarketingSource[] Sources, string[] Campaigns, DateTimeOffset RetrievedAt,
    Guid? ExistingPlanId = null, int? ExistingPlanRevision = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BusinessWebsite { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? ResearchLimit { get; init; }
    /// <summary>Authenticated server catalog's browser workspace origin. Not an MCP endpoint or part of the legacy business hash.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkspaceOrigin { get; init; }
}
public sealed record MarketingGoalBinding(string ConnectionName, int TenantId, string ActorId,
    string ContextHash, int BriefRevision, DateOnly StartsOn, string? Campaign = null, string? ConnectionEndpoint = null);
/// <summary>Planning date and review are coordination metadata. Neither schedules nor dispatches an external action.</summary>
public sealed record MarketingCalendarItem(Guid Id, DateOnly PlannedDate, string Channel, string Title,
    string Body, string[] SourceIds, string ContextHash, bool Reviewed = false, bool OwnerEdited = false);
public sealed record MarketingCalendarProposal(string ContextHash, string Model, string PromptVersion,
    DateTimeOffset CreatedAt, MarketingCalendarItem[] Items);
public sealed record MarketingDraftingReceipt(string Model, string PromptVersion, DateTimeOffset CreatedAt, string ContextHash);
public sealed record MarketingCalendarRequest(string ExpectedContextHash, DateOnly StartsOn,
    string Objective, string[] Channels, string? Campaign = null);
public sealed record MarketingCalendarResponse(bool Ok, MarketingCalendarProposal? Proposal = null, string? Error = null);
public sealed record MarketingOutcomeReceipt(int TenantId, string ActorId, string? Campaign,
    DateTimeOffset RetrievedAt, int Cases, int Qualified, int ConfirmedSales, int ValueConfirmed,
    int SupportOpen, int Retained, IReadOnlyDictionary<string, decimal> AcceptedValueByCurrency,
    string[] Recommendations, string EvidenceReference);

public static class MarketingCoordinationPolicy
{
    public const string ContextTool = "crm.marketing_context";
    public const string CalendarTool = "crm.marketing_calendar_propose";
    public const string OutcomesTool = "crm.marketing_outcomes";
    public const string BindingPrefix = "marketing-binding:v1:";
    public const string ItemPrefix = "marketing-draft:v1:";
    public const string ReceiptPrefix = "marketing-receipt:v1:";
    public const string PromptVersion = "marketing-calendar.v1";
    public static readonly string[] Channels = ["Email", "Social", "Blog", "Ad draft"];
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Hash(object value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, Json))));
    public static void RequireScope(MarketingGoalBinding binding, MarketingCrmContext context, bool currentSource = true)
    {
        if (binding.TenantId <= 0 || binding.TenantId != context.TenantId || binding.ActorId != context.ActorId
            || string.IsNullOrWhiteSpace(binding.ConnectionName) || context.BriefRevision < 1)
            throw new InvalidOperationException("The connected CRM workspace or person changed. Choose the intended connection again.");
        if (currentSource && (binding.ContextHash != context.ContextHash || binding.BriefRevision != context.BriefRevision))
            throw new InvalidOperationException("The CRM offer or source context changed. Review the latest context before planning or reviewing drafts.");
        if (binding.Campaign is not null && !context.Campaigns.Contains(binding.Campaign, StringComparer.Ordinal))
            throw new InvalidOperationException("The linked CRM campaign is no longer available.");
    }
    public static void ValidateRequest(MarketingCalendarRequest request, DateOnly today)
    {
        if (request.ExpectedContextHash?.Length != 64 || string.IsNullOrWhiteSpace(request.Objective) || request.Objective.Length > 4000
            || request.StartsOn < today.AddDays(-1) || request.StartsOn > today.AddDays(366)
            || request.Channels is not { Length: > 0 and <= 4 } || request.Channels.Distinct().Count() != request.Channels.Length
            || request.Channels.Any(x => !Channels.Contains(x, StringComparer.Ordinal)) || request.Campaign?.Length > 200)
            throw new ArgumentException("Choose a bounded objective, current source context, start date and supported channels.");
    }
    public static void ValidateItem(MarketingCalendarItem item, MarketingGoalBinding binding, IReadOnlyCollection<string> sourceIds)
    {
        if (item.Id == Guid.Empty || item.ContextHash != binding.ContextHash
            || item.PlannedDate < binding.StartsOn || item.PlannedDate >= binding.StartsOn.AddDays(30)
            || !Channels.Contains(item.Channel, StringComparer.Ordinal) || string.IsNullOrWhiteSpace(item.Title)
            || item.Title.Length > 200 || string.IsNullOrWhiteSpace(item.Body) || item.Body.Length > 3500
            || item.SourceIds is not { Length: > 0 and <= 12 } || item.SourceIds.Any(x => !sourceIds.Contains(x))
            || item.SourceIds.Distinct().Count() != item.SourceIds.Length)
            throw new ArgumentException("Each draft needs a date in this 30-day plan, a supported channel and current CRM source references.");
    }
    public static string Encode<T>(string prefix, T value)
    {
        var text = prefix + JsonSerializer.Serialize(value, Json);
        if (text.Length > 8000) throw new ArgumentException("This marketing resource exceeds the goal's bounded resource size.");
        return text;
    }
    public static T? Decode<T>(string prefix, string value)
    {
        if (!value.StartsWith(prefix, StringComparison.Ordinal)) return default;
        try { return JsonSerializer.Deserialize<T>(value[prefix.Length..], Json); }
        catch (JsonException) { throw new InvalidOperationException("A saved marketing reference could not be read. Preserve it and inspect the goal's resources."); }
    }
    public static string[] Recommendations(int cases, int qualified, int sales, int value, int support)
    {
        var result = new List<string>();
        if (cases == 0) return ["No CRM cases are linked to this reporting scope yet. Link an actual campaign before judging its results."];
        if (qualified == 0) result.Add("Review the linked cases against your qualification criteria before expanding the campaign.");
        if (qualified > 0 && sales == 0) result.Add("Review the next owned step for qualified cases; there is no accepted sale in this scope yet.");
        if (sales > value) result.Add("Check delivery and first-value evidence for accepted sales before increasing acquisition work.");
        if (support > 0) result.Add("Resolve the open customer support cases alongside campaign work.");
        result.Add("These are CRM outcome counts, not a causal attribution or advertising return measurement. Compare matching scopes and dates before changing spend.");
        return result.ToArray();
    }
}
