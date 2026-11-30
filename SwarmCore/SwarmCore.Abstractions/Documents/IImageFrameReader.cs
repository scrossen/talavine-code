namespace SwarmCore.Abstractions.Documents;

public sealed record EvidenceImageFrame(int Index, int Total, byte[] Png, string RendererVersion);

/// <summary>Host-owned decoding of every original image frame. Callers receive one
/// orientation-normalized frame at a time, without a frame-count cutoff.</summary>
public interface IImageFrameReader
{
    bool CanRead(string fileName, string? contentType = null);
    IAsyncEnumerable<EvidenceImageFrame> ReadAsync(byte[] original, CancellationToken ct = default);
}
