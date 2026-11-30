using System.Globalization;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.TrueType;
using UglyToad.PdfPig.Fonts.TrueType.Parser;
using UglyToad.PdfPig.Writer;

namespace SwarmCore.Knowledge;

/// <summary>Renders the checked proposal using exact embedded fonts and verifies every
/// composed page against the saved PDF. This proves text/geometry, not legal or visual sufficiency.</summary>
public static class FilingPdfDocument
{
    public sealed record Fonts(byte[] Regular, byte[] Bold);
    public sealed record PageProof(int Page, string Text, int Lines);
    public sealed record Result(byte[] Bytes, IReadOnlyList<PageProof> Pages);

    public static Result Render(FilingProposal draft, Fonts fonts, CancellationToken ct = default)
    {
        var layout = draft.Layout ?? throw new InvalidDataException("A checked layout is required.");
        var regular = CheckFont(fonts.Regular, layout.FontFamily, false);
        var bold = CheckFont(fonts.Bold, layout.FontFamily, true);
        using var builder = new PdfDocumentBuilder();
        var regularId = builder.AddTrueTypeFont(fonts.Regular);
        var boldId = builder.AddTrueTypeFont(fonts.Bold);
        var width = layout.PageWidthTwips / 20d;
        var height = layout.PageHeightTwips / 20d;
        var left = layout.LeftMarginTwips / 20d;
        var right = width - layout.RightMarginTwips / 20d;
        var top = height - layout.TopMarginTwips / 20d;
        var bottom = layout.BottomMarginTwips / 20d;
        var size = layout.FontHalfPoints / 2d;
        double FontHeight(TrueTypeFont font)
        {
            var metrics = font.TableRegister.HorizontalHeaderTable;
            return size * (metrics.Ascent - metrics.Descent + metrics.LineGap) / font.TableRegister.HeaderTable.UnitsPerEm;
        }
        var lineHeight = Math.Max(FontHeight(regular), FontHeight(bold));
        if (lineHeight < size || !double.IsFinite(lineHeight)) throw new InvalidDataException("Invalid font line metrics.");
        if (size <= 0 || right <= left || top - bottom < size * 2 || layout.LineSpacing <= 0 || layout.CaptionLineSpacing <= 0)
            throw new InvalidDataException("The selected layout cannot contain text.");
        var pages = new List<(PdfPageBuilder Page, StringBuilder Body, List<string> Extras, int Lines)>();
        PdfPageBuilder page = null!;
        double y = 0;
        int lineNumber = 0;
        var logical = ExpectedText(draft);
        NewPage();
        foreach (var line in draft.FilerContactLines ?? []) Paragraph(line, false, layout.CaptionLineSpacing);
        y -= layout.CourtSpaceBeforeTwips / 20d;
        if (y - lineHeight * 3 < bottom) throw new InvalidDataException("The selected space before the court heading leaves no room for the caption.");
        Paragraph(draft.Court, false, layout.CaptionLineSpacing, centered: true);
        if (layout.SplitCaption)
        {
            var middle = (left + right) / 2;
            var l = Wrap(draft.Caption, regularId, middle - left - 8);
            var r = Wrap("Case No. " + draft.CaseNumber, regularId, right - middle - 8)
                .Select(t => (Text: t, Bold: false)).Concat(Wrap(draft.FilingType, boldId, right - middle - 8).Select(t => (Text: t, Bold: true))).ToArray();
            var spacing = lineHeight * layout.CaptionLineSpacing / 240;
            var needed = Math.Max(l.Count, r.Length) * spacing;
            if (needed > top - bottom - size) throw new InvalidDataException("The caption does not fit its selected page geometry.");
            if (y - needed < bottom) NewPage();
            var start = y;
            foreach (var line in l) { Draw(line, left, y, regularId); y -= spacing; }
            y = start;
            foreach (var line in r) { Draw(line.Text, middle + 8, y, line.Bold ? boldId : regularId); y -= spacing; }
            page.DrawLine(new PdfPoint(middle, start + size), new PdfPoint(middle, start - needed + spacing - size * .2), .5);
            y = start - needed - spacing;
        }
        else
        {
            Paragraph(draft.Caption, false, layout.CaptionLineSpacing);
            Paragraph("Case No. " + draft.CaseNumber, false, layout.CaptionLineSpacing);
            Paragraph(draft.FilingType, true, layout.CaptionLineSpacing, centered: true);
        }
        var citations = draft.Citations.ToDictionary(c => c.Id, StringComparer.Ordinal);
        string? heading = null;
        foreach (var paragraph in draft.Paragraphs)
        {
            ct.ThrowIfCancellationRequested();
            if (paragraph.Heading != heading && !string.IsNullOrWhiteSpace(paragraph.Heading))
                Paragraph(paragraph.Heading, true, layout.LineSpacing, keepNext: true);
            heading = paragraph.Heading;
            var suffix = string.Join("; ", paragraph.CitationIds.Select(id => citations[id].Pinpoint));
            Paragraph(paragraph.Text + (suffix.Length == 0 ? "" : " (" + suffix + ")"), false, layout.LineSpacing, number: layout.NumberLines);
        }
        for (var i = 0; i < pages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var footer = "Page " + (i + 1).ToString(CultureInfo.InvariantCulture);
            var w = Measure(footer, regularId);
            if (bottom < size * 2) throw new InvalidDataException("The bottom margin has no room for page numbering.");
            pages[i].Page.AddText(footer, size, new PdfPoint((width - w) / 2, bottom / 2), regularId);
            pages[i].Extras.Add(footer);
        }
        var bytes = builder.Build();
        using var reopened = PdfDocument.Open(bytes);
        if (reopened.NumberOfPages != pages.Count) throw new InvalidDataException("The rendered page inventory changed.");
        var proof = new List<PageProof>();
        var completeBody = new StringBuilder();
        for (var i = 0; i < pages.Count; i++)
        {
            var actual = reopened.GetPage(i + 1);
            var body = actual.Letters.Where(l => l.StartBaseLine.X >= left - .1 && l.StartBaseLine.Y >= bottom).ToArray();
            if (body.Any(l => l.BoundingBox.Left < left - .5 || l.BoundingBox.Right > right + .5
                || l.BoundingBox.Bottom < bottom - .5 || l.BoundingBox.Top > top + .5))
                throw new InvalidDataException("Rendered text crosses the selected margins.");
            var text = string.Concat(body.Select(l => l.Value));
            if (Normalize(text) != Normalize(pages[i].Body.ToString())) throw new InvalidDataException("Rendered page text differs from the composed text.");
            var extras = actual.Letters.Except(body).Select(l => l.Value);
            if (Normalize(string.Concat(extras)) != Normalize(string.Concat(pages[i].Extras))) throw new InvalidDataException("Unexpected content appears outside the body.");
            completeBody.Append(text); proof.Add(new(i + 1, text, pages[i].Lines));
        }
        if (Normalize(completeBody.ToString()) != Normalize(logical)) throw new InvalidDataException("The PDF does not contain every filing paragraph.");
        return new(bytes, proof);

        void NewPage()
        {
            ct.ThrowIfCancellationRequested();
            page = builder.AddPage(width, height); y = top - size; lineNumber = 0;
            pages.Add((page, new StringBuilder(), [], 0));
        }
        double Measure(string text, PdfDocumentBuilder.AddedFont font)
        {
            var originalFont = font.Equals(boldId) ? bold : regular;
            foreach (var character in text.EnumerateRunes())
                if (!originalFont.TableRegister.CMapTable.TryGetGlyphIndex(character.Value, out var glyph) || glyph == 0)
                    throw new InvalidDataException($"The selected font has no glyph for U+{character.Value:X4}.");
            var letters = page.MeasureText(text, size, new PdfPoint(0, 0), font);
            return letters.Count == 0 ? 0 : Math.Max(letters[^1].EndBaseLine.X, letters.Max(l => l.BoundingBox.Right));
        }
        List<string> Wrap(string text, PdfDocumentBuilder.AddedFont font, double available)
        {
            var lines = new List<string>();
            foreach (var row in text.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\t', ' ').Split('\n'))
            {
                var rest = row;
                if (rest.Length == 0) { lines.Add(""); continue; }
                while (rest.Length > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Measure(rest, font) <= available) { lines.Add(rest); break; }
                    // Search only complete Unicode scalars. A measurement must
                    // never receive half a surrogate pair.
                    var boundaries = new List<int> { 0 };
                    foreach (var rune in rest.EnumerateRunes()) boundaries.Add(boundaries[^1] + rune.Utf16SequenceLength);
                    var low = 0; var high = boundaries.Count - 1;
                    while (low < high)
                    {
                        var middle = low + (high - low + 1) / 2;
                        if (Measure(rest[..boundaries[middle]], font) <= available) low = middle; else high = middle - 1;
                    }
                    low = boundaries[low];
                    if (low == 0) throw new InvalidDataException("A character cannot fit the selected text column.");
                    var space = rest.LastIndexOf(' ', low - 1, low);
                    var split = space > 0 ? space : low;
                    if (split < rest.Length && char.IsHighSurrogate(rest[split - 1])) split--;
                    if (split == 0) throw new InvalidDataException("A complete character cannot fit the selected text column.");
                    lines.Add(rest[..split]); rest = rest[split..].TrimStart(' ');
                }
            }
            return lines;
        }
        void Paragraph(string text, bool isBold, int lineSpacing, bool centered = false, bool keepNext = false, bool number = false)
        {
            var font = isBold ? boldId : regularId;
            var lines = Wrap(text, font, right - left);
            var spacing = lineHeight * lineSpacing / 240;
            if (spacing < size) throw new InvalidDataException("The selected line spacing would overlap text.");
            if (keepNext && y - spacing * (lines.Count + 2) < bottom) NewPage();
            for (var index = 0; index < lines.Count; index++)
            {
                if (y - size * .3 < bottom) NewPage();
                var room = (int)Math.Floor((y - bottom - size * .3) / spacing) + 1;
                var remaining = lines.Count - index;
                // Keep two lines together at each side of a page boundary.
                if ((index == 0 && remaining > 1 && room == 1) || (remaining == 3 && room == 2)) NewPage();
                var line = lines[index];
                if (number)
                {
                    var label = (++lineNumber).ToString(CultureInfo.InvariantCulture);
                    var x = left - 12 - Measure(label, regularId);
                    if (x < 0) throw new InvalidDataException("The left margin has no room for line numbering.");
                    page.AddText(label, size, new PdfPoint(x, y), regularId); pages[^1].Extras.Add(label);
                }
                Draw(line, centered ? left + (right - left - Measure(line, font)) / 2 : left, y, font);
                y -= spacing;
            }
        }
        void Draw(string text, double x, double baseline, PdfDocumentBuilder.AddedFont font)
        {
            page.AddText(text, size, new PdfPoint(x, baseline), font);
            var current = pages[^1]; current.Body.Append(text); current.Lines++; pages[^1] = current;
        }
    }

