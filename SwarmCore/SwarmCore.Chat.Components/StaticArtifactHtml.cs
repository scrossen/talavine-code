using AngleSharp;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace SwarmCore.Chat.Components;

/// <summary>Passive local artwork/email preview. Render only in an iframe with an empty sandbox.</summary>
public static class StaticArtifactHtml
{
    public const string ContentPolicy = "default-src 'none'; img-src data:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-src 'none'; object-src 'none'";
    private static readonly HashSet<string> Elements = new(StringComparer.OrdinalIgnoreCase)
    { "html", "head", "body", "style", "title", "div", "span", "p", "br", "hr", "h1", "h2", "h3", "h4", "h5", "h6",
      "table", "thead", "tbody", "tfoot", "tr", "td", "th", "caption", "colgroup", "col", "b", "strong", "i", "em",
      "u", "s", "small", "sup", "sub", "blockquote", "pre", "code", "ul", "ol", "li", "dl", "dt", "dd", "a", "img",
      "figure", "figcaption", "section", "article", "header", "footer", "main", "aside", "details", "summary" };
    private static readonly HashSet<string> Attributes = new(StringComparer.OrdinalIgnoreCase)
    { "style", "class", "id", "title", "lang", "dir", "width", "height", "align", "valign", "border", "cellpadding",
      "cellspacing", "colspan", "rowspan", "role", "aria-label", "alt", "start", "open" };

    public static string Create(string html)
    {
        if (html.Length > 8 * 1024 * 1024) throw new ArgumentException("This visual preview is too large.");
        using var document = new HtmlParser().ParseDocument(html);
        foreach (var element in document.All.ToArray())
        {
            if (element.NamespaceUri != NamespaceNames.HtmlUri || !Elements.Contains(element.LocalName))
            { element.Remove(); continue; }
            foreach (var attribute in element.Attributes.ToArray())
            {
                if (attribute.Name == "src" && element.LocalName == "img" && RasterData(attribute.Value)) continue;
                if (!Attributes.Contains(attribute.Name)) element.RemoveAttribute(attribute.Name);
            }
        }
        // The first policy cannot be relaxed by author markup. Links/forms/refresh metadata are removed,
        // and the outer sandbox separately prevents scripts, app access, popups and top navigation.
        return "<!doctype html><meta http-equiv=\"Content-Security-Policy\" content=\"" + ContentPolicy
            + "\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">" + document.DocumentElement.OuterHtml;
    }

    private static bool RasterData(string value) => new[] { "png", "jpeg", "gif", "webp" }
        .Any(type => value.StartsWith("data:image/" + type + ";base64,", StringComparison.OrdinalIgnoreCase));
}
