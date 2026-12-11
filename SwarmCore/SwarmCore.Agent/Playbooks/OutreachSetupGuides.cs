namespace SwarmCore.Agent.Playbooks;

public sealed record PlaybookGuidePage(string Title, string Instructions, string? LinkLabel = null, string? Url = null);
public sealed record PlaybookSetupGuide(string Label, IReadOnlyList<PlaybookGuidePage> Pages);

/// <summary>Public instructions only. Moving through a guide never verifies a workspace step.</summary>
internal static class OutreachSetupGuides
{
    internal const string MailboxPath = "/business/outreach?step=2";

    internal static IReadOnlyList<PlaybookSetupGuide> Domains(IReadOnlyList<PlaybookExternalLink> registrars)
    {
        var forward = new PlaybookGuidePage("Forward visitors to your main website", "Open website forwarding or redirect rules for the new domain. Choose Permanent (301), enter your main website with https:// and save. Test the bare domain in a new tab. If your registrar only manages DNS, set the redirect at the website host.");
        var save = new PlaybookGuidePage("Enter the domain in CRM", "Enter your everyday website in Primary business domain. Enter the spare domain you own under Secondary outreach domains and choose the company that hosts its email. Click Save, check & advance.");
        var guides = new List<PlaybookSetupGuide> { new("I already own a spare domain", [forward, save]) };
        foreach (var registrar in registrars)
        {
            var instructions = new Uri(registrar.Url).Host switch
            {
                "member.smarterasp.net" => "Sign in to Account Center and open Domains. Choose + Purchase New Domain, type the name and check availability.",
                "dash.cloudflare.com" => "Sign in, open Domain Registration and choose Register Domains. Search for the name and select an available result.",
                _ => "Open the domain search, check the spelling and select an available name. Add that domain to your cart."
            };
            guides.Add(new(registrar.Label, [
                new("Find an available domain", instructions, registrar.Label, registrar.Url),
                new("Check the cost before buying", "Review the registration period, renewal price and any optional extras. After checkout, wait until the domain appears in your account’s domain list."),
                forward, save]));
        }
        return guides;
    }

    internal static IReadOnlyList<PlaybookSetupGuide> Verifiers()
    {
        var save = new PlaybookGuidePage("Connect the verifier to CRM", "Open Data providers, find the same provider and choose Enable this source. Paste the key in API key, check your budget, then choose Save settings and Test saved connection. After the test passes, return to the playbook.", "Open Data providers", "/settings/data-providers");
        return [
            new("MillionVerifier", [
                new("Set up your verification account", "Sign in or create an account. Check your credit balance and the price for the number of addresses you want to check. Start with a small list.", "Open MillionVerifier", "https://app.millionverifier.com/"),
                new("Get a key for CRM", "Open your profile → Account settings → API Keys. Copy an active key or choose Add new API key. A key lets CRM check the addresses you import.", "See where to find the key", "https://help.millionverifier.com/email-verification-api/manage-api-keys"),
                save,
                new("Check your first list", "In Step 5, choose the CSV-only option if your leads came from Apollo. Add the CSV and click Verify lead list. Open the lead list to see which addresses are ready and why others are on hold.", "Open the lead list", "/business/outreach?step=4")]),
            new("Hunter", [new("Get a verification key", "Sign in and open API keys in your dashboard. Choose Create an API key, name it for CRM and copy it. Check how many verifications your plan includes.", "Open Hunter’s key guide", "https://help.hunter.io/en/articles/16309100-integrations-faqs"), save]),
            new("ZeroBounce", [new("Get a verification key", "Sign in to ZeroBounce, open the API Keys page and copy an active key for CRM. Review your credit balance before verifying a list.", "Open ZeroBounce", "https://www.zerobounce.net/"), save])
        ];
    }

