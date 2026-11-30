namespace SwarmCore.Knowledge;

/// <summary>The host supplies legally embeddable, exact-family regular and bold
/// fonts. The shared renderer revalidates the bytes; it never substitutes a font.</summary>
public interface IFilingFontSource
{
    Task<FilingPdfDocument.Fonts> ReadAsync(string family, CancellationToken ct = default);
}
