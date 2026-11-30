using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwarmCore.Agent.Marketing;

namespace SwarmCore.Agent.Prospecting;

/// <summary>Business discovery from attributed first-party pages. Public claims are not qualification or consent.</summary>
public sealed class PublicWebCompanyDiscoveryProvider(ILeadDiscoveryWeb web, int contactPagesPerCompany = 0) : IObservedCompanyDiscoveryProvider
{
    public const string CacheSemanticVersion = "public-business-page-evidence.v4";
    public ProspectProviderMetadata Metadata { get; } = new("public-web", "Public business websites",
        ProspectCapability.CompanyDiscovery, "https://search.brave.com/",
        "At most ten total page reads per run, bounded by the requested result limit. An enabled contact-page follow consumes that same allowance. Articles and directories are not business prospects; ambiguous sources need review. Firmographic, technology, funding and identity filters need additional evidence.",
        "lookup", 0, MaxPageSize: 10, SupportedCriteria: ["Query", "Keywords", "ExcludedDomains"],
        RetentionPolicy: "Retain attributed public observations; publication supplies no contact permission.")
        { CacheSemanticVersion = PublicWebCompanyDiscoveryProvider.CacheSemanticVersion };

    public static string SearchQuery(ProspectSearchSpec search)
    {
        var query = search.Query.Trim();
        if (query.Length == 0) query = string.Join(" ", search.Keywords.Concat(search.Industries).Concat(search.Locations)).Trim();
        return query.Length == 0 ? throw new ArgumentException("Enter short public business search terms before running discovery.") : query;
    }

    public Task<ProspectPage<ProspectCompany>> SearchCompaniesAsync(ProspectSearchSpec search,
        string credential, string? cursor = null, CancellationToken ct = default)
        => SearchCompaniesObservedAsync(search, credential, (_, _) => Task.CompletedTask, cursor, ct);