    internal static IReadOnlyList<PlaybookSetupGuide> Mailboxes(IReadOnlyList<string> domains)
    {
        var domain = domains.Count == 1 ? domains[0] : "your chosen extra domain";
        const string customMailbox = MailboxPath + "&mail=custom";
        var finish = new PlaybookGuidePage("Check the new inbox", "Click Connect mailbox. Find the saved address and choose Test connection. Once it passes, return to this tab and choose Test mailboxes & advance.");
        return
        [
            new("SmarterASP.NET", [
                new("Open your mail manager", $"Sign in to the Hosting Control Panel and open Emails. Find {domain}. If it is inactive, choose Activate, allocate mailbox space and submit. Once the postmaster address appears, choose Manage.", "Open SmarterASP.NET", "https://member.smarterasp.net/"),
                new("Create one address", "In Domain Settings, open Email Users and choose Add User. Pick a name, set a unique mailbox password and save. Sign in to webmail with the full new address to check it.", "See the provider’s illustrated guide", "https://www.smarterasp.net/support/kb/a135/how-to-create-a-new-email-address.aspx"),
                new("Find your connection settings", "In Emails, open Manage Users & Quotas. Find Secure SMTP/POP/IMAP. Keep the server name and secure ports on screen.", "See where to find the servers", "https://www.smarterasp.net/support/kb/a2288/how-to-configure-an-email-account-in-outlook-new.aspx"),
                new("Connect that address in CRM", "Open mailbox setup. Enter the full address, sender name and mailbox password. Enter the secure incoming and outgoing server names and ports from your panel.", "Open mailbox setup", customMailbox),
                finish]),
            new("Google Workspace", [
                new("Choose your Workspace account", "Already use Google Workspace? Open your existing Admin console in the next instruction. Starting fresh? Open Workspace pricing, enter six to nine users to see the cost, and compare monthly and annual commitments. Start the plan you choose with a domain you own and save your administrator sign-in.", "Open Google Workspace pricing and sign-up", "https://workspace.google.com/pricing.html"),
                new("Add your sending domain", $"Sign in as the Workspace administrator. Open Account → Domains → Manage domains. If {domain} is already listed, select it. Otherwise choose Add a domain and select Secondary domain. This lets each new address have its own inbox.", "Open Google Admin", "https://admin.google.com/"),
                new("Prove you own the domain", "Google gives you a verification record. Open that domain’s DNS settings at your registrar, add a TXT record with the name and value Google shows, then save. Return to Google and choose Verify. If verification is pending, leave the record in place and try again later."),
                new("Turn on Gmail for this domain", "In Manage domains, select Activate Gmail beside the sending domain. In its DNS settings, enter the MX records shown by Google. Return to Google to finish activation. Repeat ownership and Gmail setup for each extra domain.", "See Google’s mail routing instructions", "https://knowledge.workspace.google.com/admin/domains/set-up-mx-records-for-google-workspace"),
                new("Create each paid mailbox", "Open Directory → Users → Add new user. Enter the name, choose the extra domain beside the username and review the license charge. Create the user and sign in to Gmail with the new address. Repeat for two or three users per domain until you have six to nine mailboxes.", "Open Google Admin", "https://admin.google.com/"),
                new("Get a mailbox app password", "From the new mailbox account, turn on 2-Step Verification. Open App passwords, enter a name such as CRM, choose Create and keep the generated password for the next screen. If unavailable, ask your Workspace administrator whether app passwords are allowed.", "Open Google App passwords", "https://myaccount.google.com/apppasswords"),
                new("Connect that address in CRM", "Choose Google Workspace. Enter the full new address and sender name. Paste the app password into the password field. The incoming and outgoing server settings are filled in for you.", "Open mailbox setup", MailboxPath),
                finish,
                new("Test every address", "Repeat the app password, CRM connection and connection test for each new Google user. Match the address on the Google account screen to the one you entered in CRM. In Step 4 you’ll connect these same addresses to the warmup service you choose.")]),
            new("Another mail host", [
                new("Create a mailbox at your host", $"Sign in to the company that hosts your email. Open its mailbox or email accounts page for {domain}. Choose Add mailbox, review the price, set a password and check that you can open the new inbox in webmail."),
                new("Find the incoming and outgoing settings", "Look for Set up a device or Mail client settings. You need secure IMAP for incoming mail and SMTP for outgoing mail. Copy the host names and ports shown for your account."),
                new("Enter the settings in CRM", "Fill in the new address, sender name and mailbox or app password. Enter both host names and ports. A forwarding alias alone has no mailbox login.", "Open mailbox setup", customMailbox),
                finish]),
            new("Microsoft 365", [
                new("Add the secondary domain", $"Sign in as a Microsoft 365 administrator. Open Settings → Domains → Add domain. Enter {domain} and follow the ownership check. Keep the Exchange DNS records for the next step.", "Open Microsoft 365 admin center", "https://admin.microsoft.com/"),
                new("Create a licensed mailbox", "Open Users → Active users → Add a user. Choose the secondary domain beside the username and assign a license that includes Exchange Online. Review the seat price first. Sign in to Outlook on the web as the new user to check the inbox.", "Open Outlook", "https://outlook.office.com/"),
                new("Connect Microsoft to CRM", "Enter the new address and sender name. Choose Sign in with Microsoft, open the Microsoft link and enter the displayed code. Sign in as that exact address and review the requested mail permissions. If your organization asks for administrator approval, have your Microsoft administrator review the request. Return here and test the mailbox.", "Open Microsoft mailbox setup", MailboxPath + "&mail=microsoft"),
                new("Connect through your sequencer", "In your sequencer, add an email account and choose Microsoft or Office 365. Sign in as the new mailbox, check the requested permissions and finish the connection. Repeat for each mailbox. The sequencer manages these connections separately from the CRM mailbox list.", "See the Microsoft connection in Instantly", "https://help.instantly.ai/en/articles/6222224-how-to-connect-your-email-accounts-to-instantly")])
        ];
    }

