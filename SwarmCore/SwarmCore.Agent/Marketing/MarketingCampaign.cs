using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwarmCore.Agent.Marketing;

/// <summary>Complete customer-facing copy and a bounded visual composition, not a work proposal.</summary>
public sealed record MarketingCreativeScene(string Headline, string SupportingText, string CallToAction,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? VisualAssetId = null);
/// <summary>Observed public business-site imagery. Provenance does not assert a license or ownership.</summary>
public sealed record MarketingVisualSource(Guid Id, string Website, string PageUrl, string ImageUrl,
    string SourceSha256, string Sha256, int Width, int Height, DateTimeOffset RetrievedAt, string ContextHash);
public sealed record MarketingVisualContent(MarketingVisualSource Source, [property: JsonIgnore] byte[] PngBytes);
public sealed record MarketingCreativeDefinition(Guid Id, string Channel, string Format, DateOnly PlannedDate,
    string Title, string Caption, string[] SourceIds, MarketingCreativeScene[] Scenes, string? DestinationUrl = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Outlet { get; init; }
}

/// <summary>Host-rendered bytes. Never ask the model to invent a file, hash, or delivery receipt.</summary>
public sealed record MarketingCreativeAsset(Guid CreativeId, Guid Id, string MimeType, int Width, int Height,
    double? DurationSeconds, string Sha256, string Base64)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ArtworkKind { get; init; }
}

/// <summary>Observed execution identity; importing this receipt does not attest to remote provider billing.</summary>
public sealed record MarketingComputeReceipt(string Provider, string Model, string RouteKind,
    string ExecutionId, DateTimeOffset CompletedAt);
public enum MarketingCampaignWriteMode { Replace, AppendBatch }
public sealed record MarketingCampaignSubmission(Guid CampaignId, Guid GoalId, Guid RunId, int ExpectedRevision,
    MarketingGoalBinding Binding, string Name, MarketingCreativeDefinition[] Creatives,
    MarketingCreativeAsset[] Assets, MarketingComputeReceipt Compute)
{
    // Omission preserves the byte-for-byte legacy payload hash. Null retains legacy replacement semantics.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MarketingCampaignWriteMode? WriteMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MarketingVisualSource[]? VisualSources { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MarketingArtworkSource[]? ArtworkSources { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MarketingCreativeRevisionLink? Revises { get; init; }
}
public sealed record MarketingCampaignState(int Revision, MarketingCampaignSubmission Submission,
    DateTimeOffset SavedAt, Guid[] ReviewedIds, bool Paused = false);
public sealed record MarketingCampaignReceipt(Guid CampaignId, Guid RunId, int Revision, string PayloadHash,
    DateTimeOffset SavedAt, bool Replayed = false);
public sealed record MarketingCampaignRevisionSummary(int Revision, Guid RunId, string Name, DateTimeOffset SavedAt,
    int CreativeCount, string PayloadHash, long PayloadBytes, Guid[] CurrentCreativeIds);
public sealed record MarketingCampaignHistory(int ProtocolVersion, string[] WriteModes, MarketingCampaignRevisionSummary[] Revisions)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Capabilities { get; init; }
}

/// <summary>The renderer is deterministic; its host supplies fonts, executable paths and artifact lifetime.</summary>
public interface IMarketingCreativeRenderer
{
    Task<MarketingCreativeAsset[]> RenderAsync(MarketingCreativeDefinition[] creatives, string businessName,
        CancellationToken cancellationToken = default);
}
public interface IMarketingVisualCreativeRenderer : IMarketingCreativeRenderer
{
    Task<MarketingCreativeAsset[]> RenderAsync(MarketingCreativeDefinition[] creatives, string businessName,
        MarketingVisualContent[] visuals, CancellationToken cancellationToken = default);
}
public interface IMarketingWebsiteVisualSource
{
    Task<MarketingVisualContent[]> ReadAsync(string businessWebsite, string contextHash, CancellationToken cancellationToken = default);
}

