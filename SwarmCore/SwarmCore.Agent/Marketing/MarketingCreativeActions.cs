namespace SwarmCore.Agent.Marketing;

public sealed record MarketingCreativeReference(Guid CampaignId, int Revision, Guid CreativeId, string CreativeFingerprint);
public enum MarketingCreativeActionKind { EmailReview, XComposer, SocialVideoReview, DownloadText, DownloadMedia, DownloadWebpage }
/// <summary>Presentation projection only. Hosts still check current source, active creative intent and action authority.</summary>
public sealed record MarketingCreativeAction(MarketingCreativeReference Reference, MarketingCreativeActionKind Kind,
    string Label, string Purpose, string? RelativeReviewPath = null, string? ExternalComposerUrl = null,
    bool RequiresManualPublication = false);

public static class MarketingCreativeActions
{
    public static MarketingCreativeAction For(MarketingCampaignSubmission submission, int revision, Guid creativeId)
    {
        if (revision < 1 || submission.CampaignId == Guid.Empty || creativeId == Guid.Empty)
            throw new ArgumentException("Choose an exact saved creative revision.");
        var creative = submission.Creatives.SingleOrDefault(item => item.Id == creativeId)
            ?? throw new ArgumentException("This creative is not in the saved batch.");
        var reference = new MarketingCreativeReference(submission.CampaignId, revision, creativeId,
            MarketingCampaignPolicy.CreativeFingerprint(submission, creativeId));
        if (creative.Channel == "Email" && creative.Format == "Email")
            return new(reference, MarketingCreativeActionKind.EmailReview, "Go", "Review and send email",
                $"/business/campaign-email/{submission.CampaignId:D}/{creativeId:D}?revision={revision}");
        if (creative.Channel == "X")
        {
            MarketingXDraftPolicy.Validate(creative.Caption);
            // X's public composer receives exactly the saved post. It does not upload an image or attest to publication.
            return new(reference, MarketingCreativeActionKind.XComposer, "Go", "Open in X",
                ExternalComposerUrl: "https://x.com/intent/tweet?text=" + Uri.EscapeDataString(creative.Caption),
                RequiresManualPublication: true);
        }
        if (creative.Channel is "Instagram" or "TikTok" && creative.Format == "Video")
            return new(reference, MarketingCreativeActionKind.SocialVideoReview, "Go", "Review publishing",
                $"/business/social-publish/{submission.CampaignId:N}?revision={revision}&creativeId={creativeId:D}");
        if (creative.Format == "Blog" && submission.Assets.Any(x => x.CreativeId == creativeId && x.ArtworkKind == MarketingFinishedArtworkPolicy.Kind))
            return new(reference, MarketingCreativeActionKind.DownloadWebpage, "Go", "Download webpage");
        return creative.Format is "Email" or "Blog" or "Post"
            ? new(reference, MarketingCreativeActionKind.DownloadText, "Go", "Download copy")
            : new(reference, MarketingCreativeActionKind.DownloadMedia, "Go", "Download creative");
    }
}
