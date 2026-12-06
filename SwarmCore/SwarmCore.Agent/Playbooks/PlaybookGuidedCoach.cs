using SwarmCore.Abstractions.Security;
using SwarmCore.Agent.Outreach;

namespace SwarmCore.Agent.Playbooks;

/// <summary>
/// A validated external console/provider link opened in a new browser tab during guided setup
/// (e.g., registrar domain search, DNS panel, Google Workspace / Microsoft 365 admin, or Stripe Dashboard).
/// Only strict <c>https://</c> URLs without userinfo are emitted.
/// </summary>
public sealed record PlaybookExternalLink(
    string Label,
    string Url,
    string? Description = null,
    bool IsPrimary = false);

/// <summary>
/// A credential-free, 1-click copyable field value shown alongside plain-language placement guidance
/// (for example a suggested lookalike domain, DNS Host/Value, IMAP/SMTP host, or webhook URL).
/// Never carries passwords, API keys, or signing secrets.
/// </summary>
public sealed record PlaybookCopyChip(
    string Label,
    string Value,
    string? WhereToPaste = null);

/// <summary>
/// A single live workspace verification check displayed as a pass/attention checklist item inside the wizard.
/// </summary>
public sealed record PlaybookCheckItem(
    string Label,
    bool Passed,
    string Detail);

/// <summary>
/// Provider-aware, step-by-step interactive wizard guidance modeled on Talavine's guided account setup:
/// tells the user what is already verified, opens exact provider URLs, provides 1-click non-secret copy chips,
/// and supports automatic step advancement once all checks pass.
/// </summary>
public sealed record PlaybookGuidedCoach(
    string Headline,
    string WhatToDoNow,
    IReadOnlyList<string> NumberedInstructions,
    IReadOnlyList<PlaybookExternalLink> ExternalLinks,
    IReadOnlyList<PlaybookCopyChip> CopyChips,
    IReadOnlyList<PlaybookCheckItem> Checks,
    string CheckButtonLabel = "Check & advance",
    bool CanAutoAdvance = true);

/// <summary>
/// Per-domain live posture snapshot passed to <see cref="PlaybookGuidedCoachBuilder.ForOutreachDnsStep"/>.
/// </summary>
public sealed record OutreachDomainCoachStatus(
    string Domain,
    string ProviderLabel,
    bool MxOk,
    bool SpfOk,
    bool DkimOk,
    bool DmarcOk,
    bool RedirectOk,
    IReadOnlyList<RecommendedDnsRecord> RecommendedRecords);

/// <summary>
/// Builds clean, generic, secret-free <see cref="PlaybookGuidedCoach"/> coaching packets for any tenant workspace.
/// Zero hardcoded customer/brand/domain strings.
/// </summary>
public static class PlaybookGuidedCoachBuilder
{
    public static bool TryValidateSafeExternalUrl(string? url, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(url))
            return false;

