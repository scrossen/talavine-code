using System.Security.Cryptography;
using SkiaSharp;
using SwarmCore.Agent.Marketing;

namespace SwarmCore.Services.Marketing;

/// <summary>Composes observed business imagery and original creative copy without a paid image-model call.
/// Creative copy comes from the selected agent. Hosts supply a native encoder or explicit FFmpeg executable;
/// missing video support is an explicit error, never a pretend finished asset.</summary>
public sealed class MarketingCreativeRenderer(string? ffmpegPath = null, IMarketingVideoEncoder? videoEncoder = null) : IMarketingVisualCreativeRenderer
{
    private readonly IMarketingVideoEncoder? encoder = videoEncoder ??
        (string.IsNullOrWhiteSpace(ffmpegPath) ? null : new FfmpegMarketingVideoEncoder(ffmpegPath));
    public Task<MarketingCreativeAsset[]> RenderAsync(MarketingCreativeDefinition[] creatives, string businessName,
        CancellationToken cancellationToken = default) => RenderAsync(creatives, businessName, [], cancellationToken);
    public Task<MarketingCreativeAsset[]> RenderAsync(MarketingCreativeDefinition[] creatives, string businessName,
        MarketingVisualContent[] visuals, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        if (creatives is not { Length: > 0 and <= 12 } || string.IsNullOrWhiteSpace(businessName) || businessName.Length > 200)
            throw new ArgumentException("Choose a business and a small batch of creative work.");
        var result = new List<MarketingCreativeAsset>();
        foreach (var creative in creatives)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Check before allocating pixel buffers or starting an encoder, even outside a submission.
            var binding = new MarketingGoalBinding("renderer", 1, "renderer", new string('A', 64), 1, creative.PlannedDate);
            MarketingCampaignPolicy.ValidateCreative(creative, binding, creative.SourceIds);
            if (creative.Format is "Email" or "Blog" or "Post") continue;
            int height = creative.Channel == "TikTok" || creative.Format == "Video" ? 1920 : 1350;
            var frames = creative.Scenes.Select((scene, index) => scene.VisualAssetId is { } visualId
                ? RenderVisualFrame(scene, creative.Channel == "TikTok" ? null : businessName, height,
                    visuals.SingleOrDefault(item => item.Source.Id == visualId) ?? throw new ArgumentException("A scene's observed image is missing."))
                : RenderFrame(scene, creative.Channel == "TikTok" ? null : businessName, height, index, creative.Scenes.Length)).ToArray();
            if (creative.Format == "Video")
            {
                if (encoder is null)
                    throw new InvalidOperationException("Video creation needs a video encoder on this computer. Use the Windows app's built-in encoder, or configure one for this host.");
                var bytes = await encoder.EncodeAsync(frames, 1080, height, 4, cancellationToken).ConfigureAwait(false);
                MarketingMediaValidation.Validate(bytes, new(creative.Id, Guid.Empty, "video/mp4", 1080, height, frames.Length * 4, "", ""));
                result.Add(Asset(creative.Id, bytes, "video/mp4", height, frames.Length * 4));
            }
            else foreach (var frame in frames) result.Add(Asset(creative.Id, frame, "image/png", height));
            if (result.Count > 60 || result.Sum(asset => (long)asset.Base64.Length * 3 / 4) > MarketingCampaignPolicy.MaximumPackageBytes)
                throw new InvalidOperationException("The finished media exceeds this campaign's bounded package. Prepare a smaller batch.");
        }
        return result.ToArray();
    }, cancellationToken);

    private static byte[] RenderVisualFrame(MarketingCreativeScene scene, string? businessName, int height, MarketingVisualContent visual)
    {
        MarketingVisualPolicy.ValidateSource(visual.Source, visual.Source.Website, visual.Source.ContextHash);
        if (visual.PngBytes.Length > MarketingVisualPolicy.MaximumEncodedBytes
            || Convert.ToHexString(SHA256.HashData(visual.PngBytes)) != visual.Source.Sha256)
            throw new InvalidDataException("The observed image changed before composition.");
        // Validate the exact headers, CRCs and bounded decompressed rows before allocating decoded pixels.
        MarketingMediaValidation.ValidateSourcePng(visual.PngBytes, visual.Source.Width, visual.Source.Height);
        if (Math.Min(visual.Source.Width, visual.Source.Height) < 320 || Math.Max(visual.Source.Width, visual.Source.Height) < 640)
            throw new ArgumentException("Choose a larger product photo or screenshot: at least 640 pixels along one side and 320 along the other.");
        using var source = SKBitmap.Decode(visual.PngBytes) ?? throw new InvalidDataException("The observed image is unreadable.");
        if (source.Width != visual.Source.Width || source.Height != visual.Source.Height)
            throw new InvalidDataException("The observed image dimensions changed.");
        using var surface = SKSurface.Create(new SKImageInfo(1080, height, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("The artwork renderer could not start.");
        var canvas = surface.Canvas; canvas.Clear(new SKColor(15, 29, 42));
        var cover = Math.Max(1080f / source.Width, (float)height / source.Height);
        using (var background = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(28, 28) })
            canvas.DrawBitmap(source, SKRect.Create((1080 - source.Width * cover) / 2, (height - source.Height * cover) / 2,
                source.Width * cover, source.Height * cover), background);
        using (var shade = new SKPaint { Color = new SKColor(7, 19, 31, 210) }) canvas.DrawRect(new SKRect(0, 0, 1080, height), shade);
        using var bold = SKFontManager.Default.MatchFamily("Arial", SKFontStyle.Bold) ?? SKTypeface.Default;
        using var regular = SKFontManager.Default.MatchFamily("Arial", SKFontStyle.Normal) ?? SKTypeface.Default;
        using var paint = new SKPaint { IsAntialias = true, Color = SKColors.White };
        var vertical = height == 1920;
        var copyLeft = vertical ? 120 : 72;
        var copyWidth = vertical ? 780 : 920;
        if (businessName is not null)
        { using var brand = new SKFont(bold, 29); DrawFit(canvas, businessName, copyLeft, vertical ? 220 : 103, copyWidth, brand, paint); }
        var headlineBottom = DrawWrapped(canvas, scene.Headline, copyLeft, vertical ? 280 : businessName is null ? 105 : 145,
            copyWidth, vertical ? 180 : 175, bold, vertical ? 72 : 66, 44, paint, measuredBottom: vertical);
        // Contain real product imagery: never crop away UI controls or pretend the image is a generic photograph.
        var hasSupport = !string.IsNullOrWhiteSpace(scene.SupportingText);
        // Vertical exports keep key copy together above the platform's lower/right UI.
        // These conservative composition margins are not a universal provider safe-zone guarantee.
        var imageTop = headlineBottom + 36;
        var reservedCopy = (hasSupport ? 140 + 28 : 0) + (string.IsNullOrWhiteSpace(scene.CallToAction) ? 0 : 86);
        var area = vertical ? new SKRect(120, imageTop, 900, 1320 - reservedCopy)
            : new SKRect(48, 350, 1032, height - (hasSupport ? 350 : 230));
        var scale = Math.Min((area.Width - 24) / source.Width, (area.Height - 24) / source.Height);
        var imageWidth = source.Width * scale; var imageHeight = source.Height * scale;
        var target = SKRect.Create(area.MidX - imageWidth / 2, vertical ? area.Top + 12 : area.MidY - imageHeight / 2, imageWidth, imageHeight);
        paint.Color = new SKColor(241, 244, 247); var frame = target; frame.Inflate(12, 12); canvas.DrawRoundRect(frame, 18, 18, paint);
        canvas.DrawBitmap(source, target);
        paint.Color = SKColors.White;
        var contentBottom = target.Bottom + 12;
        if (hasSupport)
            contentBottom = DrawWrapped(canvas, scene.SupportingText, copyLeft, vertical ? contentBottom + 28 : height - 290,
                copyWidth, vertical ? 140 : 110, regular, vertical ? 34 : 36, 24, paint, measuredBottom: vertical);
        if (!string.IsNullOrWhiteSpace(scene.CallToAction))
        { using var cta = new SKFont(bold, 34); DrawFit(canvas, scene.CallToAction, copyLeft, vertical ? contentBottom + 66 : height - 135, vertical ? 780 : 936, cta, paint); }
        using var image = surface.Snapshot(); using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static MarketingCreativeAsset Asset(Guid creative, byte[] bytes, string mime, int height, double? duration = null)
    {
        if (bytes.Length > MarketingCampaignPolicy.MaximumAssetBytes) throw new InvalidOperationException("The finished media is too large. Use fewer scenes.");
        var hash = SHA256.HashData(bytes);
        // Content-bound identity makes deterministic repeated renders harmless to reconcile.
        var identity = SHA256.HashData(creative.ToByteArray().Concat(hash).ToArray());
        return new(creative, new Guid(identity.AsSpan(0, 16)), mime, 1080, height, duration,
            Convert.ToHexString(hash), Convert.ToBase64String(bytes));
    }

    private static byte[] RenderFrame(MarketingCreativeScene scene, string? businessName, int height, int index, int total)
    {
        if (height == 1920) return RenderVerticalTextFrame(scene, businessName);
        using var surface = SKSurface.Create(new SKImageInfo(1080, height, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("The image renderer could not start.");
        var canvas = surface.Canvas;
        // Original artwork palette; product screens continue to use their host's theme tokens.
        var ink = new SKColor(22, 36, 48); var paper = new SKColor(246, 247, 242); var accent = new SKColor(155, 229, 209);
        canvas.Clear(paper);
        using var paint = new SKPaint { IsAntialias = true, Color = ink };
        using var regular = SKFontManager.Default.MatchFamily("Arial", SKFontStyle.Normal) ?? SKTypeface.Default;
        using var bold = SKFontManager.Default.MatchFamily("Arial", SKFontStyle.Bold) ?? SKTypeface.Default;
        using var brandFont = new SKFont(bold, 29);
        using var smallFont = new SKFont(regular, 24);
        // TikTok receives only the creator's requested artwork, without automatic
        // branding or promotional overlays supplied by the integration.
        if (businessName is not null)
        {
            canvas.DrawRoundRect(new SKRect(72, 70, 1008, 150), 40, 40, paint);
            paint.Color = paper;
            DrawFit(canvas, businessName, 104, 121, 790, brandFont, paint);
            canvas.DrawText($"{index + 1:00}", 920, 121, smallFont, paint);
        }
        paint.Color = accent;
        canvas.DrawCircle(990, height * .46f, 245, paint);
        paint.Color = ink;
        canvas.DrawRoundRect(new SKRect(72, height * .22f, 188, height * .22f + 12), 6, 6, paint);
        float titleTop = height * .28f;
        var titleBottom = DrawWrapped(canvas, scene.Headline, 72, titleTop, 890, height * .29f, bold, 88, 58, paint);
        paint.Color = new SKColor(65, 81, 92);
        DrawWrapped(canvas, scene.SupportingText, 76, titleBottom + 65, 840,
            height * .16f, regular, 38, 28, paint);
        paint.Color = ink;
        var footerTop = height - 250;
        canvas.DrawLine(76, footerTop - 40, 1004, footerTop - 40, paint);
        if (!string.IsNullOrWhiteSpace(scene.CallToAction))
        {
            using var ctaFont = new SKFont(bold, 34);
            DrawFit(canvas, scene.CallToAction, 76, footerTop + 25, 850, ctaFont, paint);
            canvas.DrawLine(932, footerTop + 14, 992, footerTop + 14, paint);
            canvas.DrawLine(974, footerTop - 3, 992, footerTop + 14, paint);
            canvas.DrawLine(974, footerTop + 31, 992, footerTop + 14, paint);
        }
        if (total > 1)
        {
            for (int n = 0; n < total; n++)
            {
                paint.Color = n == index ? ink : new SKColor(198, 207, 204);
                canvas.DrawRoundRect(new SKRect(76 + n * 46, height - 100, 108 + n * 46, height - 93), 3, 3, paint);
            }
            paint.Color = ink;
            canvas.DrawText($"{index + 1} / {total}", 918, height - 82, smallFont, paint);
        }
        using var image = surface.Snapshot(); using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] RenderVerticalTextFrame(MarketingCreativeScene scene, string? businessName)
    {
        using var surface = SKSurface.Create(new SKImageInfo(1080, 1920, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("The artwork renderer could not start.");
        var canvas = surface.Canvas; canvas.Clear(new SKColor(15, 29, 42));
        using var bold = SKFontManager.Default.MatchFamily("Arial", SKFontStyle.Bold) ?? SKTypeface.Default;
        using var regular = SKFontManager.Default.MatchFamily("Arial", SKFontStyle.Normal) ?? SKTypeface.Default;
        using var paint = new SKPaint { IsAntialias = true, Color = SKColors.White };
        if (businessName is not null)
        { using var brand = new SKFont(bold, 29); DrawFit(canvas, businessName, 120, 220, 780, brand, paint); }
        var contentBottom = DrawWrapped(canvas, scene.Headline, 120, 400, 780, 310, bold, 88, 44, paint, measuredBottom: true);
        if (!string.IsNullOrWhiteSpace(scene.SupportingText))
            contentBottom = DrawWrapped(canvas, scene.SupportingText, 120, contentBottom + 48, 780, 260, regular, 38, 24, paint, measuredBottom: true);
        if (!string.IsNullOrWhiteSpace(scene.CallToAction))
        { using var cta = new SKFont(bold, 34); DrawFit(canvas, scene.CallToAction, 120, contentBottom + 66, 780, cta, paint); }
        using var image = surface.Snapshot(); using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    public static byte[] RenderMeme(string setup, string punchline, byte[]? photo)
    {
        if (new[] { setup, punchline }.Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 65))
            throw new ArgumentException("Use two meme lines of at most 65 characters each.");
        using var surface = SKSurface.Create(new SKImageInfo(1080, photo is null ? 680 : 1080));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.White);
        using var face = SKTypeface.FromFamilyName("Arial", SKFontStyle.Bold);
        using var paint = new SKPaint { IsAntialias = true, Color = SKColors.Black };
        if (photo is null)
        {
            paint.Color = new SKColor(232,234,237);
            canvas.DrawRoundRect(new SKRect(38,60,900,291),42,42,paint);
            paint.Color = SKColors.Black;
            DrawWrapped(canvas,setup,76,87,782,177,face,65,34,paint);
            paint.Color = new SKColor(30,62,111);
            canvas.DrawRoundRect(new SKRect(150,360,1042,616),42,42,paint);
            paint.Color = SKColors.White;
            DrawWrapped(canvas,punchline,191,393,806,187,face,65,34,paint);
        }
        else
        {
            using var codec = SKCodec.Create(new MemoryStream(photo));
            if (codec is null || (long)codec.Info.Width * codec.Info.Height > 25_000_000)
                throw new ArgumentException("Choose a readable meme template up to 25 megapixels.");
            using var bitmap = SKBitmap.Decode(codec) ?? throw new ArgumentException("Could not decode the meme photo.");
            var scale = Math.Min(1080f/bitmap.Width,668f/bitmap.Height);
            var width = bitmap.Width*scale;
            var height = bitmap.Height*scale;
            canvas.DrawBitmap(bitmap, SKRect.Create((1080-width)/2,206+(668-height)/2,width,height));
            DrawWrapped(canvas,setup,40,20,1000,172,face,65,34,paint);
            DrawWrapped(canvas,punchline,40,887,1000,172,face,65,34,paint);
        }
        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png,100);
        return png.ToArray();
    }

    private static void DrawFit(SKCanvas canvas, string text, float x, float baseline, float width, SKFont font, SKPaint paint)
    {
        while (font.MeasureText(text) > width && font.Size > 18) font.Size -= 1;
        if (font.MeasureText(text) > width) throw new ArgumentException("The business name or call to action is too long for this image.");
        canvas.DrawText(text, x, baseline, font, paint);
    }

    private static float DrawWrapped(SKCanvas canvas, string text, float x, float top, float width, float maxHeight,
        SKTypeface face, float size, float minimum, SKPaint paint, bool measuredBottom = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return top;
        using var font = new SKFont(face, size);
        List<string> lines;
        while (true)
        {
            lines = Wrap(text, font, width);
            if (lines.Count * font.Size * 1.18f <= maxHeight && lines.All(line => font.MeasureText(line) <= width)) break;
            if (font.Size <= minimum) throw new ArgumentException("The creative copy does not fit. Shorten the headline or supporting sentence.");
            font.Size -= 2;
        }
        float baseline = top + font.Size;
        foreach (var line in lines) { canvas.DrawText(line, x, baseline, font, paint); baseline += font.Size * 1.18f; }
        return measuredBottom ? baseline - font.Size * 1.18f + font.Metrics.Descent : baseline - font.Size * .18f;
    }

    private static List<string> Wrap(string text, SKFont font, float width)
    {
        var lines = new List<string>(); var line = "";
        foreach (var word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = line.Length == 0 ? word : line + " " + word;
            if (font.MeasureText(next) > width && line.Length > 0) { lines.Add(line); line = word; }
            else line = next;
        }
        if (line.Length > 0) lines.Add(line);
        return lines;
    }

}
