using AngleSharp.Html.Parser;
using SkiaSharp;
using System.Security.Cryptography;
using SwarmCore.Agent.Marketing;
using SwarmCore.Services.Http;

namespace SwarmCore.Services.Marketing;

/// <summary>A bounded snapshot of imagery structurally observed on the reviewed public website.</summary>
public sealed class WebsiteMarketingVisualSource : IMarketingWebsiteVisualSource
{
    private readonly Func<PublicBusinessPageClient> clients;
    public WebsiteMarketingVisualSource() : this(() => new()) { }
    internal WebsiteMarketingVisualSource(Func<PublicBusinessPageClient> clients) => this.clients = clients;
    public async Task<MarketingVisualContent[]> ReadAsync(string businessWebsite, string contextHash, CancellationToken cancellationToken = default)
    {
        var website = MarketingVisualPolicy.Website(businessWebsite);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = deadline.Token; using var client = clients();
        (string Url,string Html) page;
        try { page = await client.GetHtmlAsync(website, ct, httpsOnly: true).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("The public business page did not answer in time. Try reading its imagery again later."); }
        var result = new List<MarketingVisualContent>(); long bytes = 0;
        foreach (var image in Discover(new Uri(page.Url), page.Html))
        {
            cancellationToken.ThrowIfCancellationRequested(); if (ct.IsCancellationRequested) break;
            try
            {
                var raw = await client.GetImageAsync(image, ct).ConfigureAwait(false);
                var normalized = Normalize(raw); var hash = Convert.ToHexString(SHA256.HashData(normalized.Png));
                if (result.Any(item => item.Source.Sha256 == hash)) continue;
                if ((bytes += normalized.Png.Length) > MarketingVisualPolicy.MaximumCorpusBytes) break;
                var source = new MarketingVisualSource(Guid.Empty, website, page.Url, image.AbsoluteUri,
                    Convert.ToHexString(SHA256.HashData(raw)), hash, normalized.Width, normalized.Height, DateTimeOffset.UtcNow, contextHash);
                source = source with { Id = MarketingVisualPolicy.Identity(source) };
                MarketingVisualPolicy.ValidateSource(source, website, contextHash);
                result.Add(new(source, normalized.Png));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { if (ct.IsCancellationRequested) break; }
            catch (Exception ex) when (ex is HttpRequestException or ArgumentException or InvalidDataException) { }
            if (result.Count == MarketingVisualPolicy.MaximumAssets) break;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (result.Count == 0) throw new InvalidOperationException("The website imagery could not be read or normalized in this attempt. Check its public PNG, JPEG or WebP images and try again.");
        return result.ToArray();
    }
    internal static Uri[] Discover(Uri page, string html)
    {
        var doc = new HtmlParser().ParseDocument(html);
        // Only attributes with structural image semantics. Ignore scripts, CSS URLs, hyperlinks and model guesses.
        var candidates = doc.QuerySelectorAll("meta[property='og:image'],meta[name='twitter:image']").Select(item => item.GetAttribute("content"))
            .Concat(doc.QuerySelectorAll("img[src]").Select(item => item.GetAttribute("src")))
            .Concat(doc.QuerySelectorAll("img[srcset],source[srcset]").SelectMany(item => (item.GetAttribute("srcset") ?? "").Split(',')
                .Select(value => value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())));
        return candidates.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => Uri.TryCreate(page, value, out var uri) ? uri : null)
            .Where(uri => uri is not null && uri.Scheme == "https" && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
                && uri.AbsoluteUri.Length <= 4096 && LeadResearchUrlPolicy.TryGetBusinessUri(uri.AbsoluteUri, out _))
            .Cast<Uri>().Distinct().Take(24).ToArray();
    }
    internal static (byte[] Png, int Width, int Height) Normalize(byte[] bytes)
    {
        if (bytes.Length is < 16 or > MarketingVisualPolicy.MaximumEncodedBytes) throw new InvalidDataException("Unsupported image size.");
        using var data = SKData.CreateCopy(bytes); using var codec = SKCodec.Create(data);
        if (codec is null || codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Webp)
            || codec.FrameCount > 1 || codec.Info.Width is < 32 or > 8192 || codec.Info.Height is < 32 or > 8192
            || (long)codec.Info.Width * codec.Info.Height > MarketingVisualPolicy.MaximumPixels)
            throw new InvalidDataException("Use a bounded static raster image.");
        // Inspect codec headers before allocating decoded pixels. Re-encoding strips EXIF and embedded metadata.
        var w = codec.Info.Width; var h = codec.Info.Height;
        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success) throw new InvalidDataException("The source image is incomplete.");
        var swap = codec.EncodedOrigin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var orientedWidth = swap ? h : w; var orientedHeight = swap ? w : h;
        var matrix = codec.EncodedOrigin switch
        {
            SKEncodedOrigin.TopRight => Matrix(-1,0,w,0,1,0), SKEncodedOrigin.BottomRight => Matrix(-1,0,w,0,-1,h),
            SKEncodedOrigin.BottomLeft => Matrix(1,0,0,0,-1,h), SKEncodedOrigin.LeftTop => Matrix(0,1,0,1,0,0),
            SKEncodedOrigin.RightTop => Matrix(0,-1,h,1,0,0), SKEncodedOrigin.RightBottom => Matrix(0,-1,h,-1,0,w),
            SKEncodedOrigin.LeftBottom => Matrix(0,1,0,-1,0,w), _ => SKMatrix.Identity
        };
        var scale = Math.Min(1f, 2048f / Math.Max(orientedWidth, orientedHeight));
        for (var attempt = 0; attempt < 6; attempt++, scale *= .8f)
        {
            var width = Math.Max(32,(int)Math.Round(orientedWidth * scale)); var height = Math.Max(32,(int)Math.Round(orientedHeight * scale));
            using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul))
                ?? throw new InvalidDataException("The source image could not be normalized.");
            var fitted = matrix; fitted.ScaleX *= scale; fitted.SkewX *= scale; fitted.TransX *= scale;
            fitted.SkewY *= scale; fitted.ScaleY *= scale; fitted.TransY *= scale;
            surface.Canvas.SetMatrix(fitted); surface.Canvas.DrawBitmap(bitmap,0,0);
            using var image = surface.Snapshot(); using var encoded = image.Encode(SKEncodedImageFormat.Png,100); var png=encoded.ToArray();
            if (png.Length <= MarketingVisualPolicy.MaximumEncodedBytes) return (png,width,height);
        }
        throw new InvalidDataException("The normalized image is too large.");
    }
    private static SKMatrix Matrix(float sx, float kx, float tx, float ky, float sy, float ty)
        => new() { ScaleX = sx, SkewX = kx, TransX = tx, SkewY = ky, ScaleY = sy, TransY = ty, Persp2 = 1 };
}
