using System.Security.Cryptography;
using System.Text;

namespace SwarmCore.Agent.Marketing;

public static class MarketingVisualPolicy
{
    public const int MaximumAssets = 12;
    public const int MaximumEncodedBytes = 4 * 1024 * 1024;
    public const long MaximumCorpusBytes = 32L * 1024 * 1024;
    public const int MaximumPixels = 16_000_000;
    public static string Website(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || !LeadResearchUrlPolicy.TryGetBusinessUri(value!, out _) || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Query.Length != 0 || uri.AbsoluteUri.Length > 2048)
            throw new ArgumentException("Review the current HTTPS business website in CRM before importing imagery.");
        return uri.AbsoluteUri;
    }
    public static Guid Identity(MarketingVisualSource source) => new(SHA256.HashData(Encoding.UTF8.GetBytes(
        source.Website + "\n" + source.PageUrl + "\n" + source.ImageUrl + "\n" + source.SourceSha256 + "\n" + source.Sha256 + "\n" + source.ContextHash)).AsSpan(0, 16));
    public static void ValidateSource(MarketingVisualSource source, string website, string contextHash)
    {
        if (source is null || source.Website != Website(website)
            || !Uri.TryCreate(source.PageUrl, UriKind.Absolute, out var page) || page.Scheme != "https" || page.UserInfo.Length != 0
            || !LeadResearchUrlPolicy.TryGetBusinessUri(source.PageUrl, out _)
            || page.Fragment.Length != 0 || source.PageUrl.Length > 4096 || LeadResearchUrlPolicy.Domain(page) != LeadResearchUrlPolicy.Domain(new Uri(website))
            || !Hash(contextHash) || source.ContextHash != contextHash || !Hash(source.SourceSha256) || !Hash(source.Sha256)
            || source.Id == Guid.Empty || source.Id != Identity(source) || source.RetrievedAt == default
            || source.Width is < 32 or > 8192 || source.Height is < 32 or > 8192
            || (long)source.Width * source.Height > MaximumPixels
            || !Uri.TryCreate(source.ImageUrl, UriKind.Absolute, out var image) || image.Scheme != "https"
            || !LeadResearchUrlPolicy.TryGetBusinessUri(source.ImageUrl, out _)
            || image.UserInfo.Length != 0 || image.Fragment.Length != 0 || image.AbsoluteUri.Length > 4096)
            throw new ArgumentException("The observed website image no longer matches its immutable source.");
    }
    public static void ValidateManifest(MarketingCampaignSubmission submission, MarketingCrmContext context)
    {
        var references = submission.Creatives.SelectMany(x => x.Scenes).Where(x => x.VisualAssetId is not null)
            .Select(x => x.VisualAssetId!.Value).Distinct().Order().ToArray();
        if (submission.VisualSources is null)
        {
            if (references.Length != 0) throw new ArgumentException("Visual references require their exact observed-source manifest.");
            return;
        }
        if (submission.VisualSources.Length is < 1 or > MaximumAssets || submission.VisualSources.Any(source => source is null)
            || references.Length != submission.VisualSources.Length
            || !references.SequenceEqual(submission.VisualSources.Select(x => x.Id).Distinct().Order()))
            throw new ArgumentException("Every referenced image needs its exact source; unused or duplicate entries are not accepted.");
        var website = Website(context.BusinessWebsite);
        foreach (var source in submission.VisualSources) ValidateSource(source, website, context.ContextHash);
    }
    private static bool Hash(string value) => value is { Length: 64 } && value.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F');
}