        var trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || uri.UserInfo.Length > 0
            || uri.IsLoopback
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        normalized = uri.AbsoluteUri;
        return true;
    }

    public static bool IsSafeNonSecretValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        if (CredentialPatterns.Describe(value) is not null
            || CredentialPatterns.ContainsSourceCredentialLiteral(value)
            || value.Contains("whsec_", StringComparison.OrdinalIgnoreCase)
            || value.Contains("vk_", StringComparison.OrdinalIgnoreCase)
            || value.Contains("sk_live_", StringComparison.OrdinalIgnoreCase)
            || value.Contains("sk_test_", StringComparison.OrdinalIgnoreCase)
            || value.Contains("rk_live_", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static void AddSafeLink(
        List<PlaybookExternalLink> list,
        string label,
        string url,
        string? description = null,
        bool isPrimary = false)
    {
        if (string.IsNullOrWhiteSpace(label) || !TryValidateSafeExternalUrl(url, out var cleanUrl))
            return;
        list.Add(new PlaybookExternalLink(label.Trim(), cleanUrl, description?.Trim(), isPrimary));
    }

    private static void AddSafeChip(
        List<PlaybookCopyChip> list,
        string label,
        string? value,
        string? whereToPaste = null)
    {
        if (string.IsNullOrWhiteSpace(label) || !IsSafeNonSecretValue(value))
            return;
        list.Add(new PlaybookCopyChip(label.Trim(), value!.Trim(), whereToPaste?.Trim()));
    }

    public static PlaybookGuidedCoach ForOutreachDomainsStep(
        string? primaryDomain,
        IReadOnlyList<string> suggestedLookalikes,
        IReadOnlyList<string> savedSecondaryDomains)
    {
        var hasPrimary = !string.IsNullOrWhiteSpace(primaryDomain);
        var hasSecondary = savedSecondaryDomains.Count > 0;
        var cleanPrimary = primaryDomain?.Trim();
        var topSuggestion = suggestedLookalikes.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
                            ?? (hasPrimary ? $"get{cleanPrimary}" : "getyourcompany.com");

        var checks = new List<PlaybookCheckItem>
        {
            new(
                "Primary business domain shielded",
                hasPrimary,
                hasPrimary
                    ? $"{cleanPrimary} is protected and blocked from cold outreach."
                    : "Enter your main website domain below so CRM never sends cold mail from it."),
            new(
                "Dedicated secondary lookalike domain(s) added",
                hasSecondary,
                hasSecondary
                    ? $"{savedSecondaryDomains.Count} domain(s): {string.Join(", ", savedSecondaryDomains)}"
                    : "Register 1–3 inexpensive .com lookalike domains and add them below.")
        };

        var links = new List<PlaybookExternalLink>();
        var escapedTop = Uri.EscapeDataString(topSuggestion);
        AddSafeLink(links, $"Search '{topSuggestion}' on Porkbun", $"https://porkbun.com/checkout/search?q={escapedTop}", "Often ~$10–$12/yr with WHOIS privacy included.", isPrimary: !hasSecondary);
        AddSafeLink(links, $"Search '{topSuggestion}' on Namecheap", $"https://www.namecheap.com/domains/registration/results/?domain={escapedTop}", "Quick domain registration & easy DNS editor.");
        AddSafeLink(links, "Cloudflare Domains (at-cost)", "https://dash.cloudflare.com/", "Wholesale renewal pricing + instant DNS management.");
        AddSafeLink(links, "SmarterASP.NET Control Panel", "https://member.smarterasp.net/", "Attach newly registered domains to hosting & set NS to ns1/ns2/ns3.site4now.net.");

        var chips = new List<PlaybookCopyChip>();
        for (var i = 0; i < Math.Min(3, suggestedLookalikes.Count); i++)
        {
            var s = suggestedLookalikes[i];
            AddSafeChip(chips, $"Lookalike #{i + 1}", s, "Register at Porkbun/Namecheap/Cloudflare, then paste into Secondary outreach domains below.");
        }
        AddSafeChip(chips, "SmarterASP Nameservers", "ns1.site4now.net, ns2.site4now.net, ns3.site4now.net", "Optional: point registrar nameservers here if hosting outreach domains on SmarterASP.NET.");

        var instructions = new List<string>
        {
            hasPrimary
                ? $"Your main domain ({cleanPrimary}) is already shielded from cold email."
                : "Enter your main company domain (the one you use for normal client email and invoices) so CRM protects it.",
            $"Open one of the registrar buttons below to register 1–3 separate lookalike domains (for example {topSuggestion}).",
            "After buying the domains, paste them comma-separated into the Secondary outreach domains box below.",
            "Click 'Save, check & advance' to register them and move straight to DNS & 301 redirect setup."
        };

        var headline = hasPrimary && hasSecondary
            ? "Primary domain shielded & secondary lookalike domains registered"
            : hasPrimary
                ? $"Pick and register 1–3 secondary lookalike domains (keeping {cleanPrimary} safe)"
                : "Shield your main domain and add 1–3 lookalike sending domains";

        var whatToDo = hasPrimary && hasSecondary
            ? "Step 1 checks pass — click Check & advance or inspect Step 2."
            : hasPrimary
                ? "Buy 1–3 lookalike domains at your registrar, paste them below, and click Save, check & advance."
                : "Confirm your main domain and add 1–3 lookalike domains below.";

        return new PlaybookGuidedCoach(
            Headline: headline,
            WhatToDoNow: whatToDo,
            NumberedInstructions: instructions,
            ExternalLinks: links,
            CopyChips: chips,
            Checks: checks,
            CheckButtonLabel: "Save, check & advance",
            CanAutoAdvance: true);
    }

    public static PlaybookGuidedCoach ForOutreachDnsStep(
        string primaryDomain,
        IReadOnlyList<OutreachDomainCoachStatus> domains)
    {
        var cleanPrimary = string.IsNullOrWhiteSpace(primaryDomain) ? "yourcompany.com" : primaryDomain.Trim();
        var checks = new List<PlaybookCheckItem>();
        var chips = new List<PlaybookCopyChip>();

        foreach (var d in domains)
        {
            var allOk = d.MxOk && d.SpfOk && d.DkimOk && d.DmarcOk && d.RedirectOk;
            checks.Add(new PlaybookCheckItem(
                $"{d.Domain} ({d.ProviderLabel})",
                allOk,
                allOk
                    ? "MX, SPF, DKIM, DMARC, and 301 redirect verified live."
                    : $"MX:{Flag(d.MxOk)} · SPF:{Flag(d.SpfOk)} · DKIM:{Flag(d.DkimOk)} · DMARC:{Flag(d.DmarcOk)} · 301->{cleanPrimary}:{Flag(d.RedirectOk)}"));

            foreach (var rec in d.RecommendedRecords.Take(4))
            {
                var copyValue = rec.RecordType.Contains("Redirect", StringComparison.OrdinalIgnoreCase)
                    ? rec.Value
                    : rec.Value;
                if (IsSafeNonSecretValue(copyValue) && !copyValue.StartsWith("Generate your ", StringComparison.OrdinalIgnoreCase) && !copyValue.StartsWith("Publish ", StringComparison.OrdinalIgnoreCase))
                {
                    AddSafeChip(
                        chips,
                        $"{d.Domain} {rec.RecordType} ({rec.HostName})",
                        copyValue,
                        $"{rec.Purpose} Host: {rec.HostName}");
                }
            }
        }

        if (checks.Count == 0)
        {
            checks.Add(new PlaybookCheckItem(
                "Secondary domain registered",
                false,
                "Complete Step 1 first so CRM knows which domains need SPF, DKIM, DMARC, and 301 redirect checks."));
        }

        var links = new List<PlaybookExternalLink>();
        AddSafeLink(links, "Open Cloudflare DNS", "https://dash.cloudflare.com/", "Select your secondary domain -> DNS -> Records.", isPrimary: true);
        AddSafeLink(links, "Open Porkbun DNS", "https://porkbun.com/account/domainsSpeedy", "Click DNS next to your secondary domain -> Edit.");
        AddSafeLink(links, "Open Namecheap Domain List", "https://ap.www.namecheap.com/domains/list/", "Manage -> Advanced DNS.");
        AddSafeLink(links, "Open SmarterASP.NET Control Panel", "https://member.smarterasp.net/", "Manage DNS / Free SSL for hosted domains.");

        var instructions = new List<string>
        {
            "Open the DNS dashboard for each secondary lookalike domain (Cloudflare, Porkbun, Namecheap, or SmarterASP.NET).",
            "Add your mail provider's MX record, then copy-paste the TXT SPF and TXT _dmarc chips below.",
            "Enable 2048-bit DKIM signing in Google Workspace Admin or Microsoft 365 Defender and publish that DKIM record in DNS.",
            $"Set a 301 HTTPS redirect from each secondary domain straight to https://{cleanPrimary}/ so anyone checking the domain lands on your real site.",
            "Click 'Check DNS & advance' — CRM tests live DNS and 301 redirects automatically."
        };

        return new PlaybookGuidedCoach(
            Headline: "Verify MX, SPF, DKIM, DMARC & 301 redirects",
            WhatToDoNow: domains.Count == 0
                ? "Add at least one secondary domain in Step 1 first."
                : "Copy the DNS records below into your domain host, then click Check DNS & advance.",
            NumberedInstructions: instructions,
            ExternalLinks: links,
            CopyChips: chips,
            Checks: checks,
            CheckButtonLabel: "Check DNS & advance",
            CanAutoAdvance: true);
    }

    public static PlaybookGuidedCoach ForOutreachMailboxesStep(
        IReadOnlyList<string> secondaryDomains,
        int connectedCount,
        int authenticatedCount,
        string coldOutreachUrl)
    {
        var checks = new List<PlaybookCheckItem>
        {
            new("Sending mailboxes added", connectedCount > 0, connectedCount > 0 ? $"{connectedCount} mailbox(es) saved." : "Add 2–3 mailboxes per secondary domain (never your main domain)."),
            new("SMTP/IMAP credentials tested", authenticatedCount > 0, authenticatedCount > 0 ? $"{authenticatedCount} mailbox(es) passed live login." : "Enter each mailbox app password in Cold Outreach (/business/outreach) and test login.")
        };

        var links = new List<PlaybookExternalLink>();
        AddSafeLink(links, "Open Cold Outreach Mailbox Vault", coldOutreachUrl, "Paste mailbox addresses & app passwords directly into the encrypted vault.", isPrimary: true);
        AddSafeLink(links, "Google Workspace Admin", "https://admin.google.com/", "Create 2–3 mailboxes per secondary domain under Directory -> Users.");
        AddSafeLink(links, "Google App Passwords", "https://myaccount.google.com/apppasswords", "Turn on 2-Step Verification per mailbox, then create a 16-character App Password.");
        AddSafeLink(links, "Microsoft 365 Admin Center", "https://admin.microsoft.com/", "Create mailboxes and enable Authenticated SMTP per user.");

        var chips = new List<PlaybookCopyChip>
        {
            new("Google IMAP host & port", "imap.gmail.com:993", "Already pre-selected when you choose Google Workspace in Cold Outreach."),
            new("Google SMTP host & port", "smtp.gmail.com:587", "Already pre-selected when you choose Google Workspace in Cold Outreach."),
            new("Microsoft 365 IMAP & SMTP", "outlook.office365.com:993 / smtp.office365.com:587", "Auto-filled when you choose Microsoft 365.")
        };
        foreach (var d in secondaryDomains.Take(2))
        {
            AddSafeChip(chips, $"Example mailbox ({d})", $"hello@{d}", "Sample first sender address on this secondary domain.");
        }

        var instructions = new List<string>
        {
            "Create 2–3 real mailboxes on each secondary domain in Google Workspace or Microsoft 365 (keep daily volume at 25–30/day per inbox).",
            "Generate an App Password for each Google Workspace mailbox (or enable Authenticated SMTP on Microsoft 365).",
            "Open the encrypted mailbox vault in Cold Outreach (/business/outreach) — never paste passwords into chat — save each mailbox and click Test Connection.",
            "Come back here and click 'Test mailboxes & advance' to verify live authentication."
        };

        return new PlaybookGuidedCoach(
            Headline: "Connect & test secondary-domain sending mailboxes",
            WhatToDoNow: authenticatedCount > 0
                ? "Authenticated sending mailbox verified — ready to advance."
                : "Create mailboxes on your secondary domain, save their app passwords in the encrypted vault, then click Test mailboxes & advance.",
            NumberedInstructions: instructions,
            ExternalLinks: links,
            CopyChips: chips,
            Checks: checks,
            CheckButtonLabel: "Test mailboxes & advance",
            CanAutoAdvance: true);
    }

    public static PlaybookGuidedCoach ForOutreachWarmupStep(
        int authenticatedCount,
        int warmupDay,
        int requiredWarmupDays,
        bool warmupDone,
        bool needsVerifier,
        IReadOnlyList<string> configuredVerifiers,
        string dataProvidersUrl)
    {
        var checks = new List<PlaybookCheckItem>
        {
            new(
                $"Peer inbox warmup ({requiredWarmupDays} days)",
                warmupDone,
                warmupDone
                    ? $"Completed {requiredWarmupDays}-day warmup ramp."
                    : authenticatedCount > 0
                        ? $"Warmup active: Day {Math.Max(1, warmupDay)} of {requiredWarmupDays}. You can draft your campaign in Step 5 while warmup runs."
                        : $"Requires an authenticated mailbox in Step 3 before starting the {requiredWarmupDays}-day ramp."),
            new(
                "Email hygiene verifier key",
                !needsVerifier,
                !needsVerifier
                    ? (configuredVerifiers.Count > 0 ? $"Verifier active: {string.Join(", ", configuredVerifiers)}" : "Third-party verifier check satisfied.")
                    : "Save a MillionVerifier, ZeroBounce, or Hunter key in Data Providers to keep bounce rate under 2%.")
        };

        var links = new List<PlaybookExternalLink>();
        AddSafeLink(links, "Open CRM Data Providers Vault", dataProvidersUrl, "Paste your email-verifier API key securely (never in chat).", isPrimary: needsVerifier);
        AddSafeLink(links, "MillionVerifier (Email Hygiene)", "https://www.millionverifier.com/", "Low-cost bounce verification (~$3 per 1,000 leads).");
        AddSafeLink(links, "ZeroBounce", "https://www.zerobounce.net/", "Alternative bulk email verifier.");
        AddSafeLink(links, "Hunter Email Verifier", "https://hunter.io/email-verifier", "Verify business addresses before queueing outreach.");

        var instructions = new List<string>
        {
            "Keep peer warmup running so every new sending inbox builds sender reputation gradually over 14–21 days.",
            needsVerifier
                ? "Create an API key in MillionVerifier, ZeroBounce, or Hunter and save it in CRM Data Providers (using the button below)."
                : "Your email-verification gate is satisfied.",
            "Click 'Check warmup & advance' — if warmup is still counting up to Day 14, click Step 5 above to prepare your plain-text sequence right away."
        };

        return new PlaybookGuidedCoach(
            Headline: "Warm up inboxes (14–21 days) & enable bounce protection",
            WhatToDoNow: warmupDone && !needsVerifier
                ? "Warmup and verification gates passed — click Check & advance."
                : needsVerifier
                    ? "Save your email-verifier API key in Data Providers while warmup runs."
                    : $"Warmup is on Day {Math.Max(1, warmupDay)} of {requiredWarmupDays}. Feel free to jump to Step 5 to draft your sequence.",
            NumberedInstructions: instructions,
            ExternalLinks: links,
            CopyChips: [],
            Checks: checks,
            CheckButtonLabel: "Check warmup & advance",
            CanAutoAdvance: true);
    }

    public static PlaybookGuidedCoach ForOutreachCampaignStep(bool hasCampaign, string? campaignName, int stepCount)
    {
        var checks = new List<PlaybookCheckItem>
        {
            new(
                "Review-first plain-text sequence saved",
                hasCampaign,
                hasCampaign
                    ? $"'{campaignName}' has {stepCount} plain-text step(s) saved safely in Review mode."
                    : "No plain-text sequence drafted yet — fill in audience + pain point below.")
        };

        var instructions = new List<string>
        {
            "Review or adjust the pre-filled Campaign name, Target audience, and Core customer pain point below.",
            "CRM generates a 3-step plain-text sequence (<75 words per email, no HTML or tracking pixels) saved in Review mode so nothing sends without approval.",
            "Click 'Draft sequence & advance' to generate and move directly to lead import & verification."
        };

        return new PlaybookGuidedCoach(
            Headline: "Draft a 3-step plain-text sequence in Review mode",
            WhatToDoNow: hasCampaign
                ? "Plain-text sequence saved in Review — click Check & advance."
                : "Describe who you are writing to and their main problem, then click Draft sequence & advance.",
            NumberedInstructions: instructions,
            ExternalLinks: [],
            CopyChips: [],
            Checks: checks,
            CheckButtonLabel: "Draft sequence & advance",
            CanAutoAdvance: true);
    }

    public static PlaybookGuidedCoach ForOutreachLeadsBatchStep(
        bool hasCampaign,
        bool hasReadyLeads,
        int readyCount,
        int preparedCount,
        string coldOutreachUrl)
    {
        var checks = new List<PlaybookCheckItem>
        {
            new("Plain-text campaign exists", hasCampaign, hasCampaign ? "Campaign ready for lead import." : "Draft your sequence in Step 5 first."),
            new("Verified leads & Review batch queued", hasReadyLeads, hasReadyLeads ? $"{readyCount} ready lead(s), {preparedCount} draft(s) queued for Review." : "Import researched CRM prospects or paste CSV rows below.")
        };

        var links = new List<PlaybookExternalLink>();
        AddSafeLink(links, "Review & Approve Queue in Cold Outreach", coldOutreachUrl, "Inspect every drafted message and approve sends safely.", isPrimary: hasReadyLeads);

        var chips = new List<PlaybookCopyChip>
        {
            new("CSV column header format", "email,first_name,last_name,company_name,pain_point", "Optional CSV header if importing a spreadsheet instead of CRM prospects.")
        };

        var instructions = new List<string>
        {
            "Choose whether to pull existing researched prospects from CRM and/or paste optional CSV rows.",
            "Click 'Verify leads & prepare Review batch' — CRM automatically screens out disposable, catch-all, role, and suppressed emails.",
            "Open the Review queue to approve your first batch with one click."
        };

        return new PlaybookGuidedCoach(
            Headline: "Import leads, run bounce hygiene & queue your first Review batch",
            WhatToDoNow: hasReadyLeads
                ? "Verified leads are ready in your Review queue."
                : "Choose your lead source below and click Verify leads & prepare Review batch.",
            NumberedInstructions: instructions,
            ExternalLinks: links,
            CopyChips: chips,
            Checks: checks,
            CheckButtonLabel: "Verify leads & prepare batch",
            CanAutoAdvance: true);
    }

    public static PlaybookGuidedCoach ForWebsiteStorefrontStep(
        string stepId,
        bool completed,
        int activeSkuCount,
        bool hasLeadForm,
        bool hasSupportForm,
        bool stripeConfigured,
        string? stripeWebhookUrl,
        string? catalogFeedUrl,
        string? leadSnippet,
        string? supportSnippet,
        string? settingsWebsiteUrl,
        string? catalogPageUrl)
    {
        var links = new List<PlaybookExternalLink>();
        var chips = new List<PlaybookCopyChip>();
        var checks = new List<PlaybookCheckItem>();
        var instructions = new List<string>();
        string headline;
        string whatToDo;
        string buttonLabel;

        switch (stepId)
        {
            case "commercial-catalog":
                headline = "Publish your first product, service, or plan SKU";
                whatToDo = completed
                    ? $"{activeSkuCount} active SKU(s) already published."
                    : "Enter your first SKU code, name, and price below, then click Save, check & advance.";
                checks.Add(new("Active commercial SKU published", completed, completed ? $"{activeSkuCount} SKU(s) live in catalog." : "Add your first offering so orders and quotes share one price list."));
                instructions.Add("Fill in a short SKU code (e.g. STARTER-MO), public name, and price.");
                instructions.Add("Click 'Save, check & advance' to publish the SKU and unlock website forms.");
                AddSafeLink(links, "Open Product Catalog", catalogPageUrl ?? string.Empty, "Add or edit additional SKUs anytime.");
                buttonLabel = "Save SKU & advance";
                break;

            case "website-forms":
                headline = "Enable Website Lead & Support Intake Forms";
                whatToDo = completed
                    ? "Lead Inquiry and Support Ticket forms are live."
                    : "Click Enable forms & advance to create both forms and generate ready-to-paste embeds.";
                checks.Add(new("Lead inquiry form enabled", hasLeadForm, hasLeadForm ? "Captures inquiries into contacts & deals." : "Will be created automatically when you click below."));
                checks.Add(new("Support ticket form enabled", hasSupportForm, hasSupportForm ? "Includes live FAQ deflection + auto-draft replies." : "Will be created automatically when you click below."));
                instructions.Add("Optional: enter your main website origin (or leave blank to embed anywhere).");
                instructions.Add("Click 'Enable forms & advance' — CRM generates both embeddable forms immediately.");
                buttonLabel = "Enable forms & advance";
                break;

            case "stripe-checkout-webhook":
                headline = "Connect Stripe Checkout Webhook into CRM";
                whatToDo = completed
                    ? "Stripe webhook signing secret is verified."
                    : "Copy your workspace webhook URL into Stripe Dashboard, then paste the whsec_ secret into CRM Website Settings.";
                checks.Add(new("Stripe webhook signing secret saved", stripeConfigured, stripeConfigured ? "Paid Stripe orders and refunds sync into CRM automatically." : "Awaiting your whsec_ signing secret in Website Settings."));
                AddSafeLink(links, "Open Stripe Webhooks Dashboard", "https://dashboard.stripe.com/webhooks", "Add endpoint -> paste URL chip -> copy Signing secret (whsec_...).", isPrimary: !completed);
                AddSafeLink(links, "Open Encrypted Vault (Website Settings)", settingsWebsiteUrl ?? string.Empty, "Paste your whsec_... signing secret here — never in chat.", isPrimary: false);
                AddSafeChip(chips, "Stripe Webhook URL", stripeWebhookUrl, "Stripe Dashboard -> Developers -> Webhooks -> Endpoint URL");
                AddSafeChip(chips, "Stripe Events to Select", "checkout.session.completed, checkout.session.async_payment_succeeded, invoice.paid, customer.subscription.deleted, charge.refunded", "Select all 5 events in Stripe.");
                instructions.Add("Copy the Stripe Webhook URL chip below and open Stripe Webhooks Dashboard.");
                instructions.Add("Create an endpoint selecting the 5 checkout/invoice/subscription/refund events and reveal its Signing secret (whsec_...).");
                instructions.Add("Open Website Settings in CRM and paste that whsec_... secret into the encrypted vault, then click 'Check Stripe & advance'.");
                buttonLabel = "Check Stripe & advance";
                break;

            default:
                headline = "Embed forms & catalog feed on your public website";
                whatToDo = completed
                    ? "Storefront integration verified and live."
                    : "Copy the form embed snippets and catalog URL into your website, then click Confirm embed & finish.";
                checks.Add(new("Catalog + Forms live", activeSkuCount > 0 && hasLeadForm && hasSupportForm, $"{activeSkuCount} SKU(s); Lead form: {(hasLeadForm ? "OK" : "Missing")}; Support form: {(hasSupportForm ? "OK" : "Missing")}."));
                checks.Add(new("Storefront handoff confirmed", completed, completed ? "Verified end-to-end." : "Paste snippets into your site (or let Talavine Code update your site repo)."));
                AddSafeChip(chips, "Lead Form HTML Embed", leadSnippet, "Paste on your Contact / Consulting / Pricing page.");
                AddSafeChip(chips, "Support Form HTML Embed", supportSnippet, "Paste on your Support / Help page (includes live KB search).");
                AddSafeChip(chips, "Public Catalog JSON Feed", catalogFeedUrl, "Use on pricing pages or storefront apps.");
                instructions.Add("Copy the Lead Inquiry and Support Form embed snippets below into your website pages (or hand them to Talavine Code).");
                instructions.Add("Click 'Confirm & finish' to mark your storefront playbook operational.");
                buttonLabel = "Confirm & advance";
                break;
        }

        return new PlaybookGuidedCoach(
            Headline: headline,
            WhatToDoNow: whatToDo,
            NumberedInstructions: instructions,
            ExternalLinks: links,
            CopyChips: chips,
            Checks: checks,
            CheckButtonLabel: buttonLabel,
            CanAutoAdvance: true);
    }

    public static PlaybookGuidedCoach ForCustomerSupportStep(
        string stepId,
        bool completed,
        int publishedKbCount,
        bool supportFormEnabled,
        bool mailboxOrWebOnlyReady,
        string? supportSnippet,
        string? kbPageUrl,
        string? agentsUrl,
        string? websiteSettingsUrl)
    {
        var links = new List<PlaybookExternalLink>();
        var chips = new List<PlaybookCopyChip>();
        var checks = new List<PlaybookCheckItem>();
        var instructions = new List<string>();
        string headline;
        string whatToDo;
        string buttonLabel;

        switch (stepId)
        {
            case "published-help-articles":
                headline = "Publish customer-visible FAQ articles";
                whatToDo = completed
                    ? $"{publishedKbCount} help article(s) published for instant ticket deflection."
                    : "Enter one common customer question and factual answer below, then click Publish & advance.";
                checks.Add(new("Published customer FAQ articles", completed, completed ? $"{publishedKbCount} live article(s)." : "At least 1 FAQ article powers self-service search and grounded ticket drafts."));
                AddSafeLink(links, "Open Knowledge Base", kbPageUrl ?? string.Empty, "Add more articles anytime.");
                instructions.Add("Enter the top question customers ask and a short, accurate answer.");
                instructions.Add("Click 'Publish article & advance' to go live immediately.");
                buttonLabel = "Publish article & advance";
                break;

            case "support-intake-form":
                headline = "Enable KB-deflecting Support Form";
                whatToDo = completed
                    ? "Support form is live with automatic article search and draft replies."
                    : "Click Enable form & advance to turn on your support form with instant help-article search.";
                checks.Add(new("SupportTicket form with KB deflection", completed, completed ? "Active." : "Visitors search FAQs while typing, and new tickets draft source-grounded replies."));
                AddSafeChip(chips, "Support Form Embed HTML", supportSnippet, "Paste on your website Support page.");
                AddSafeLink(links, "Website Settings", websiteSettingsUrl ?? string.Empty, "Manage website forms.");
                instructions.Add("Click 'Enable form & advance' to create or enable your support form.");
                instructions.Add("Optionally copy the HTML snippet to embed it on your site.");
                buttonLabel = "Enable form & advance";
                break;

            case "support-mailbox":
                headline = "Choose Support Email vs. Web-Form Intake";
                whatToDo = completed
                    ? "Support intake channel verified."
                    : "Connect your shared support@ mailbox in Agents (/agents), or use web-form-only intake if tickets come from your site.";
                checks.Add(new("Support intake channel configured", completed, completed ? "Configured and active." : "Connect an email mailbox in Agents, or confirm web-form-only intake."));
                AddSafeLink(links, "Open CRM Agents Vault", agentsUrl ?? string.Empty, "Connect support@ via Google OAuth or IMAP/SMTP password (never in chat).", isPrimary: !completed);
                instructions.Add("To poll a shared support@ mailbox automatically, open CRM Agents and connect your support agent via Gmail/Microsoft OAuth or IMAP/SMTP.");
                instructions.Add("Once connected (or if you prefer website-form tickets for now), click Check & advance.");
                buttonLabel = "Check intake & advance";
                break;

            default:
                headline = "Verify grounded draft-first ticket replies";
                whatToDo = completed
                    ? "Customer support desk is 100% operational."
                    : "Finish Steps 1 & 2 first so replies stay grounded in published help articles.";
                checks.Add(new("Help articles published", publishedKbCount > 0, $"{publishedKbCount} published article(s)."));
                checks.Add(new("Deflecting support form active", supportFormEnabled, supportFormEnabled ? "Active with grounded drafts." : "Enable in Step 2."));
                checks.Add(new("Intake channel active", mailboxOrWebOnlyReady, mailboxOrWebOnlyReady ? "Ready." : "Confirm in Step 3."));
                instructions.Add("Click 'Verify & finish' to confirm grounded draft-first support replies are active.");
                buttonLabel = "Verify & finish";
                break;
        }

        return new PlaybookGuidedCoach(
            Headline: headline,
            WhatToDoNow: whatToDo,
            NumberedInstructions: instructions,
            ExternalLinks: links,
            CopyChips: chips,
            Checks: checks,
            CheckButtonLabel: buttonLabel,
            CanAutoAdvance: true);
    }

    public static PlaybookGuidedCoach ForGenericStep(
        PlaybookStepDefinition step,
        PlaybookStepStatus status,
        string liveEvidenceSummary,
        string? nextActionPrompt,
        string? inspectionUrl = null)
    {
        ArgumentNullException.ThrowIfNull(step);
        var passed = status == PlaybookStepStatus.Completed;
        var links = new List<PlaybookExternalLink>();
        if (!string.IsNullOrWhiteSpace(inspectionUrl))
            AddSafeLink(links, "Open workspace screen", inspectionUrl, step.PlainSummary, isPrimary: !passed);

        var checks = new List<PlaybookCheckItem>
        {
            new(step.VerificationCriteria, passed, liveEvidenceSummary)
        };

        var instructions = new List<string>
        {
            step.PlainSummary,
            !string.IsNullOrWhiteSpace(nextActionPrompt) ? nextActionPrompt! : "Click 'Save, check & advance' when ready to verify this step."
        };

        return new PlaybookGuidedCoach(
            Headline: step.Title,
            WhatToDoNow: passed ? "Verified and complete." : step.PlainSummary,
            NumberedInstructions: instructions,
            ExternalLinks: links,
            CopyChips: [],
            Checks: checks,
            CheckButtonLabel: "Save, check & advance",
            CanAutoAdvance: true);
    }

    private static string Flag(bool ok) => ok ? "OK" : "Missing";
}
