using System.Security.Cryptography;
using SwarmCore.Abstractions.Documents;

namespace SwarmCore.Knowledge;

/// <summary>Conservative blank-page proof for a complete opaque RGBA/BGRA render.
/// No brightness threshold, crop, sampling, or permitted dark-pixel count can erase
/// faint marks, signatures, or tiny annotations. Other layouts must be converted by the host.</summary>
public static class BlankRasterEvidence
{
    public static PdfBlankRasterProof? Inspect(byte[] pixels, int width, int height, int stride,
        CancellationToken ct = default)
    {
        if (width <= 0 || height <= 0 || stride < checked((long)width * 4)
            || pixels.LongLength != checked((long)stride * height))
            throw new InvalidDataException("Blank-page verification requires a complete four-channel raster.");
        for (var y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var start = checked(y * stride);
            for (var x = 0; x < checked(width * 4); x++)
                if (pixels[start + x] != byte.MaxValue) return null;
        }
        return new(width, height, Convert.ToHexStringLower(SHA256.HashData(pixels)));
    }
}