public static class MarketingCampaignPolicy
{
    public static string CampaignKey(Guid campaignId) => campaignId != Guid.Empty
        ? "marketing:" + campaignId.ToString("N") : throw new ArgumentException("Choose a campaign identity.");
    public const string SubmitTool = "crm.marketing_drafts_submit";
    public const string SubmitHistoryTool = "crm.marketing_drafts_submit_v2";
    public const string SubmitVisualTool = "crm.marketing_drafts_submit_v3";
    public const string VisualCapability = "visual-sources.v1";
    public const string XDraftCapability = "x-drafts.v1";
    public const string ReadTool = "crm.marketing_drafts_read";
    public const string HistoryTool = "crm.marketing_drafts_history";
    public const int MaximumCampaignRevisions = 32;
    public const long MaximumCampaignStoredBytes = 128L * 1024 * 1024;
    public const int MaximumAssetBytes = 8 * 1024 * 1024;
    // Base64 plus metadata must fit the existing 30 MiB authenticated request ceiling.
    public const int MaximumPackageBytes = 20 * 1024 * 1024;
    public static readonly string[] Channels = ["Instagram", "TikTok", "Email", "Blog", "X"];
    public static readonly string[] Formats = ["Image", "Carousel", "Video", "Email", "Blog", "Post", "FinishedImage"];

