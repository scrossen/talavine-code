namespace SwarmCore.Agent.Marketing;

/// <summary>Readback gate for new email jobs. Public research alone is not a saved contact or an outreach grant.</summary>
public static class MarketingBuyerCompletionPolicy
{
    public static void RequireReadyContacts(MarketingCampaignBuyers buyers)
    {
        if (buyers.Status is not ("Completed" or "CompletedWithIssues") || buyers.Items is null || buyers.Items.Length > 5
            || buyers.Items.Any(x => x is null || x.PublishedEmails is null || x.PublishedEmails.Length > 20))
            throw new InvalidOperationException("Complete and check this batch's buyer research before calling it ready.");
        if (buyers.Items.Length == 0) return; // The separate research receipt must prove this is a genuine bounded zero result.
        var routable = buyers.Items.Where(x => x.PublishedEmails.Length > 0).ToArray();
        if (routable.Length == 0)
            throw new InvalidOperationException("The researched businesses have no checked email route yet. Find a published business contact before calling the email batch ready.");
        if (routable.Any(x => x.ContactId is not > 0 || x.TaskId is not > 0 || x.CaseId is null
            || string.IsNullOrWhiteSpace(x.SavedEmail) || !x.PublishedEmails.Contains(x.SavedEmail, StringComparer.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Save the checked buyers as canonical contacts with owned follow-ups, then read them back before calling this email batch ready.");
    }
}
