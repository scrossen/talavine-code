namespace SwarmCore.Agent.Prospecting;

public sealed record ProspectFieldLookup(string Operation, int PersonIndex = -1);

/// <summary>Reusable field-level stopping conditions. Hosts supply provider ordering, durable
/// claims, authorization, cache, budgets and exact response reconciliation.</summary>
public static class ProspectWaterfallPolicy
{
    public static IReadOnlyList<ProspectFieldLookup> Needed(ProspectCompany company,
        ProspectCapability capabilities, string operation, string? providerId = null)
    {
        if (operation is not ("Enrich" or "Refresh" or "VerifyEmails"))
            throw new ArgumentException("Choose enrichment, refresh or email verification.");
        var fields = new List<ProspectFieldLookup>();
        bool Has(ProspectCapability capability) => capabilities.HasFlag(capability);
        if (operation == "VerifyEmails")
        {
            if (Has(ProspectCapability.EmailVerification))
                for (var index = 0; index < company.People.Length; index++)
                    if (company.People[index].Email is not null && !ProspectEmailStatus.IsVerified(company.People[index].EmailStatus))
                        fields.Add(new("VerifyEmails", index));
            return fields;
        }
        if (Has(ProspectCapability.CompanyEnrichment)
            && (operation == "Refresh" || company.Industry is null || company.Employees is null)) fields.Add(new("Company"));
        if (Has(ProspectCapability.PersonDiscovery) && company.People.Length < 100
            && (operation == "Refresh" || company.People.Length == 0)) fields.Add(new("People"));
        if (Has(ProspectCapability.PersonEnrichment))
            for (var index = 0; index < company.PendingPeople.Length; index++)
            {
                var pending = company.PendingPeople[index];
                var sameProviderId = !string.IsNullOrWhiteSpace(pending.ProviderRecordId)
                    && pending.ProviderId == providerId;
                var hasProfile = !string.IsNullOrWhiteSpace(pending.LinkedInUrl);
                if (!sameProviderId && !hasProfile) continue;
                var resolved = company.People.Any(person =>
                    !string.IsNullOrWhiteSpace(pending.ProviderRecordId) && person.ProviderId == pending.ProviderId && person.ProviderRecordId == pending.ProviderRecordId
                    || hasProfile && string.Equals(person.LinkedInUrl?.TrimEnd('/'), pending.LinkedInUrl!.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
                if (!resolved) fields.Add(new("Person", index));
            }
        if (Has(ProspectCapability.EmailDiscovery))
            for (var index = 0; index < company.People.Length; index++)
                if (company.People[index].Email is null && company.People[index].FirstName is not null && company.People[index].LastName is not null)
                    fields.Add(new("Email", index));
        if (Has(ProspectCapability.Technologies) && (operation == "Refresh" || company.Technologies.Length == 0)) fields.Add(new("Technologies"));
        return fields;
    }
}
