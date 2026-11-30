using System.Net;

namespace SwarmCore.Agent.Marketing;

/// <summary>Usable standalone webpage from exact saved copy and original artwork. Exporting does not publish it.</summary>
public static class MarketingCreativeExport
{
    public static string StandaloneHtml(MarketingCreativeDefinition creative, MarketingCreativeAsset artwork)
    {
        if (creative.Channel != "Blog" || creative.Format != "Blog" || artwork.CreativeId != creative.Id
            || artwork.MimeType != "image/png" || artwork.ArtworkKind != MarketingFinishedArtworkPolicy.Kind)
            throw new ArgumentException("Choose this webpage's exact saved original artwork.");
        var bytes = Convert.FromBase64String(artwork.Base64);
        if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) != artwork.Sha256)
            throw new ArgumentException("The webpage artwork changed.");
        MarketingMediaValidation.Validate(bytes, artwork);
        if (creative.DestinationUrl is not null && (!Uri.TryCreate(creative.DestinationUrl, UriKind.Absolute, out var link)
            || link.Scheme != "https" || link.UserInfo.Length != 0)) throw new ArgumentException("Use a safe HTTPS destination.");
        var title = WebUtility.HtmlEncode(creative.Title); var copy = WebUtility.HtmlEncode(creative.Caption);
        var cta = creative.DestinationUrl is { } url ? $"<a class=\"cta\" href=\"{WebUtility.HtmlEncode(url)}\">Take a look</a>" : "";
        return $"<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>{title}</title>"
            + "<style>body{margin:0;background:#f5f5f2;color:#172126;font:18px/1.6 system-ui,sans-serif}main{max-width:1040px;margin:auto;padding:40px 24px}h1{font-size:clamp(32px,6vw,64px);line-height:1.1}img{display:block;width:100%;height:auto;border-radius:16px}.copy{white-space:pre-line;max-width:760px}.cta{display:inline-block;background:#172126;color:white;border-radius:10px;padding:12px 24px;text-decoration:none}</style></head>"
            + $"<body><main><h1>{title}</h1><img src=\"data:image/png;base64,{artwork.Base64}\" width=\"{artwork.Width}\" height=\"{artwork.Height}\" alt=\"{title}\"><p class=\"copy\">{copy}</p>{cta}</main></body></html>";
    }
}
