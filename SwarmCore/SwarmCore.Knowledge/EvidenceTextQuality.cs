using System.Globalization;
using System.Text;

namespace SwarmCore.Knowledge;

/// <summary>Encoding defects are not readable source text. A host must recover the
/// rendered original or report a gap; glyph counts alone do not establish coverage.</summary>
public static class EvidenceTextQuality
{
    public static bool RequiresOpticalRead(string text) => string.IsNullOrWhiteSpace(text)
        || text.EnumerateRunes().Any(rune => rune == Rune.ReplacementChar
            || Rune.GetUnicodeCategory(rune) == UnicodeCategory.PrivateUse
            || (Rune.IsControl(rune) && rune.Value is not ('\r' or '\n' or '\t')));
}