    internal static IReadOnlyList<PlaybookSetupGuide> Dns(string primary, IReadOnlyList<OutreachDomainCoachStatus> domains)
        => domains.Select(domain => new PlaybookSetupGuide(domain.Domain, [
            new("Open the DNS records for " + domain.Domain, "Pick your DNS host below and follow its directions to open this domain’s records. Leave the mail provider and DNS host open in separate tabs."),
            domain.ProviderLabel == "GoogleWorkspace"
                ? new("Route incoming mail (MX)", "In Google Admin, verify ownership of the extra domain. Open its Activate Gmail instructions. Add the MX record in your DNS editor using the name, priority and destination Google shows. Return to Google Admin to activate Gmail.", "Open Google’s MX instructions", "https://knowledge.workspace.google.com/admin/domains/set-up-mx-records-for-google-workspace")
                : new("Route incoming mail (MX)", "Activate mail for this domain at your mail host first. Find the MX records in its domain settings. In the DNS editor choose Add record → MX. Copy the name, destination and priority for each row. SmarterASP.NET shows the mail service after you activate the domain under Emails."),
            new("Allow your mail host to send (SPF)", "Find the TXT record beginning with v=spf1. If it is missing, add the TXT name and value supplied by your mail host. If a record exists, use the provider’s instructions to update it. Keep one SPF record for the domain."),
            new("Turn on mail signing (DKIM)", domain.ProviderLabel switch
            {
                "GoogleWorkspace" => "In Google Admin open Apps → Google Workspace → Gmail → Authenticate email. Select the extra domain and generate a record. Add its TXT name and value in DNS. Back in Google Admin, choose Start authentication.",
                "Microsoft365" => "In Microsoft Defender open Email authentication settings → DKIM and select the extra domain. Copy both CNAME names and targets to DNS. Return to DKIM and enable signing.",
                _ => "Open your mail host’s domain settings and find DKIM or Email signing. Generate or display the public DNS records. Copy each type, name and value into DNS, then enable signing at the host. On SmarterMail use the domain’s email signing settings."
            }),
            new("Add the domain policy (DMARC)", "Look for a TXT record named _dmarc. Keep an existing valid policy. If it is missing, add a TXT record named _dmarc and paste the DMARC value shown below for this domain."),
            new("Set up a tracking domain if your sequencer uses one", $"Open the sequencer’s custom tracking domain settings. Copy its CNAME destination. At your DNS host add a CNAME named track for {domain.Domain}, paste that destination and verify the host in the sequencer. Keep open tracking off for plain-text campaigns."),
            new("Forward visitors and check", $"Use the website forwarding instructions for your host below. Set the source to {domain.Domain} and the destination to https://{primary}/. Save, return here and choose Check DNS & advance. If a saved record still shows as missing, allow time for DNS to update and check again.")
        ])).ToArray();

