using System.Text.Json.Serialization;

namespace SwarmCore.Agent.Marketing;

/// <summary>Explicit creative-only revision of this exact saved campaign. It grants no research, contact write or send.</summary>
public sealed record MarketingCreativeRevisionLink(int ParentRevision, Guid ParentRunId, string ParentPayloadHash,
    Guid? SourceResearchId, string? SourceResearchReceiptHash, Guid[] CreativeIds);

/// <summary>The worker selects only an existing saved image identity; never a URL, file path or invented bytes.</summary>
public sealed record MarketingCreativeRevisionPiece(MarketingCreativeDefinition Creative, Guid? SourceAssetId = null);

public static class MarketingCreativeRevisionPolicy
{
    public const string Capability = "creative-revisions.v1";
    public const string OwnerEditCapability = "creative-owner-edits.v1";
    public const string OwnerEditRoute = "owner-edit";
    public const string SubmitTool = "crm.marketing_drafts_submit_v5";
    public const int MaximumDirections = 4000;

    public static bool IsOwnerEdit(MarketingCampaignSubmission submission)
        => submission.Revises is { CreativeIds.Length: 1 }
            && submission.Compute is { RouteKind: OwnerEditRoute, Provider: "Goals", Model: "Manual edit" }
            && submission.Compute.ExecutionId == OwnerEditRoute + ":" + submission.RunId.ToString("N");

    public static void ValidateLink(MarketingCreativeRevisionLink link, int expectedRevision, Guid newRunId)
    {
        static bool Sha(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
        if (link is null || link.ParentRevision < 1 || link.ParentRevision != expectedRevision
            || link.ParentRunId == Guid.Empty || newRunId == Guid.Empty || link.ParentRunId == newRunId
            || !Sha(link.ParentPayloadHash) || link.CreativeIds is not { Length: > 0 and <= 12 }
            || link.CreativeIds.Any(id => id == Guid.Empty) || link.CreativeIds.Distinct().Count() != link.CreativeIds.Length
            || (link.SourceResearchId is null) != (link.SourceResearchReceiptHash is null)
            || link.SourceResearchId == Guid.Empty || link.SourceResearchReceiptHash is not null && !Sha(link.SourceResearchReceiptHash))
            throw new ArgumentException("Choose the exact saved campaign revision, creative pieces and original research proof.");
    }

    public static void ValidateDirections(string directions)
    {
        if (string.IsNullOrWhiteSpace(directions) || directions.Length > MaximumDirections
            || directions.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            throw new ArgumentException("Describe the changes in 4,000 characters or fewer.");
    }
}
