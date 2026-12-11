namespace SwarmCore.Agent.Playbooks;

public sealed record OutreachConnectionStep(string Key, string Title, string? Link, string? LinkLabel, params string[] Directions);

public static class OutreachProviderGuide
{
    public static IReadOnlyList<OutreachConnectionStep> Steps(string provider, bool registerGoogle, bool instantlyKey)
    {
        if (provider == "google")
        {
            var steps = new List<OutreachConnectionStep>
            {
                new("account", "Open your Google Workspace account", "https://admin.google.com/", "Open Google Admin",
                    "Use the work email that manages your company’s Google Workspace. You should see the Admin console.",
                    "If you still need Workspace, use the signup link below. Enter your business name, domain you own, and administrator email. Review the price before starting a subscription.",
                    "To add your sending domain to an existing account, open Account → Domains → Manage domains → Add a domain. Choose Secondary domain. Copy Google’s verification record to your DNS host, then return and select Verify.")
            };
            if (registerGoogle)
            {
                steps.Add(new("project", "Choose a Google Cloud project", "https://console.cloud.google.com/projectcreate", "Open Google Cloud projects",
                    "Sign in with the same Google Workspace administrator. Use an existing project owned by your organization, or enter Talavine CRM Outreach in Project name, select your organization and choose Create.",
                    "Use the project selector at the top of each Google Cloud page to keep that same project selected."));
                steps.Add(new("directory", "Enable the Admin SDK API", "https://console.cloud.google.com/apis/library/admin.googleapis.com", "Open the Admin SDK API",
                    "Check the project name at the top, then select Enable. When the button says Manage, this step is complete."));
                steps.Add(new("branding", "Set up Google’s permission screen", "https://console.cloud.google.com/auth/overview", "Open Google Auth Platform",
                    "Select Get started. For App name enter Talavine CRM Outreach. For User support email choose your work email.",
                    "For Audience choose Internal for a project in your Workspace organization. Enter your email under Contact information, review Google’s terms, then choose Create. If settings already exist, review Branding and Audience.",
                    "If only External is available, check that you selected your organization’s project. For an external test app, add your administrator’s email under Audience → Test users. Testing can require consent again after seven days."));
                steps.Add(new("permissions", "Review directory access", "https://console.cloud.google.com/auth/scopes", "Open Data Access",
                    "An internal app can continue to the next step. For an external app, choose Add or remove scopes, add the two scope addresses shown below, then Update and Save.",
                    "These permissions let Talavine find verified domains and manage users when you approve mailbox setup."));
                steps.Add(new("webclient", "Create the web application", "https://console.cloud.google.com/auth/clients", "Open Google OAuth clients",
                    "Choose Create client. For Application type select Web application. For Name enter Talavine CRM Outreach.",
                    "Under Authorized redirect URIs choose Add URI. Paste the full return address shown below into that field and click Create.",
                    "Copy the Client ID and Client secret while the dialog is open. Enter them below and select Save app details. If you lost the secret, open the client and create a new secret."));
            }
            steps.Add(new("consent", "Connect your Workspace administrator", null, null,
                "Select Sign in with Google below. Choose the administrator account for the sending domain. Review the directory permissions and continue if you approve.",
                "Google will return you here. Look for Google Workspace connected before going back to your playbook."));
            return steps;
        }

        return provider switch
        {
            "apollo" => [
                new("account", "Open your Apollo account", "https://app.apollo.io/", "Open Apollo",
                    "Sign in or create your business account. Choose the team that owns your lead credits. Review your plan and available email credits before approving a lookup."),
                new("consent", "Connect Apollo to Talavine", null, null,
                    "Select Sign in with Apollo below. Choose that same account, review the requested people-search and enrichment permissions, and approve. When Apollo returns you here, look for Apollo connected.")],
            "instantly" => [
                new("account", "Open your Instantly workspace", "https://app.instantly.ai/", "Open Instantly",
                    "Sign in or create an account with your business email. Choose the workspace that will hold your sending accounts. Check the plan price and API access in Settings before buying a plan."),
                instantlyKey
                    ? new("instantlyKey", "Create an Instantly API v2 key", "https://app.instantly.ai/app/settings/integrations", "Open Instantly integrations",
                        "Open API Keys and create a v2 key. Enter Talavine CRM for the name. Under Accounts select Read, Create and Update, then create and copy the key.",
                        "Paste the key below. Select Check and connect. Talavine checks access to the account list.")
                    : new("consent", "Approve the Instantly connection", null, null,
                        "Select Sign in with Instantly below, sign in to your sending workspace, review the requested account permissions and approve. Look for Instantly connected when you return.")],
            "millionverifier" => [
                new("account", "Check your verification credits", "https://app.millionverifier.com/", "Open MillionVerifier",
                    "Sign in or create an account. Check your credit balance. If you need credits, review the pack price and currency before buying. Keep the receipt for the next step."),
                new("verifierKey", "Connect your verification account", "https://app.millionverifier.com/api", "Open MillionVerifier API Keys",
                    "Choose Create API Key. For Description enter Talavine CRM. Create the key, then choose Copy to clipboard and paste it below.",
                    "Enter your estimated cost per address in your account currency. For example, a pack costing 10 for 1,000 checks costs 0.01 per check. Select Check and connect to verify the balance.")],
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
    }
}
