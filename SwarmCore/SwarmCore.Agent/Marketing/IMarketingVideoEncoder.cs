namespace SwarmCore.Agent.Marketing;

/// <summary>A host's video encoder turns the renderer's bounded PNG scenes into an actual MP4.</summary>
public interface IMarketingVideoEncoder
{
    Task<byte[]> EncodeAsync(byte[][] pngFrames, int width, int height, int secondsPerScene,
        CancellationToken cancellationToken = default);
}

public static class MarketingVideoEncodingPolicy
{
    public static void Validate(byte[][] pngFrames, int width, int height, int secondsPerScene)
    {
        if (pngFrames is not { Length: >= 2 and <= 6 } || width != 1080 || height != 1920 || secondsPerScene != 4)
            throw new ArgumentException("Choose two to six vertical scenes for this video.");
        foreach (var frame in pngFrames)
        {
            if (frame is not { Length: >= 8 and <= MarketingCampaignPolicy.MaximumAssetBytes }
                || !frame.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                throw new ArgumentException("A video scene is missing or too large.");
            MarketingMediaValidation.Validate(frame, new(Guid.Empty, Guid.Empty, "image/png", width, height, null, "", ""));
        }
    }
}
