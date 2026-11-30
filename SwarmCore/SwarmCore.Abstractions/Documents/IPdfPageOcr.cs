namespace SwarmCore.Abstractions.Documents;

/// <summary>Host-owned rendering and optical transcription of one PDF page.
/// Page numbers are one-based. Failures must propagate; empty is not proof of a blank page.</summary>
public interface IPdfPageOcr
{
    string Version { get; }
    Task<string> ReadAsync(byte[] pdf, int pageNumber, string? password = null, CancellationToken ct = default);
}

/// <summary>Optional richer host result. An empty OCR response alone never proves blankness.</summary>
public interface IPdfPageInspector : IPdfPageOcr
{
    Task<PdfPageInspection> InspectAsync(byte[] pdf, int pageNumber, string? password = null, CancellationToken ct = default);
}

public sealed record PdfBlankRasterProof(int Width, int Height, string Sha256);
public sealed record PdfPageInspection(string Text, PdfBlankRasterProof? BlankRaster = null);