    internal static readonly PlaybookSetupGuide[] Warmup =
    [
        new("Instantly", [
            new("Choose an outreach plan", "Open Instantly pricing and look under Outreach. Compare the trial mailbox limit with your six to nine addresses. Check the monthly price, uploaded contacts and email allowance before starting a trial or subscription.", "Open Instantly pricing and sign-up", "https://instantly.ai/pricing"),
            new("Add a Google mailbox", "In Email Accounts choose Add or Buy Accounts → Connect existing accounts → Google. Choose OAuth (sign in through Google) and copy the Client ID shown. For a different mail host, select that provider and follow its sign-in instructions.", "See Instantly’s Google setup screens", "https://help.instantly.ai/en/articles/6697278-how-to-connect-google-accounts-via-google-oauth-method"),
            new("Approve access in Google", "In Google Admin open Security → Access and data control → API controls → Manage app access. Choose Configure new app and paste the Client ID. Check the app name, users and mail permissions before granting access. Back in Instantly, sign in as the sending mailbox. Repeat sign-in for each address."),
            new("Turn on warmup", "In Email Accounts, select your sending addresses. Open the three-dot menu and choose Enable warmup. This starts automated email exchanges. Open one account’s Warmup tab to check sent and received counts during the 14–21 day ramp.", "See Instantly’s warmup screens", "https://help.instantly.ai/en/articles/5975330-how-to-enable-warmup"),
            RecordExternalWarmup("Instantly")]),
        new("Smartlead", [
            new("Choose a Smartlead plan", "Open pricing, check warmup access, active lead limits, monthly sends and renewal cost. Choose a trial or plan that fits your mailbox count, or sign in to your existing account.", "Open Smartlead pricing and sign-up", "https://www.smartlead.ai/pricing"),
            new("Add a Google mailbox", "Open Email Accounts → Add. Under Smartlead’s Infrastructure choose Google OAuth. If Google blocks access, copy the Client ID. Have your Workspace administrator review that app using the Admin Panel instructions in the window.", "See Smartlead’s Google setup screens", "https://helpcenter.smartlead.ai/en/articles/323-how-to-connect-gmail-to-smartlead-with-google-oauth"),
            new("Check the connected addresses", "Choose Connect Account and sign in as the sending mailbox. Review the requested access. Check that the address appears in Email Accounts. Repeat for each mailbox. For a different mail host, choose its connection option when adding the account."),
            new("Turn on warmup", "Select an address in Email Accounts and open its Warmup settings. Enable warmup, review the daily limits and save. This starts automated email exchanges. Repeat for every sending address and check activity in Smartlead during the 14–21 day ramp.", "See Smartlead’s warmup screens", "https://helpcenter.smartlead.ai/en/articles/52-how-to-set-up-warmup-settings-for-a-smartlead-mailbox"),
            RecordExternalWarmup("Smartlead")]),
        new("CRM peer warmup", [new("Check your sending accounts", "Connect at least two eligible secondary mailboxes, verify their domains and open Warmup settings. Choose the built-in peer pool. Check the exchange counts and daily allowance for each account while you build your lead list.", "Open CRM warmup settings", "/business/outreach?step=3")])
    ];

    private static PlaybookGuidePage RecordExternalWarmup(string provider) =>
        new("Record the warmup service in CRM", $"Open CRM warmup settings. Under each connected address choose External warmup pool, enter {provider} and click Save warmup. Keep the prospect campaign in draft. Follow daily activity in {provider}.", "Open CRM warmup settings", "/business/outreach?step=3");

