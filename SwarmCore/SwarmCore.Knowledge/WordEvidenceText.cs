using System.Text;
using System.Xml.Linq;

namespace SwarmCore.Knowledge;

/// <summary>Source text with revision and story boundaries, never a claim about
/// rendered pagination or whether a proposed change was accepted.</summary>
public static class WordEvidenceText
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";

    public static string ReadPart(string xml, string partName, IReadOnlyDictionary<string, string>? hyperlinks = null)
    {
        var root = XElement.Parse(xml, LoadOptions.PreserveWhitespace);
        var text = new StringBuilder($"[Word package part {partName}; locators are XML paragraphs, not rendered pages]\n");
        var paragraph = 0;
        void Read(XElement element)
        {
            var name = element.Name;
            if (name == W + "t" || name == W + "delText" || name == A + "t")
            { text.Append(element.Value); return; }
            if (name == W + "instrText" || name == W + "delInstrText")
            { text.Append("[field instruction: ").Append(element.Value).Append(']'); return; }
            if (name == W + "tab") { text.Append('\t'); return; }
            if (name == W + "br" || name == W + "cr") { text.AppendLine(); return; }
            if (name == W + "altChunk")
                throw new InvalidDataException("Word document contains an imported content part requiring conversion; paragraph text alone is incomplete.");
            if (name == W + "hyperlink")
            {
                var relationship = element.Attribute(XName.Get("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships"))?.Value;
                if (relationship is not null && hyperlinks?.TryGetValue(relationship, out var target) == true)
                    text.Append("[hyperlink target: ").Append(target).Append("] ");
                if (element.Attribute(W + "anchor") is { } anchor)
                    text.Append("[internal link: ").Append(anchor.Value).Append("] ");
            }
            string? wrapper = name == W + "del" ? "deleted text" : name == W + "ins" ? "inserted text"
                : name == W + "moveFrom" ? "moved-from text" : name == W + "moveTo" ? "moved-to text" : null;
            if (wrapper is not null)
            {
                var metadata = element.Attributes().Where(a => a.Name == W + "author" || a.Name == W + "date" || a.Name == W + "id");
                text.Append("[revision ").Append(string.Join("; ", metadata.Select(a => a.Name.LocalName + "=" + a.Value))).Append("] ");
                text.Append('[').Append(wrapper).Append(']');
            }
            var hidden = name == W + "r" && element.Element(W + "rPr")?.Element(W + "vanish") is { } vanish
                && vanish.Attribute(W + "val")?.Value is not ("0" or "false" or "off");
            if (hidden) text.Append("[hidden run]");
            if (name == W + "p") text.Append($"[paragraph {++paragraph}] ");
            if (name == W + "tr") text.AppendLine("[table row]");
            if (name == W + "tc") text.Append("[table cell] ");
            if (name == W + "footnote" || name == W + "endnote" || name == W + "comment")
                text.Append('[').Append(name.LocalName).Append(" id=").Append(element.Attribute(W + "id")?.Value)
                    .Append(" author=").Append(element.Attribute(W + "author")?.Value).AppendLine("]");
            if (name == W + "footnoteReference" || name == W + "endnoteReference" || name == W + "commentReference")
                text.Append('[').Append(name.LocalName).Append(" id=").Append(element.Attribute(W + "id")?.Value).Append(']');
            foreach (var child in element.Elements()) Read(child);
            if (hidden) text.Append("[/hidden run]");
            if (wrapper is not null) text.Append("[/").Append(wrapper).Append(']');
            if (name == W + "p" || name == W + "tc") text.AppendLine();
        }
        Read(root);
        return text.ToString();
    }
}
