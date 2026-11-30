namespace SwarmCore.Agent.Marketing;

/// <summary>Host-observed import of an external finished file. This does not identify its generator or confer publication rights.</summary>
public sealed record MarketingArtworkSource(Guid CreativeId, Guid AssetId, string Kind, string SourceSha256,
    string Sha256, int Width, int Height, DateTimeOffset ImportedAt, string ContextHash);

public static class MarketingFinishedArtworkPolicy
{
    public const string Format = "FinishedImage";
    public const string Kind = "ExternalArtwork";
    public const string Capability = "finished-artwork.v1";
    public const string SubmitTool = "crm.marketing_drafts_submit_v4";
    public static bool HasMarkers(MarketingCampaignSubmission submission) => submission.ArtworkSources is not null
        || submission.Creatives?.Any(x => x?.Format == Format) == true
        || submission.Assets?.Any(x => x?.ArtworkKind is not null) == true;
    public static bool Dimensions(int width, int height) => width is >= 320 and <= 4096 && height is >= 320 and <= 4096
        && (long)width * height <= 16_777_216 && width * 2 >= height && width <= height * 2;
    public static void ValidateManifest(MarketingCampaignSubmission submission, MarketingCrmContext context)
    {
        var finished = submission.Creatives.Where(x => x.Format == Format
            || x.Format is "Email" or "Blog" && submission.Assets.Any(asset => asset.CreativeId == x.Id && asset.ArtworkKind is not null)).ToArray();
        if (finished.Length == 0)
        {
            if (submission.ArtworkSources is not null || submission.Assets.Any(x => x.ArtworkKind is not null))
                throw new ArgumentException("External artwork must belong to a finished X image, email or webpage.");
            return;
        }
        if (submission.ArtworkSources is not { Length: > 0 and <= 12 } sources || sources.Length != finished.Length
            || sources.Any(x => x is null) || sources.Select(x => x.AssetId).Distinct().Count() != sources.Length
            || sources.Select(x => x.CreativeId).Distinct().Count() != sources.Length)
            throw new ArgumentException("Keep one exact external-artwork import receipt for every imported image.");
        foreach (var source in sources)
        {
            var creative = finished.SingleOrDefault(x => x.Id == source.CreativeId);
            var asset = submission.Assets.SingleOrDefault(x => x.Id == source.AssetId && x.CreativeId == source.CreativeId);
            if (creative is null || creative.Format == Format && creative.Channel != "X" || asset is null || source.Kind != Kind || asset.ArtworkKind != Kind
                || source.ContextHash != context.ContextHash || source.ContextHash != submission.Binding.ContextHash
                || source.SourceSha256 != source.Sha256 || source.Sha256 != asset.Sha256 || source.Sha256.Length != 64
                || !source.Sha256.All(Uri.IsHexDigit) || source.Width != asset.Width || source.Height != asset.Height
                || !Dimensions(source.Width, source.Height) || source.ImportedAt == default)
                throw new ArgumentException("The external artwork differs from its original file, creative or current business source.");
        }
    }
}