    internal static readonly PlaybookSetupGuide[] Launch =
    [
        new("Review in CRM", [
            new("Write the first email", "Enter one problem your buyer faces and one sentence about how your business helps. End with a simple question such as ‘Worth a quick look?’ Save the sequence in Review. Keep each finished email under 75 words, including the opt-out line."),
            new("Read a real lead’s draft", "Open the Review queue, choose a lead and click Preview first email. Check who it is for, how their company name reads, and how they can opt out.", "Open the Review queue", "/business/outreach?step=6"),
            new("Prepare the first batch", "Once the inboxes are warmed and leads have passed verification, choose Prepare review batch. Compare the sender addresses before approving any sends. First emails rotate across eligible inboxes and follow-ups stay with the same sender.")]),
        new("Review in your external sequencer", [
            new("Set up a draft campaign", "In Instantly or Smartlead, create a campaign and leave it in draft. Import the deliverable rows from your checked CSV. Map the email and name columns, exclude unsubscribed addresses, and preview one real row."),
            new("Choose the sending inboxes", "Select only the warmed secondary addresses as senders. Set a 25–30 daily limit per inbox, including follow-ups. Use one sequencer to send this list so two tools cannot contact the same lead."),
            new("Read the test draft", "Enter the plain-text subject and body. Turn off open and click tracking. Review the merged message and sending schedule before launch. Monitor actual replies and hard bounces in the sending tool. Pause if hard bounces reach 2%.")])
    ];

    internal static readonly PlaybookSetupGuide Apollo = new("Apollo", [
        new("Set up your Apollo account", "Sign in or create an account. Check the price, email credits and export limits for your plan. You can use Apollo just to find contacts and bring the list back to CRM.", "Open Apollo plans and sign-up", "https://www.apollo.io/pricing"),
        new("Find a few people who fit", "Open Search → People. For example, a plumber could look for property managers in the city they serve. Set location, industry and job title. Select a few matches and save their business emails. Review any credit charge first.", "Open Apollo", "https://app.apollo.io/"),
        new("Download the contact list", "Select the contacts and choose Export. Choose verified emails. Include Email, First Name, Last Name and Company Name in the export fields. Choose Export records and then Download. Keep this CSV file.", "See Apollo’s export screens", "https://knowledge.apollo.io/hc/en-us/articles/4409237712141-Export-Contacts-to-a-CSV"),
        new("Verify the list in CRM", "Choose MillionVerifier under the email-checking service in this step and follow its connection guide if needed. Choose the CSV-only option and load your downloaded file. Click Verify lead list. Review the results before writing the email.")]);
    internal static readonly PlaybookSetupGuide SalesNavigator = new("LinkedIn Sales Navigator", [
        new("Save buyers to a list", "Open Lead filters, choose the area, industry and role, then save the matching leads to a named list. Open each company’s own website to find a published business contact or use a licensed contact-data provider.", "Open the Sales Navigator guide", "https://www.linkedin.com/help/sales-navigator/answer/a101025"),
        VerifyList]);

    private static PlaybookGuidePage VerifyList => new("Check the list before import", "Upload the list to MillionVerifier or ZeroBounce, map the email column and review the credit cost before starting. Download only valid or deliverable rows. Leave out invalid, unknown and catch-all results. Paste the clean rows into CRM under Optional CSV leads and run its verification check.", "Open CRM data providers", "/settings/data-providers");

    internal static readonly PlaybookSetupGuide Prospecting = new("Find businesses in CRM", [
        new("Describe the businesses you want to reach", "Open Prospecting and choose New search. Type a trade and area, such as property managers in your county. Choose Suggest search settings and review the filters.", "Open Prospecting", "/business/prospecting"),
        new("Review the search before running it", "Choose Review search, then Preview discovery cost. Check the provider, budget and number of results before confirming. Review the companies and their public contact details."),
        new("Choose your saved search", "Return to the playbook, choose Import researched CRM prospects and click Verify lead list. Check the Ready list before preparing any email.", "Open the lead list", "/business/outreach?step=4"),
        new("Read the first email", "Open the Review queue, pick a lead, and choose Preview first email. You can read the wording while the address warms up. When the sender and lead pass their checks, choose Prepare review batch.", "Open the Review queue", "/business/outreach?step=6")
    ]);
}