    public async Task<ProspectPage<ProspectCompany>> SearchCompaniesObservedAsync(ProspectSearchSpec search,
        string credential, Func<string, CancellationToken, Task> beforeRead, string? cursor = null, CancellationToken ct = default)
    {
        search.Validate();
        if (contactPagesPerCompany is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(contactPagesPerCompany));
        if (cursor is not null) return new([]);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var query = SearchQuery(search);
        IReadOnlyList<LeadSearchHit> hits;
        try { hits = await web.SearchAsync(query[..Math.Min(query.Length, 4000)], Math.Min(search.Limit, 10), token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Unavailable) { NoExternalEffect = true }; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        { throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Unavailable) { NoExternalEffect = true }; }
        var bounded = hits.Take(Math.Min(search.Limit, 10)).ToArray();
        var results = new List<ProspectCompany>();
        var attempts = new List<ProspectPageAttempt>();
        var read = 0; var failures = 0; var noFit = 0; var contactRead = 0; var contactFailures = 0; var used = 0;
        var allowance = Math.Min(search.Limit, 10);
        var acceptedDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenPages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hit in bounded)
        {
            ct.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Unavailable) { NoExternalEffect = true };
            if (used >= allowance) break;
            if (!LeadResearchUrlPolicy.TryGetBusinessUri(hit.Url, out var anchor)) { failures++; used++; continue; }
            var domain = LeadResearchUrlPolicy.Domain(anchor!);
            if (search.ExcludedDomains.Contains(domain, StringComparer.OrdinalIgnoreCase) || acceptedDomains.Contains(domain)
                || !seenPages.Add(anchor!.AbsoluteUri))
            { attempts.Add(new(anchor!.AbsoluteUri, "Skipped: excluded or already checked")); continue; }
            try { await beforeRead(domain, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Unavailable) { NoExternalEffect = true }; }
            used++;
            LeadPage page;
            try { page = await web.ReadAsync(hit.Url, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Unavailable) { NoExternalEffect = true }; }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { failures++; attempts.Add(new(anchor!.AbsoluteUri, "Could not open this page")); continue; }
            if (!LeadResearchUrlPolicy.TryGetBusinessUri(page.Url, out var returned)
                || LeadResearchUrlPolicy.Domain(returned!) != domain || string.IsNullOrWhiteSpace(page.Text))
            { failures++; attempts.Add(new(anchor!.AbsoluteUri, "Page was empty or moved to another business")); continue; }
            var structure = page.BusinessStructure;
            // Missing/stale classification is not proof of no matching businesses. Preserve uncertainty.
            if (structure is null || structure.SourceUrl != page.Url || structure.TextSha256 != TextHash(page.Text)
                || structure.Kind == LeadBusinessPageKind.Unknown)
            { failures++; attempts.Add(new(anchor!.AbsoluteUri, "Could not confirm this business owns the page")); continue; }
            if (structure.Kind is LeadBusinessPageKind.Article or LeadBusinessPageKind.Directory)
            { read++; noFit++; attempts.Add(new(anchor!.AbsoluteUri, "Article or directory, not a business service page")); continue; }
            var ownQuotes = structure.OwnBusinessQuotes;
            var headingQuotes = structure.MainHeadingQuotes ?? [];
            if (structure.Kind != LeadBusinessPageKind.OwnBusiness || ownQuotes is null || ownQuotes.Length > 8 || headingQuotes.Length > 8
                || ownQuotes.Length + headingQuotes.Length == 0
                || ownQuotes.Concat(headingQuotes).Any(q => string.IsNullOrWhiteSpace(q) || q.Length > 1000
                    || !page.Text.Contains(q, StringComparison.Ordinal)))
            { failures++; attempts.Add(new(anchor!.AbsoluteUri, "Business evidence could not be checked")); continue; }
            read++;
            if (search.Keywords.Any(k => !ownQuotes.Concat(headingQuotes).Any(q => q.Contains(k, StringComparison.OrdinalIgnoreCase))))
            { noFit++; attempts.Add(new(anchor!.AbsoluteUri, "Business description did not match the required terms")); continue; }
            var assertions = new List<ProspectAssertion>
            {
                new("pageTitle", page.Title, Metadata.Id, page.Url, page.RetrievedAtUtc),
                new("description", page.Text[..Math.Min(page.Text.Length, 8000)], Metadata.Id, page.Url, page.RetrievedAtUtc),
                new("sourceTextSha256", structure.TextSha256, Metadata.Id, page.Url, page.RetrievedAtUtc,
                    VerificationStatus: "ObservedFirstPartyPage"),
            };
            if (ownQuotes.Length > 0) assertions.Add(new("ownBusinessSource", string.Join("\n", ownQuotes), Metadata.Id, page.Url, page.RetrievedAtUtc,
                VerificationStatus: "ObservedFirstPartyPage"));
            if (headingQuotes.Length > 0) assertions.Add(new("offeringHeadingSource", string.Join("\n", headingQuotes), Metadata.Id, page.Url, page.RetrievedAtUtc,
                VerificationStatus: "ObservedFirstPartyPage"));
            foreach (var route in page.ContactRoutes.Where(x => x.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)))
                assertions.Add(new("publishedEmail", route[7..], Metadata.Id, page.Url, page.RetrievedAtUtc, VerificationStatus: "Published"));
            if (!assertions.Any(x => x.Field == "publishedEmail") && contactPagesPerCompany == 1 && used < allowance)
            {
                var contactUrl = page.ContactRoutes.FirstOrDefault(value => SameOriginContact(page.Url, value));
                if (contactUrl is not null && seenPages.Add(contactUrl))
                {
                    used++;
                    try
                    {
                        var contact = await web.ReadAsync(contactUrl, token).ConfigureAwait(false);
                        if (!SameOriginContact(page.Url, contact.Url) || string.IsNullOrWhiteSpace(contact.Text))
                        {
                            contactFailures++;
                            attempts.Add(new(contactUrl, "Contact page was empty or moved outside the business site"));
                        }
                        else
                        {
                            contactRead++;
                            var emails = contact.ContactRoutes.Where(x => x.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)).ToArray();
                            attempts.Add(new(contactUrl, emails.Length == 0
                                ? "Read contact page; no published email found" : "Read contact page; published email saved with source"));
                            foreach (var route in emails)
                                assertions.Add(new("publishedEmail", route[7..], Metadata.Id, contact.Url, contact.RetrievedAtUtc, VerificationStatus: "Published"));
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (OperationCanceledException)
                    { throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Unavailable) { NoExternalEffect = true }; }
                    catch (Exception) { contactFailures++; attempts.Add(new(contactUrl, "Could not open this contact page")); }
                }
            }
            results.Add(new ProspectCompany { ProviderId = Metadata.Id, Domain = domain, Name = domain, Website = page.Url,
                Assertions = assertions.ToArray() });
            acceptedDomains.Add(domain);
            attempts.Add(new(anchor!.AbsoluteUri, "Saved business with source evidence"));
        }
        ct.ThrowIfCancellationRequested();
        if (deadline.IsCancellationRequested) throw new ProspectProviderException(Metadata.Id, ProspectProviderError.Unavailable) { NoExternalEffect = true };
        return new(results) { DiscoveryCoverage = new(bounded.Length, read, failures, noFit)
            { ContactPagesRead = contactRead, ContactReadFailures = contactFailures, Attempts = attempts.ToArray() } };
    }

    private static bool SameOriginContact(string source, string candidate)
        => LeadResearchUrlPolicy.TryGetBusinessUri(source, out var origin)
            && LeadResearchUrlPolicy.TryGetBusinessUri(candidate, out var destination)
            && origin!.Scheme == destination!.Scheme && origin.IdnHost == destination.IdnHost && origin.Port == destination.Port
            && origin.AbsoluteUri != destination.AbsoluteUri;

    public static string TextHash(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(LeadDiscovery.Normalize(text))));
}