    private static string ExpectedText(FilingProposal draft)
    {
        var result = new StringBuilder();
        foreach (var line in draft.FilerContactLines ?? []) result.Append(line);
        result.Append(draft.Court).Append(draft.Caption).Append("Case No. ").Append(draft.CaseNumber).Append(draft.FilingType);
        var citations = draft.Citations.ToDictionary(c => c.Id, StringComparer.Ordinal);
        string? heading = null;
        foreach (var paragraph in draft.Paragraphs)
        {
            if (paragraph.Heading != heading && !string.IsNullOrWhiteSpace(paragraph.Heading)) result.Append(paragraph.Heading);
            heading = paragraph.Heading;
            result.Append(paragraph.Text);
            var suffix = string.Join("; ", paragraph.CitationIds.Select(id => citations[id].Pinpoint));
            if (suffix.Length > 0) result.Append(" (").Append(suffix).Append(')');
        }
        return result.ToString();
    }

    public static TrueTypeFont CheckFont(byte[] bytes, string family, bool bold)
    {
        var font = TrueTypeFontParser.Parse(new TrueTypeDataBytes(bytes));
        var tables = font.TableRegister;
        if (tables.NameTable?.NameRecords is null || tables.Os2Table is null)
            throw new InvalidDataException("The selected font has no complete family and embedding metadata.");
        // OpenType name ID 16 is the typographic family. Legacy family ID 1
        // can include a weight (for example, a separate bold Windows family).
        var legacyMatch = string.Equals(tables.NameTable.FontFamilyName, family, StringComparison.OrdinalIgnoreCase);
        var typographicMatch = tables.NameTable.NameRecords.Any(n => n is not null && n.NameId == 16
            && string.Equals(n.Value, family, StringComparison.OrdinalIgnoreCase));
        if ((!legacyMatch && !typographicMatch) || (!legacyMatch && tables.Os2Table.WidthClass != 5)
            || tables.Os2Table.WeightClass != (bold ? 700 : 400) || (tables.Os2Table.FontSelectionFlags & 1) != 0)
            throw new InvalidDataException("The selected font family/style is unavailable; substitution is not permitted.");
        if ((tables.Os2Table.TypeFlags & (2 | 256 | 512)) != 0)
            throw new InvalidDataException("The selected font does not permit this PDF embedding mode.");
        using var builder = new PdfDocumentBuilder();
        if (!builder.CanUseTrueTypeFont(bytes, out var reasons))
            throw new InvalidDataException("The selected font cannot be embedded: " + string.Join("; ", reasons));
        return font;
    }

    private static string Normalize(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
}
