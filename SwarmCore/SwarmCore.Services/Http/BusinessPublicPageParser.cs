using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using SwarmCore.Agent.Marketing;
using SwarmCore.Agent.Prospecting;

namespace SwarmCore.Services.Http;

/// <summary>Public-page observations only. A first-party offer is not a verified customer need or permission.</summary>
public static partial class BusinessPublicPageParser
{
    public static LeadPage Parse(string url, string html, DateTimeOffset retrieved)
    {
        if (!LeadResearchUrlPolicy.TryGetBusinessUri(url, out var uri)) throw new ArgumentException("Invalid business page.");
        var doc = new HtmlParser().ParseDocument(html);
        var articleMetadata = doc.QuerySelector("meta[property='og:type']")?.GetAttribute("content")?.Equals("article", StringComparison.OrdinalIgnoreCase) == true;
        var ownOrganization = false; var ownService = false; var structuredArticle = false;
        foreach (var script in doc.QuerySelectorAll("script[type='application/ld+json']").Take(12))
        {
            if (script.TextContent.Length > 262144) continue;
            try
            {
                using var json = JsonDocument.Parse(script.TextContent, new() { MaxDepth = 32 });
                foreach (var item in Objects(json.RootElement))
                {
                    var types = Types(item).ToArray();
                    var address = String(item, "url") ?? String(item, "@id");
                    if (types.Any(t => t is "Article" or "BlogPosting" or "NewsArticle") && IsCurrentPage(address, uri!)) structuredArticle = true;
                    if (types.Any(t => t is "Organization" or "LocalBusiness" or "ProfessionalService" or "Corporation") && SameBusiness(address, uri!)) ownOrganization = true;
                    if (types.Any(t => t is "Service" or "Product") && item.TryGetProperty("provider", out var provider)
                        && provider.ValueKind == JsonValueKind.Object && SameBusiness(String(provider, "url") ?? String(provider, "@id"), uri!)) ownService = true;
                }
            }
            catch (JsonException) { /* Malformed optional metadata supplies no positive evidence. */ }
        }
        foreach (var node in doc.QuerySelectorAll("script,style,noscript,template,svg,[hidden],[aria-hidden='true']")) node.Remove();
        foreach (var node in doc.QuerySelectorAll("[style]").Where(x => InlineHidden().IsMatch(x.GetAttribute("style") ?? "")).ToArray()) node.Remove();
        var routes = ContactRoutes(doc, uri!);
        var observedHeadings = (doc.QuerySelector("main") ?? doc.Body)?.QuerySelectorAll("h1,h2,h3")
            .Where(x => x.Closest("nav,footer,aside,[role='navigation']") is null).Take(16)
            .Select(x => LeadDiscovery.Normalize(x.TextContent)).Where(x => x.Length > 0).ToArray() ?? [];
        foreach (var node in doc.QuerySelectorAll("nav,header,footer,aside,[role='navigation']")) node.Remove();
        var main = doc.QuerySelector("main") ?? doc.Body;
        var text = LeadDiscovery.Normalize(main?.TextContent ?? "");
        text = text[..Math.Min(text.Length, 100000)];
        var title = LeadDiscovery.Normalize(doc.Title ?? "");
        var headings = observedHeadings;
        var ownBlocks = new List<string>();
        var fitHeadings = new List<(int Rank, string Text)>();
        var offeringContext = false;
        var editorialContext = false;
        var excludedHeadingDepth = 0;
        foreach (var block in main?.QuerySelectorAll("h1,h2,h3,p,li").Take(128) ?? [])
        {
            var value = LeadDiscovery.Normalize(block.TextContent);
            if (block.LocalName is "h1" or "h2" or "h3")
            {
                var depth = block.LocalName[1] - '0';
                if (EditorialHeading().IsMatch(value) || TestimonialHeading().IsMatch(value) || EditorialContainer(block))
                    excludedHeadingDepth = excludedHeadingDepth == 0 ? depth : Math.Min(excludedHeadingDepth, depth);
                else if (depth <= excludedHeadingDepth) excludedHeadingDepth = 0;
                editorialContext = excludedHeadingDepth != 0;
                offeringContext = OwnHeading().IsMatch(value) && !editorialContext;
            }
            if (value.Length == 0 || !text.Contains(value, StringComparison.Ordinal)
                || block.Closest("blockquote") is not null || editorialContext || EditorialContainer(block)) continue;
            if (block.LocalName is "h1" or "h2" && value.Length <= 1000)
                fitHeadings.Add((block.LocalName[1] - '0', value));
            if (FirstParty().IsMatch(value) || offeringContext) ownBlocks.Add(value);
        }
        var ownStatements = ownBlocks.Where(x => FirstParty().IsMatch(x)).ToArray();
        var path = uri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var ownPath = path.Any(x => x.ToLowerInvariant() is "about" or "about-us" or "company" or "our-company" or "team" or "our-team"
            or "services" or "our-services" or "solutions" or "products" or "what-we-do" or "who-we-are");
        var ownPage = ownPath && headings.Length > 0 && (headings.Any(x => OwnHeading().IsMatch(x)) || ownStatements.Length > 0);
        var publishedContact = routes.Length > 0;
        var positive = ownPage || ownService && ownOrganization && headings.Length > 0
            || path.Length == 0 && publishedContact && headings.Length > 0 && (ownStatements.Length > 0 || ownOrganization);
        var directory = DirectoryTitle().IsMatch(title) || headings.Any(x => DirectoryTitle().IsMatch(x));
        var articlePath = path.Any(x => x.ToLowerInvariant() is "blog" or "blogs" or "article" or "articles" or "news" or "insights" or "reviews");
        var articleTitle = ArticleTitle().IsMatch(title) || headings.Any(x => ArticleTitle().IsMatch(x));
        var kind = directory ? LeadBusinessPageKind.Directory
            : articlePath || structuredArticle || articleTitle ? LeadBusinessPageKind.Article
            : articleMetadata ? positive ? LeadBusinessPageKind.Unknown : LeadBusinessPageKind.Article
            : positive ? LeadBusinessPageKind.OwnBusiness : LeadBusinessPageKind.Unknown;
        // Business identity above is established independently of these fit headings. A role label
        // is useful observed evidence on an already verified own-business page; it cannot establish
        // ownership, turn an article into a company or claim a customer's need/qualification.
        var quotes = kind == LeadBusinessPageKind.OwnBusiness
            ? ownBlocks.Distinct(StringComparer.Ordinal)
                .Select(x => x[..Math.Min(x.Length, 1000)]).Take(8).ToArray() : [];
        var headingQuotes = kind == LeadBusinessPageKind.OwnBusiness
            ? fitHeadings.OrderBy(x => x.Rank).Select(x => x.Text).Distinct(StringComparer.Ordinal).Take(8).ToArray() : [];
        return new(url, title, text, routes, retrieved)
        { BusinessStructure = new(url, PublicWebCompanyDiscoveryProvider.TextHash(text), kind, quotes)
            { MainHeadingQuotes = headingQuotes.Length == 0 ? null : headingQuotes } };
    }

