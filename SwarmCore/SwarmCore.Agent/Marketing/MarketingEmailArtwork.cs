using System.Net;
using SwarmCore.Agent.BusinessDispatch;

namespace SwarmCore.Agent.Marketing;

/// <summary>Deterministic email layout from saved words and one exact original image. No model HTML or remote image fetch.</summary>
public static class MarketingEmailArtwork
{
    public const string ResourcePrefix = "campaign-art:";
    public static string Resource(Guid campaignId, int revision, Guid assetId) => ResourcePrefix + campaignId.ToString("N") + "_" + revision + "_" + assetId.ToString("N");
    public static BusinessMessageMedia Media(Guid campaignId, int revision, MarketingCreativeAsset asset)
    {
        var bytes = Convert.FromBase64String(asset.Base64);
        var media = new BusinessMessageMedia(Resource(campaignId, revision, asset.Id), "campaign-image.png", "image/png",
            bytes.Length, asset.Sha256, "inline", "campaign-" + asset.Id.ToString("N") + "-" + asset.Sha256[..16]);
        BusinessMessageMediaContract.Validate([media]);
        if (asset.MimeType != "image/png" || !BusinessMessageMediaContract.MatchesBytes(media, bytes))
            throw new ArgumentException("The original email image must match its saved PNG bytes and hash.");
        return media;
    }
    public static string Html(MarketingCreativeDefinition creative, BusinessMessageMedia image)
    {
        BusinessMessageMediaContract.Validate([image]);
        if (image.Disposition != "inline") throw new ArgumentException("An email graphic needs an exact inline image.");
        var text = WebUtility.HtmlEncode(creative.Caption).Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "<br />");
        var alt = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(creative.Title) ? "Campaign artwork" : creative.Title);
        var artwork = "<img alt=\"" + alt + "\" src=\"cid:" + WebUtility.HtmlEncode(image.ContentId)
            + "\" style=\"display:block;width:100%;height:auto;border:0\" />";
        var cta = "";
        if (creative.DestinationUrl is { } destination)
        {
            if (!Uri.TryCreate(destination, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0)
                throw new ArgumentException("The email action needs an exact public HTTPS destination.");
            var href = WebUtility.HtmlEncode(destination);
            artwork = "<a href=\"" + href + "\" style=\"display:block;text-decoration:none\">" + artwork + "</a>";
            cta = "<p style=\"margin:24px 0\"><a href=\"" + href
                + "\" style=\"display:inline-block;padding:14px 22px;border-radius:8px;background-color:#172033;color:#ffffff;font-size:16px;line-height:20px;font-weight:bold;text-decoration:none\">Take a look</a></p>";
        }
        return "<!doctype html><html><body><main style=\"max-width:640px;margin:auto;font-family:Arial,sans-serif;color:#172033\"><h1>"
            + WebUtility.HtmlEncode(creative.Title) + "</h1>" + artwork + "<p>" + text + "</p>" + cta + "</main></body></html>";
    }
}
