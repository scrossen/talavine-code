using System.IO.Compression;
using System.Xml.Linq;

namespace SwarmCore.Knowledge;

/// <summary>Portable editable OOXML writer. No private record paths or tool tokens appear in
/// the filing; citations use the proposed court-usable pinpoints. Hosts own storage and QA.</summary>
public static class FilingWordDocument
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static XElement Element(string name, params object[] values) => new(W + name, values);
    private static XElement Value(string name, object value) => Element(name, new XAttribute(W + "val", value));
    private static XElement Text(string value) => Element("r", Element("t", new XAttribute(XNamespace.Xml + "space", "preserve"), value));

    public static byte[] Render(FilingProposal draft)
    {
        var layout = draft.Layout ?? throw new ArgumentException("Filing layout is required.");
        var citations = draft.Citations.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var body = Element("body");
        XElement Paragraph(string text, string style, XElement? target = null)
        {
            // Preserve explicit line breaks without introducing raw XML or external relationships.
            var p = Element("p", Element("pPr", Value("pStyle", style),
                Value("suppressLineNumbers", !layout.NumberLines)));
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0) p.Add(Element("r", Element("br")));
                p.Add(Text(lines[i]));
            }
            (target ?? body).Add(p);
            return p;
        }
        foreach (var line in draft.FilerContactLines ?? []) Paragraph(line, "Contact");
        Paragraph(draft.Court, "Court");
        if (layout.SplitCaption)
        {
            var half = (layout.PageWidthTwips - layout.LeftMarginTwips - layout.RightMarginTwips) / 2;
            var left = Element("tc", Element("tcPr", Element("tcW", new XAttribute(W + "w", half), new XAttribute(W + "type", "dxa"))));
            var right = new XElement(left);
            Paragraph(draft.Caption, "Caption", left);
            Paragraph("Case No. " + draft.CaseNumber, "Caption", right);
            Paragraph(draft.FilingType, "Title", right);
            body.Add(Element("tbl", Element("tblPr", Element("tblW", new XAttribute(W + "w", half * 2), new XAttribute(W + "type", "dxa")),
                Element("tblBorders", Element("insideV", new XAttribute(W + "val", "single"), new XAttribute(W + "sz", 4)))),
                Element("tblGrid", Element("gridCol", new XAttribute(W + "w", half)), Element("gridCol", new XAttribute(W + "w", half))),
                Element("tr", left, right)));
        }
        else
        {
            Paragraph(draft.Caption, "Caption");
            Paragraph("Case No. " + draft.CaseNumber, "Caption");
            Paragraph(draft.FilingType, "Title");
        }
        string? heading = null;
        foreach (var paragraph in draft.Paragraphs)
        {
            if (paragraph.Heading != heading && !string.IsNullOrWhiteSpace(paragraph.Heading))
                Paragraph(paragraph.Heading, "Heading1");
            heading = paragraph.Heading;
            var suffix = string.Join("; ", paragraph.CitationIds.Select(id => citations[id].Pinpoint));
            Paragraph(paragraph.Text + (suffix.Length == 0 ? "" : " (" + suffix + ")"), "Normal");
        }
        var section = Element("sectPr",
            Element("footerReference", new XAttribute(W + "type", "default"), new XAttribute(R + "id", "footer")),
            Element("pgSz", new XAttribute(W + "w", layout.PageWidthTwips), new XAttribute(W + "h", layout.PageHeightTwips)),
            Element("pgMar", new XAttribute(W + "top", layout.TopMarginTwips), new XAttribute(W + "bottom", layout.BottomMarginTwips),
                new XAttribute(W + "left", layout.LeftMarginTwips), new XAttribute(W + "right", layout.RightMarginTwips),
                new XAttribute(W + "header", 360), new XAttribute(W + "footer", 360), new XAttribute(W + "gutter", 0)));
        if (layout.NumberLines) section.Add(Element("lnNumType", new XAttribute(W + "countBy", 1),
            new XAttribute(W + "distance", 240), new XAttribute(W + "restart", "newPage")));
        body.Add(section);
        XElement Style(string id, string name, bool bold = false, bool centered = false, bool caption = false) =>
            Element("style", new XAttribute(W + "type", "paragraph"), new XAttribute(W + "styleId", id),
                Value("name", name), Value("basedOn", "Normal"),
                Element("pPr", Value("keepNext", true),
                    Element("spacing", new XAttribute(W + "line", caption ? layout.CaptionLineSpacing : layout.LineSpacing),
                        new XAttribute(W + "lineRule", "auto"), new XAttribute(W + "before", id == "Court" ? layout.CourtSpaceBeforeTwips : 0)),
                    Value("jc", centered ? "center" : "left")),
                Element("rPr", Value("b", bold)));
        var styles = Element("styles", new XAttribute(XNamespace.Xmlns + "w", W),
            Element("docDefaults", Element("rPrDefault", Element("rPr",
                Element("rFonts", new XAttribute(W + "ascii", layout.FontFamily), new XAttribute(W + "hAnsi", layout.FontFamily),
                    new XAttribute(W + "eastAsia", layout.FontFamily), new XAttribute(W + "cs", layout.FontFamily)),
                Value("sz", layout.FontHalfPoints), Value("szCs", layout.FontHalfPoints))),
                Element("pPrDefault", Element("pPr", Value("widowControl", true), Element("spacing", new XAttribute(W + "line", layout.LineSpacing),
                    new XAttribute(W + "lineRule", "auto"), new XAttribute(W + "after", 0))))),
            Element("style", new XAttribute(W + "type", "paragraph"), new XAttribute(W + "styleId", "Normal"),
                new XAttribute(W + "default", "1"), Value("name", "Normal")),
            Style("Title", "Title", true, true, true), Style("Caption", "Caption", caption: true),
            Style("Court", "Court", centered: true, caption: true), Style("Contact", "Contact", caption: true),
            Style("Heading1", "heading 1", true));
        var footer = Element("ftr", new XAttribute(XNamespace.Xmlns + "w", W),
            Element("p", Element("pPr", Value("suppressLineNumbers", true), Value("jc", "center")), Text("Page "),
                Element("fldSimple", new XAttribute(W + "instr", "PAGE"), Text("1"))));
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write("[Content_Types].xml", new XElement(XName.Get("Types", "http://schemas.openxmlformats.org/package/2006/content-types"),
                new XElement(XName.Get("Default", "http://schemas.openxmlformats.org/package/2006/content-types"), new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
                new XElement(XName.Get("Default", "http://schemas.openxmlformats.org/package/2006/content-types"), new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
                Content("/word/document.xml", "document.main"), Content("/word/styles.xml", "styles"), Content("/word/footer1.xml", "footer")));
            Write("_rels/.rels", Relationships(("document", "officeDocument", "word/document.xml")));
            Write("word/_rels/document.xml.rels", Relationships(("styles", "styles", "styles.xml"), ("footer", "footer", "footer1.xml")));
            Write("word/document.xml", Element("document", new XAttribute(XNamespace.Xmlns + "w", W), new XAttribute(XNamespace.Xmlns + "r", R), body));
            Write("word/styles.xml", styles);
            Write("word/footer1.xml", footer);
            void Write(string name, XElement root)
            { using var stream = zip.CreateEntry(name).Open(); new XDocument(new XDeclaration("1.0", "utf-8", "yes"), root).Save(stream); }
        }
        return buffer.ToArray();
    }
    private static XElement Content(string part, string type) => new(XName.Get("Override", "http://schemas.openxmlformats.org/package/2006/content-types"),
        new XAttribute("PartName", part), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.wordprocessingml." + type + "+xml"));
    private static XElement Relationships(params (string Id, string Type, string Target)[] relationships)
    {
        XNamespace rel = "http://schemas.openxmlformats.org/package/2006/relationships";
        return new(rel + "Relationships", relationships.Select(r => new XElement(rel + "Relationship",
            new XAttribute("Id", r.Id), new XAttribute("Type", R.NamespaceName + "/" + r.Type), new XAttribute("Target", r.Target))));
    }
}