    private static bool EditorialContainer(IElement block)
    {
        for (IElement? parent = block; parent is not null && parent.LocalName != "main"; parent = parent.ParentElement)
        {
            if (EditorialContainerName().IsMatch((parent.Id ?? "") + " " + (parent.ClassName ?? ""))
                || TestimonialContainerName().IsMatch((parent.Id ?? "") + " " + (parent.ClassName ?? ""))) return true;
            if (parent.LocalName is "section" or "article")
            {
                var heading = parent.QuerySelector("h1,h2,h3,h4");
                if (heading is not null && (EditorialHeading().IsMatch(LeadDiscovery.Normalize(heading.TextContent))
                    || TestimonialHeading().IsMatch(LeadDiscovery.Normalize(heading.TextContent)))) return true;
            }
        }
        return false;
    }
    [GeneratedRegex(@"(?:^|;)\s*(?:display\s*:\s*none|visibility\s*:\s*hidden)\s*(?:!important\s*)?(?:;|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex InlineHidden();
    [GeneratedRegex(@"\b(?:news|blog|articles?|insights|resources|related\s+(?:posts|stories)|latest\s+posts)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex EditorialHeading();
    [GeneratedRegex(@"(?:^|[\s_-])(?:news|blog|related-posts|post-card|article-card)(?:$|[\s_-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex EditorialContainerName();
    [GeneratedRegex(@"\b(?:testimonials?|reviews?|(?:client|customer|success)\s+stories|case\s+studies|what\s+(?:our\s+)?(?:clients|customers)\s+say)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex TestimonialHeading();
    [GeneratedRegex(@"(?:^|[\s_-])(?:testimonials?|reviews?|(?:client|customer|success)[\s_-]+stor(?:y|ies)|case[\s_-]+stud(?:y|ies))(?:$|[\s_-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex TestimonialContainerName();
    private static string[] ContactRoutes(IDocument doc, Uri uri)
    {
        var routes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in doc.QuerySelectorAll("a[href]"))
        {
            var href = link.GetAttribute("href")?.Trim() ?? "";
            if (href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                var mailbox = href[7..].Split('?')[0];
                if (System.Net.Mail.MailAddress.TryCreate(mailbox, out var mail) && mail.Address == mailbox
                    && !mailbox.Any(char.IsControl) && !mailbox.Contains('%')) routes.Add("mailto:" + mailbox);
            }
            else if (Uri.TryCreate(uri, href, out var contact) && LeadResearchUrlPolicy.TryGetBusinessUri(contact.AbsoluteUri, out contact)
                && LeadResearchUrlPolicy.Domain(contact!) == LeadResearchUrlPolicy.Domain(uri)
                && (contact!.Segments.Any(s => s.Trim('/').ToLowerInvariant() is "contact" or "contact-us" or "contactus" or "get-in-touch")
                    || LeadDiscovery.Normalize(link.TextContent).ToLowerInvariant() is "contact" or "contact us" or "get in touch")) routes.Add(contact!.AbsoluteUri);
        }
        // Literal visible text only: no scripts, hidden elements, navigation, obfuscation or address generation.
        // Separate leaf elements so an address cannot be invented by joining unrelated DOM fragments.
        var visible = string.Join(" ", doc.Body?.QuerySelectorAll("*")
            .Where(x => x.ChildElementCount == 0 && x.Closest("nav,header,aside,blockquote,[role='navigation']") is null)
            .Take(4096).Select(x => x.TextContent) ?? []);
        visible = visible[..Math.Min(visible.Length, 100000)];
        foreach (Match match in LiteralEmail().Matches(visible).Take(20))
        {
            var value = match.Value;
            if (System.Net.Mail.MailAddress.TryCreate(value, out var mail) && mail.Address == value
                && LeadResearchUrlPolicy.TryGetBusinessUri("https://" + mail.Host + "/", out var mailDomain)
                && LeadResearchUrlPolicy.Domain(mailDomain!) == LeadResearchUrlPolicy.Domain(uri)) routes.Add("mailto:" + value);
        }
        return routes.Take(10).ToArray();
    }
    [GeneratedRegex(@"(?<![A-Za-z0-9._%+@-])[A-Za-z0-9][A-Za-z0-9._%+-]{0,63}@[A-Za-z0-9][A-Za-z0-9.-]{0,252}\.[A-Za-z]{2,63}(?![A-Za-z0-9_@-])", RegexOptions.CultureInvariant, 100)]
    private static partial Regex LiteralEmail();
    private static IEnumerable<JsonElement> Objects(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            yield return node;
            foreach (var property in node.EnumerateObject()) foreach (var child in Objects(property.Value)) yield return child;
        }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var value in node.EnumerateArray()) foreach (var child in Objects(value)) yield return child;
    }
    private static IEnumerable<string> Types(JsonElement node)
    {
        if (!node.TryGetProperty("@type", out var type)) yield break;
        if (type.ValueKind == JsonValueKind.String) yield return type.GetString()!;
        else if (type.ValueKind == JsonValueKind.Array) foreach (var value in type.EnumerateArray()) if (value.ValueKind == JsonValueKind.String) yield return value.GetString()!;
    }
    private static string? String(JsonElement node, string name) => node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool SameBusiness(string? address, Uri page)
        => address is not null && Uri.TryCreate(page, address, out var target) && target.Scheme is "http" or "https"
            && LeadResearchUrlPolicy.TryGetBusinessUri(new UriBuilder(target) { Fragment = "" }.Uri.AbsoluteUri, out var safe)
            && LeadResearchUrlPolicy.Domain(safe!) == LeadResearchUrlPolicy.Domain(page);
    private static bool IsCurrentPage(string? address, Uri page)
        => address is null || Uri.TryCreate(page, address, out var target) && target.Scheme is "http" or "https"
            && target.GetLeftPart(UriPartial.Path).TrimEnd('/') == page.GetLeftPart(UriPartial.Path).TrimEnd('/');
    [GeneratedRegex(@"\b(?:we\s+(?:are|provide|offer|deliver|help|serve|work|speciali[sz]e)|our\s+(?:services|products|solutions|team|company|clients)|I\s+(?:am|provide|offer|help|work|speciali[sz]e))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex FirstParty();
    [GeneratedRegex(@"\b(?:our\s+(?:services|products|solutions|team|company)|about|services|solutions|products|what\s+we\s+do|who\s+we\s+are)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex OwnHeading();
    [GeneratedRegex(@"\b(?:directory|rankings|list\s+of)\b|^(?:top|best|leading)\b.*\b(?:firms|companies|consultants|agencies)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex DirectoryTitle();
    [GeneratedRegex(@"^(?:types\s+of|how\s+to|what\s+is|guide\s+to|the\s+guide\s+to)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex ArticleTitle();
}
