namespace SwarmCore.Agent.Marketing;

public sealed record MarketingCampaignBuyer(Guid ProspectId, string Domain, string SourceUrl, string Status,
    string[] PublishedEmails, long? ContactId, long? TaskId, Guid? CaseId, bool CanSave, string Detail)
{
    public string? SavedEmail { get; init; }
}
public sealed record MarketingCampaignBuyers(Guid ResearchId, Guid CampaignId, int Revision, MarketingCampaignBuyer[] Items,
    string Status = "Completed", string? Detail = null);
public sealed record MarketingCampaignBuyerSaveResult(bool Ok, long? ContactId = null, long? TaskId = null,
    Guid? CaseId = null, bool Replay = false, string? Error = null);
public static class MarketingCampaignBuyerPolicy
{
    public const string ReadTool = "crm.marketing_buyers_read";
    public const string SaveTool = "crm.marketing_buyer_save";
}