    public static string PayloadHash(MarketingCampaignSubmission submission) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(submission, MarketingCoordinationPolicy.Json))));

    public static string CreativeFingerprint(MarketingCampaignSubmission submission, Guid creativeId)
    {
        var creative = submission.Creatives.Single(item => item.Id == creativeId);
        var artwork = submission.ArtworkSources?.Where(source => source.CreativeId == creativeId).OrderBy(source => source.AssetId).ToArray();
        if (artwork is { Length: > 0 })
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                Creative = creative,
                Assets = submission.Assets.Where(item => item.CreativeId == creativeId).Select(item => new
                { item.Id, item.MimeType, item.Width, item.Height, item.DurationSeconds, item.Sha256, item.ArtworkKind }).ToArray(),
                ArtworkSources = artwork
            }, MarketingCoordinationPolicy.Json))));
        var usedSources = submission.VisualSources?.Where(source => creative.Scenes.Any(scene => scene.VisualAssetId == source.Id))
            .OrderBy(source => source.Id).ToArray();
        if (usedSources is { Length: > 0 })
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                Creative = creative,
                Assets = submission.Assets.Where(item => item.CreativeId == creativeId).Select(item => new
                { item.Id, item.MimeType, item.Width, item.Height, item.DurationSeconds, item.Sha256 }).ToArray(),
                VisualSources = usedSources
            }, MarketingCoordinationPolicy.Json))));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            Creative = creative,
            Assets = submission.Assets.Where(item => item.CreativeId == creativeId).Select(item => new
            { item.Id, item.MimeType, item.Width, item.Height, item.DurationSeconds, item.Sha256 }).ToArray()
        }, MarketingCoordinationPolicy.Json))));
    }

    public static void Validate(MarketingCampaignSubmission submission, MarketingCrmContext context)
    {
        if (submission?.Revises is { } revision)
        {
            MarketingCreativeRevisionPolicy.ValidateLink(revision, submission.ExpectedRevision, submission.RunId);
            if (submission.WriteMode != MarketingCampaignWriteMode.AppendBatch)
                throw new ArgumentException("A creative revision preserves the other active pieces in its campaign.");
        }
        ArgumentNullException.ThrowIfNull(submission);
        ArgumentNullException.ThrowIfNull(submission.Binding);
        if (submission.WriteMode is { } mode && !Enum.IsDefined(mode)) throw new ArgumentException("Choose append or replace for this campaign write.");
        MarketingCoordinationPolicy.RequireScope(submission.Binding, context);
        if (submission.Binding.ConnectionName.Length > 200 || submission.Binding.ConnectionEndpoint?.Length is not (> 0 and <= 2048)
            || !Uri.TryCreate(submission.Binding.ConnectionEndpoint, UriKind.Absolute, out var endpoint)
            || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0
            || !(endpoint.Scheme == "https" || endpoint.Scheme == "http" && endpoint.IsLoopback))
            throw new ArgumentException("Use the saved CRM HTTPS connection without embedded credentials or query parameters.");
        if (submission.CampaignId == Guid.Empty || submission.GoalId == Guid.Empty || submission.RunId == Guid.Empty
            || submission.ExpectedRevision < 0 || !Text(submission.Name, 1, 160)
            || submission.Creatives is not { Length: > 0 and <= 12 } || submission.Assets is null
            || submission.Creatives.Any(x => x is null) || submission.Assets.Any(x => x is null)
            || submission.Creatives.Select(x => x.Id).Distinct().Count() != submission.Creatives.Length
            || submission.Assets.Length > 60 || submission.Assets.Select(x => x.Id).Distinct().Count() != submission.Assets.Length)
            throw new ArgumentException("Choose a campaign and up to 12 separate finished pieces.");
        if (submission.Revises is { } selected && selected.CreativeIds.Any(id => !submission.Creatives.Any(x => x.Id == id)))
            throw new ArgumentException("Every selected revision piece must remain in the saved campaign batch.");
        var compute = submission.Compute;
        if (compute is null || !Text(compute.Provider, 1, 120) || !Text(compute.Model, 1, 200)
            || !Text(compute.ExecutionId, 1, 200)
            || compute.RouteKind != "subscription-cli" && !MarketingCreativeRevisionPolicy.IsOwnerEdit(submission)
            || compute.CompletedAt == default)
            throw new ArgumentException("Keep the actual subscription execution receipt with the campaign.");
        long bytes = 0;
        foreach (var creative in submission.Creatives)
        {
            ValidateCreative(creative, submission.Binding, context.Sources.Select(x => x.Id).ToArray());
            var assets = submission.Assets.Where(x => x.CreativeId == creative.Id).ToArray();
            var expected = creative.Format is "Image" or "Carousel" ? creative.Scenes.Length
                : creative.Format is "Video" or "FinishedImage" || creative.Format is "Email" or "Blog"
                    && submission.ArtworkSources?.Any(source => source?.CreativeId == creative.Id) == true ? 1 : 0;
            if (assets.Length != expected) throw new ArgumentException("Each visual needs its finished image or video files before saving.");
            foreach (var asset in assets)
            {
                bytes += ValidateAsset(asset, creative);
                if (bytes > MaximumPackageBytes) throw new ArgumentException("This campaign's media is too large. Save a smaller batch.");
            }
        }
        if (submission.Assets.Any(x => !submission.Creatives.Any(c => c.Id == x.CreativeId)))
            throw new ArgumentException("Every media file must belong to a saved creative.");
        MarketingVisualPolicy.ValidateManifest(submission, context);
        MarketingFinishedArtworkPolicy.ValidateManifest(submission, context);
    }

    public static void ValidateCreative(MarketingCreativeDefinition creative, MarketingGoalBinding binding, IReadOnlyCollection<string> sourceIds)
    {
        if (creative is null || creative.Id == Guid.Empty || !Channels.Contains(creative.Channel, StringComparer.Ordinal)
            || !Formats.Contains(creative.Format, StringComparer.Ordinal) || !Text(creative.Title, 1, 200)
            || creative.Outlet is not null && !Text(creative.Outlet, 1, 160)
            || !Text(creative.Caption, 1, creative.Format == "Blog" ? 16000 : 3500)
            || creative.SourceIds is not { Length: > 0 and <= 12 } || creative.SourceIds.Any(x => !sourceIds.Contains(x))
            || creative.SourceIds.Distinct().Count() != creative.SourceIds.Length
            || creative.PlannedDate < binding.StartsOn || creative.PlannedDate >= binding.StartsOn.AddDays(30)
            || creative.Scenes is null)
            throw new ArgumentException("Each piece needs finished copy, its channel, date and current business sources.");
        if (creative.Channel == "Email" && creative.Format != "Email"
            || creative.Channel == "Blog" && creative.Format != "Blog"
            || creative.Channel == "X" && creative.Format is not ("Post" or "Image" or "FinishedImage")
            || creative.Format is "Post" or "FinishedImage" && creative.Channel != "X"
            || creative.Channel is "Instagram" or "TikTok" && creative.Format is not ("Image" or "Carousel" or "Video")
            || creative.Format is "Email" or "Blog" or "Post" or "FinishedImage" && creative.Scenes.Length != 0
            || creative.Format == "Image" && creative.Scenes.Length != 1
            || creative.Format == "Carousel" && creative.Scenes.Length is < 2 or > 6
            || creative.Format == "Video" && creative.Scenes.Length is < 2 or > 6)
            throw new ArgumentException("Choose a finished format that fits the selected channel.");
        if (creative.Channel == "X") MarketingXDraftPolicy.Validate(creative.Caption);
        foreach (var scene in creative.Scenes)
            if (scene is null || !Text(scene.Headline, 1, 90) || !Text(scene.SupportingText, 0, 200)
                || !Text(scene.CallToAction, 0, 60))
                throw new ArgumentException("Each visual needs a headline of 1–90 characters, supporting text of 0–200 characters and a call to action of 0–60 characters. Use empty strings for optional text.");
        if (creative.DestinationUrl is not null && (!Uri.TryCreate(creative.DestinationUrl, UriKind.Absolute, out var url)
            || url.Scheme != "https" || !string.IsNullOrEmpty(url.UserInfo)))
            throw new ArgumentException("Use a public HTTPS destination without embedded credentials.");
    }

    private static int ValidateAsset(MarketingCreativeAsset asset, MarketingCreativeDefinition creative)
    {
        if (asset.Id == Guid.Empty || asset.Base64 is null || asset.Base64.Length > (MaximumAssetBytes + 2L) / 3 * 4
            || asset.Sha256?.Length != 64
            || (creative.Format == "FinishedImage" || creative.Format is "Email" or "Blog" && asset.ArtworkKind == MarketingFinishedArtworkPolicy.Kind
                ? asset.ArtworkKind != MarketingFinishedArtworkPolicy.Kind || !MarketingFinishedArtworkPolicy.Dimensions(asset.Width, asset.Height)
                : asset.ArtworkKind is not null || asset.Width != 1080
                    || asset.Height != (creative.Channel == "TikTok" || creative.Format == "Video" ? 1920 : 1350)))
            throw new ArgumentException("Media needs its original bytes, size and fingerprint.");
        byte[] data;
        try { data = Convert.FromBase64String(asset.Base64); }
        catch (FormatException) { throw new ArgumentException("A media file could not be decoded."); }
        if (data.Length is < 32 or > MaximumAssetBytes || !string.Equals(Convert.ToHexString(SHA256.HashData(data)), asset.Sha256, StringComparison.Ordinal))
            throw new ArgumentException("A media file changed. Render and save it again.");
        if (creative.Format == "Video")
        {
            if (asset.MimeType != "video/mp4" || asset.DurationSeconds is not (>= 4 and <= 60)
                || !data.AsSpan(4, 4).SequenceEqual("ftyp"u8))
                throw new ArgumentException("A video needs a finished MP4 and its measured duration.");
        }
        else if (asset.MimeType != "image/png" || asset.DurationSeconds is not null
            || !data.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            || System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16, 4)) != asset.Width
            || System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20, 4)) != asset.Height)
            throw new ArgumentException("An image needs a finished PNG with matching dimensions.");
        MarketingMediaValidation.Validate(data, asset);
        return data.Length;
    }

    private static bool Text(string? value, int min, int max) => value is not null && value.Trim().Length >= min
        && value.Length <= max && !value.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'));
}
