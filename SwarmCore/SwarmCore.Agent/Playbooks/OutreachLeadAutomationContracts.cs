using SwarmCore.Abstractions.Networking;
using SwarmCore.Abstractions.Portals;
using SwarmCore.Agent.Outreach;

namespace SwarmCore.Agent.Playbooks;

public enum OutreachProviderRole
{
    DomainRegistrarAndDns = 0,
    SendingMailboxHost = 1,
    EmailVerifier = 2,
    LeadDataSource = 3,
    WarmupSequencer = 4,
}

public enum OutreachProviderAccountStatus
{
    ConnectedInCrm = 0,
    ExistingAccountNeedsCrmConnect = 1,
    AccountNeedsSetup = 2,
    WaitingUserCheckpoint = 3,
    OptionalNotConfigured = 4,
}

public sealed record OutreachProviderSpec(
    string ProviderId,
    string DisplayName,
    OutreachProviderRole Role,
    string CanonicalDomain,
    IReadOnlyList<string> AlternateDomains,
    string SignupOrConsoleUrl,
    string ApiKeyOrConnectUrl,
    string? CrmConnectProviderSlug,
    PortalAccountCategory PortalCategory,
    bool SupportsBusinessProfileAutofill,
    bool IsDefaultStarterStack,
    string CostHint,
    string PurposeSummary,
    string? SignupUrl = null,
    string? CrmConnectionHint = null)
{
    public string ResolveBrowserUrl(bool hasExistingAccount)
        => hasExistingAccount ? SignupOrConsoleUrl : (SignupUrl ?? SignupOrConsoleUrl);
}

public sealed record OutreachVaultSignal(
    string Domain,
    string Label,
    string? Username = null);

public sealed record OutreachActionLink(
    string Label,
    string Destination,
    bool IsInAppRoute,
    string? SavedVaultLoginLabel = null,
    string? OwnerEmailHint = null,
    string? CostHint = null,
    string? ApiKeyUrl = null);

public sealed record OutreachGuidedStep(
    int StepNumber,
    string Title,
    string Status,
    string PlainInstructions,
    IReadOnlyList<OutreachActionLink> Links,
    bool RequiresUserClick = false);

public sealed record OutreachProviderReadinessItem(
    OutreachProviderSpec Spec,
    OutreachProviderAccountStatus Status,
    Guid? PortalAccountId,
    string? PortalDisplayName,
    bool HasSavedVaultLogin,
    bool HasPendingCheckpoint,
    string? CrmConnectUrl,
    string NextActionSummary,
    string? SavedVaultLoginLabel = null,
    string? MatchedOwnerEmail = null);

public sealed record OutreachRoleReadinessSummary(
    OutreachProviderRole Role,
    string RoleTitle,
    bool IsSatisfied,
    string? SatisfiedByProviderId,
    string Summary,
    bool BlocksColdSending,
    bool BlocksImmediateLeadDiscovery);

public sealed record OutreachLeadReadinessInput
{
    public BusinessIdentityProfile? BusinessProfile { get; init; }
    public IReadOnlyList<PortalAccountRecord> ExistingPortals { get; init; } = [];
    public IReadOnlySet<string> VaultMatchedDomains { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<OutreachVaultSignal> VaultSignals { get; init; } = [];
    public IReadOnlySet<Guid> PendingCheckpointPortalIds { get; init; } = new HashSet<Guid>();
    public bool CrmConnected { get; init; }
    public string? CrmBaseUrl { get; init; }
    public PlaybookRunSnapshot? ColdOutreachPlaybook { get; init; }
    public IReadOnlySet<string> CrmConnectedProviderIds { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public string? UserLeadGoal { get; init; }
    public int TotalVaultLoginCount { get; init; }
    public IReadOnlySet<string> RegisteredSecondaryDomains { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

public sealed record BusinessProfileBootstrapSuggestion(
    BusinessIdentityProfile MergedProfile,
    IReadOnlyList<string> SuggestedFieldNames,
    string? SuggestedTargetAudience,
    string? InferredPrimaryDomain,
    IReadOnlyList<string> EvidenceSources);

public sealed record LeadAutomationReadinessPlan(
    bool HasBusinessProfile,
    int BusinessProfilePopulatedCount,
    string? InferredBusinessName,
    string? InferredPrimaryDomain,
    IReadOnlyList<string> SuggestedLookalikeDomains,
    string? InferredServiceArea,
    string? InferredOffer,
    IReadOnlyList<string> MissingBusinessProfileFields,
    bool CrmConnected,
    string? CrmBaseUrl,
    int PlaybookCompletedSteps,
    int PlaybookTotalSteps,
    string? PlaybookCurrentStepId,
    string? PlaybookCurrentStepTitle,
    bool CanStartImmediateLeadDiscovery,
    bool ReadyForColdOutreachSending,
    IReadOnlyList<OutreachRoleReadinessSummary> RoleSummaries,
    IReadOnlyList<OutreachProviderReadinessItem> Providers,
    IReadOnlyList<string> AutomaticActionsAvailable,
    IReadOnlyList<string> HumanCheckpointsNeeded,
    string? RecommendedNextProviderId,
    string PlainEnglishSummary,
    int VaultLoginCount = 0,
    bool NeedsPasswordVaultImport = false,
    bool HasSecondaryOutreachDomain = false,
    string? PrimaryDomainSafetyWarning = null);

/// <summary>
/// Generic catalog of third-party providers referenced by the CRM Cold Outreach Engine playbook,
/// matched cleanly to local Accounts &amp; Portals records by canonical domain.
/// </summary>
public static class OutreachProviderCatalog
{
    public static IReadOnlyList<OutreachProviderSpec> All { get; } =
    [
        new(
            ProviderId: "cloudflare",
            DisplayName: "Cloudflare Registrar & DNS",
            Role: OutreachProviderRole.DomainRegistrarAndDns,
            CanonicalDomain: "cloudflare.com",
            AlternateDomains: ["dash.cloudflare.com"],
            SignupOrConsoleUrl: "https://dash.cloudflare.com/",
            ApiKeyOrConnectUrl: "https://dash.cloudflare.com/",
            CrmConnectProviderSlug: null,
            PortalCategory: PortalAccountCategory.Hosting,
            SupportsBusinessProfileAutofill: true,
            IsDefaultStarterStack: true,
            CostHint: "Wholesale renewal pricing (~$10–$12/yr per .com lookalike domain); free DNS.",
            PurposeSummary: "Host lookalike outreach domains, publish SPF/DKIM/DMARC records, and set a 301 redirect to your main website.",
            SignupUrl: "https://dash.cloudflare.com/sign-up"),
        new(
            ProviderId: "porkbun",
            DisplayName: "Porkbun Domains",
            Role: OutreachProviderRole.DomainRegistrarAndDns,
            CanonicalDomain: "porkbun.com",
            AlternateDomains: [],
            SignupOrConsoleUrl: "https://porkbun.com/account/domainsSpeedy",
            ApiKeyOrConnectUrl: "https://porkbun.com/account/domainsSpeedy",
            CrmConnectProviderSlug: null,
            PortalCategory: PortalAccountCategory.Hosting,
            SupportsBusinessProfileAutofill: true,
            IsDefaultStarterStack: false,
            CostHint: "~$10–$12/yr per .com domain with free WHOIS privacy and DNS.",
            PurposeSummary: "Register lookalike sending domains and manage DNS records + 301 redirect.",
            SignupUrl: "https://porkbun.com/account/register"),
        new(
            ProviderId: "namecheap",
            DisplayName: "Namecheap",
            Role: OutreachProviderRole.DomainRegistrarAndDns,
            CanonicalDomain: "namecheap.com",
            AlternateDomains: ["ap.www.namecheap.com"],
            SignupOrConsoleUrl: "https://www.namecheap.com/",
            ApiKeyOrConnectUrl: "https://ap.www.namecheap.com/domains/list/",
            CrmConnectProviderSlug: null,
            PortalCategory: PortalAccountCategory.Hosting,
            SupportsBusinessProfileAutofill: true,
            IsDefaultStarterStack: false,
            CostHint: "~$10–$15/yr per .com domain; DNS included.",
            PurposeSummary: "Register secondary sending domains and manage Advanced DNS records.",
            SignupUrl: "https://www.namecheap.com/myaccount/signup/"),
        new(
            ProviderId: "smarterasp",
            DisplayName: "SmarterASP.NET",
            Role: OutreachProviderRole.DomainRegistrarAndDns,
            CanonicalDomain: "smarterasp.net",
            AlternateDomains: ["member.smarterasp.net"],
            SignupOrConsoleUrl: "https://member.smarterasp.net/",
            ApiKeyOrConnectUrl: "https://member.smarterasp.net/",
            CrmConnectProviderSlug: null,
            PortalCategory: PortalAccountCategory.Hosting,
            SupportsBusinessProfileAutofill: true,
            IsDefaultStarterStack: false,
            CostHint: "Uses your existing hosting plan or domain add-on rate.",
            PurposeSummary: "Manage hosted domains, DNS settings, and redirects in your control panel.",
            SignupUrl: "https://www.smarterasp.net/signup"),

        new(
            ProviderId: "google-workspace",
            DisplayName: "Google Workspace",
            Role: OutreachProviderRole.SendingMailboxHost,
            CanonicalDomain: "admin.google.com",
            AlternateDomains: ["workspace.google.com", "google.com"],
            SignupOrConsoleUrl: "https://workspace.google.com/pricing.html",
            ApiKeyOrConnectUrl: "https://admin.google.com/",
            CrmConnectProviderSlug: "google",
            PortalCategory: PortalAccountCategory.Saas,
            SupportsBusinessProfileAutofill: true,
            IsDefaultStarterStack: true,
            CostHint: "Paid per user/mailbox (review monthly vs annual seat pricing before checkout).",
            PurposeSummary: "Host dedicated mailboxes on your secondary lookalike domains (never send cold mail from your primary domain).",
            SignupUrl: "https://workspace.google.com/business/signup/welcome",
            CrmConnectionHint: "Connect via Google OAuth in CRM after creating mailboxes on your secondary lookalike domain."),
        new(
            ProviderId: "microsoft-365",
            DisplayName: "Microsoft 365",
            Role: OutreachProviderRole.SendingMailboxHost,
            CanonicalDomain: "admin.microsoft.com",
            AlternateDomains: ["office.com", "outlook.office.com", "microsoft.com"],
            SignupOrConsoleUrl: "https://admin.microsoft.com/",
            ApiKeyOrConnectUrl: "https://admin.microsoft.com/",
            CrmConnectProviderSlug: null,
            PortalCategory: PortalAccountCategory.Saas,
            SupportsBusinessProfileAutofill: true,
            IsDefaultStarterStack: false,
            CostHint: "Paid Exchange Online / Business Basic seat per mailbox.",
            PurposeSummary: "Alternative business mailbox host for dedicated secondary sending addresses.",
            SignupUrl: "https://www.microsoft.com/microsoft-365/business"),

        new(
            ProviderId: "millionverifier",
            DisplayName: "MillionVerifier",
            Role: OutreachProviderRole.EmailVerifier,
            CanonicalDomain: "millionverifier.com",
            AlternateDomains: ["app.millionverifier.com"],
            SignupOrConsoleUrl: "https://app.millionverifier.com/",
            ApiKeyOrConnectUrl: "https://app.millionverifier.com/api",
            CrmConnectProviderSlug: "millionverifier",
            PortalCategory: PortalAccountCategory.Saas,
            SupportsBusinessProfileAutofill: true,
            IsDefaultStarterStack: true,
            CostHint: "Pay-as-you-go credit pack (~$3–$10 per 1,000 checks) to keep bounces under 2%.",
            PurposeSummary: "Verify lead email addresses before cold outreach to protect domain reputation.",
            SignupUrl: "https://app.millionverifier.com/auth/register",
            CrmConnectionHint: "Copy your API key from app.millionverifier.com/api and paste it in CRM."),
        new(
            ProviderId: "zerobounce",
            DisplayName: "ZeroBounce",
            Role: OutreachProviderRole.EmailVerifier,
            CanonicalDomain: "zerobounce.net",
            AlternateDomains: ["app.zerobounce.net"],
            SignupOrConsoleUrl: "https://www.zerobounce.net/",
            ApiKeyOrConnectUrl: "https://www.zerobounce.net/",
            CrmConnectProviderSlug: null,
            PortalCategory: PortalAccountCategory.Saas,
            SupportsBusinessProfileAutofill: true,
            IsDefaultStarterStack: false,
            CostHint: "Free starter tier + pay-as-you-go verification credits.",
            PurposeSummary: "Verify imported email addresses in CRM Data Providers.",
            SignupUrl: "https://www.zerobounce.net/members/register",
            CrmConnectionHint: "Paste your API key in CRM Data Providers."),
        new(
            ProviderId: "hunter",
            DisplayName: "Hunter",
            Role: OutreachProviderRole.EmailVerifier,
            CanonicalDomain: "hunter.io",
            AlternateDomains: ["app.hunter.io"],
            SignupOrConsoleUrl: "https://hunter.io/",
            ApiKeyOrConnectUrl: "https://hunter.io/api_keys",
            CrmConnectProviderSlug: null,
            PortalCategory: PortalAccountCategory.AdsMarketing,
            SupportsBusinessProfileAutofill: true,
            IsDefaultStarterStack: false,
            CostHint: "Free limited monthly credits + paid plans for higher verification and lookup volume.",
            PurposeSummary: "Verify business addresses and look up public domain contacts.",
            SignupUrl: "https://hunter.io/users/sign_up",
            CrmConnectionHint: "Paste your API key in CRM Data Providers."),

        new(
            ProviderId: "apollo",
            DisplayName: "Apollo",
            Role: OutreachProviderRole.LeadDataSource,
            CanonicalDomain: "apollo.io",
            AlternateDomains: ["app.apollo.io"],
            SignupOrConsoleUrl: "https://app.apollo.io/",
            ApiKeyOrConnectUrl: "https://app.apollo.io/",
            CrmConnectProviderSlug: "apollo",
            PortalCategory: PortalAccountCategory.AdsMarketing,
            SupportsBusinessProfileAutofill: true,
            IsDefaultStarterStack: true,
            CostHint: "Free tier available for starter searches; paid plan/credits required for bulk email exports.",
            PurposeSummary: "Search decision-makers by job title, industry, and location and enrich verified business emails.",
            SignupUrl: "https://app.apollo.io/#/signup",
            CrmConnectionHint: "One-click OAuth sign-in in CRM (no API key copy-paste needed)."),

        new(
            ProviderId: "instantly",
            DisplayName: "Instantly",
            Role: OutreachProviderRole.WarmupSequencer,
            CanonicalDomain: "instantly.ai",
            AlternateDomains: ["app.instantly.ai", "mcp.instantly.ai"],
            SignupOrConsoleUrl: "https://app.instantly.ai/",
            ApiKeyOrConnectUrl: "https://app.instantly.ai/app/settings/integrations",
            CrmConnectProviderSlug: "instantly",
            PortalCategory: PortalAccountCategory.AdsMarketing,
            SupportsBusinessProfileAutofill: true,
            IsDefaultStarterStack: true,
            CostHint: "Paid monthly outreach/warmup subscription (~$37+/mo; review plan limits before starting).",
            PurposeSummary: "Warm up secondary mailboxes over 14–21 days and monitor inbox placement.",
            SignupUrl: "https://app.instantly.ai/auth/signup",
            CrmConnectionHint: "Connect via OAuth or paste your API key from app.instantly.ai/app/settings/integrations in CRM."),
        new(
            ProviderId: "smartlead",
            DisplayName: "Smartlead",
            Role: OutreachProviderRole.WarmupSequencer,
            CanonicalDomain: "smartlead.ai",
            AlternateDomains: ["app.smartlead.ai"],
            SignupOrConsoleUrl: "https://app.smartlead.ai/",
            ApiKeyOrConnectUrl: "https://app.smartlead.ai/",
            CrmConnectProviderSlug: null,
            PortalCategory: PortalAccountCategory.AdsMarketing,
            SupportsBusinessProfileAutofill: true,
            IsDefaultStarterStack: false,
            CostHint: "Paid monthly subscription; review active lead limits and warmup seats before checkout.",
            PurposeSummary: "Alternative external mailbox warmup and sequence delivery platform.",
            SignupUrl: "https://app.smartlead.ai/signup"),
    ];

    public static OutreachProviderSpec? FindById(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
            return null;
        var clean = providerId.Trim();
        return All.FirstOrDefault(p =>
            string.Equals(p.ProviderId, clean, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.CrmConnectProviderSlug, clean, StringComparison.OrdinalIgnoreCase));
    }

    public static OutreachProviderSpec? MatchDomain(string? domainOrHost)
    {
        var normalized = ColdOutreachPolicies.TryNormalizeDomain(domainOrHost);
        if (string.IsNullOrEmpty(normalized))
            return null;

        var registrable = PublicSuffixList.RegistrableDomainOf(normalized) ?? normalized;

        foreach (var spec in All)
        {
            if (DomainMatchesSpec(normalized, registrable, spec))
                return spec;
        }

        return null;
    }

    private static readonly HashSet<string> SharedConsumerEcosystemOwners = new(StringComparer.OrdinalIgnoreCase)
    {
        "google-workspace",
        "microsoft-365"
    };

    private static readonly HashSet<string> ExplicitBusinessSuiteHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "admin.google.com",
        "workspace.google.com",
        "admin.microsoft.com",
        "outlook.office.com",
        "office.com"
    };

    private static readonly HashSet<string> ConsumerFreemailDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "live.com",
        "yahoo.com", "icloud.com", "me.com", "aol.com", "proton.me", "protonmail.com"
    };

    public static bool PortalMatchesSpec(PortalAccountRecord portal, OutreachProviderSpec spec)
    {
        ArgumentNullException.ThrowIfNull(portal);
        ArgumentNullException.ThrowIfNull(spec);

        var normalized = ColdOutreachPolicies.TryNormalizeDomain(portal.CanonicalDomain)
                         ?? ColdOutreachPolicies.TryNormalizeDomain(portal.LoginUrl);
        if (string.IsNullOrWhiteSpace(normalized))
            return false;

        var reg = PublicSuffixList.RegistrableDomainOf(normalized);
        if (!DomainMatchesSpec(normalized, reg, spec))
            return false;

        if (!SharedConsumerEcosystemOwners.Contains(spec.ProviderId))
            return true;

        if (IsExplicitBusinessSuiteHost(normalized))
            return true;

        // Bare google.com or microsoft.com portals only represent Workspace / M365 when Work-scoped
        // with a non-consumer business owner address.
        return portal.Scope == PortalAccountScope.Work && HasCorporateEmail(portal.OwnerEmailAddress);
    }

    public static bool VaultDomainMatchesSpec(string? normalizedDomain, OutreachProviderSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (string.IsNullOrWhiteSpace(normalizedDomain))
            return false;

        if (SharedConsumerEcosystemOwners.Contains(spec.ProviderId))
            return IsExplicitBusinessSuiteHost(normalizedDomain) && DomainMatchesSpec(normalizedDomain, PublicSuffixList.RegistrableDomainOf(normalizedDomain), spec);

        return DomainMatchesSpec(normalizedDomain, PublicSuffixList.RegistrableDomainOf(normalizedDomain), spec);
    }

    private static bool IsExplicitBusinessSuiteHost(string host)
        => ExplicitBusinessSuiteHosts.Any(b => HostMatches(host, b));

    private static bool HasCorporateEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
            return false;
        var at = email.Trim().IndexOf('@');
        if (at <= 0 || at >= email.Trim().Length - 1)
            return false;
        var domain = ColdOutreachPolicies.TryNormalizeDomain(email.Trim()[(at + 1)..]);
        return !string.IsNullOrWhiteSpace(domain) && !ConsumerFreemailDomains.Contains(domain);
    }

    public static bool DomainMatchesSpec(string? normalizedDomain, string? registrableDomain, OutreachProviderSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (string.IsNullOrWhiteSpace(normalizedDomain))
            return false;

        if (HostMatches(normalizedDomain, spec.CanonicalDomain))
            return true;

        foreach (var alt in spec.AlternateDomains)
        {
            if (HostMatches(normalizedDomain, alt))
                return true;
        }

        // Only match registrable domain on dedicated SaaS hosts or Work-scoped suite checks
        var specReg = PublicSuffixList.RegistrableDomainOf(spec.CanonicalDomain) ?? spec.CanonicalDomain;
        if (!string.IsNullOrWhiteSpace(registrableDomain)
            && string.Equals(registrableDomain, specReg, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool HostMatches(string host, string candidate)
        => string.Equals(host, candidate, StringComparison.OrdinalIgnoreCase)
           || host.EndsWith("." + candidate, StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<OutreachProviderSpec> StarterStack()
        => All.Where(p => p.IsDefaultStarterStack).ToArray();
}

/// <summary>
/// Deterministic evaluation that bridges local Accounts &amp; Portals + Business Profile state
/// with CRM Cold Outreach Playbook readiness, separating zero-key immediate lead discovery from
/// human-gated third-party account creation and domain warmup.
/// </summary>
public static class OutreachLeadAutomationPolicy
{
    private static readonly HashSet<string> ConsumerFreemailHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "live.com",
        "yahoo.com", "icloud.com", "me.com", "aol.com", "proton.me", "protonmail.com"
    };

    private static readonly OutreachProviderRole[] RoleEvaluationOrder =
    [
        OutreachProviderRole.SendingMailboxHost,
        OutreachProviderRole.EmailVerifier,
        OutreachProviderRole.WarmupSequencer,
        OutreachProviderRole.LeadDataSource,
        OutreachProviderRole.DomainRegistrarAndDns,
    ];

    public static LeadAutomationReadinessPlan EvaluateReadiness(OutreachLeadReadinessInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var profile = input.BusinessProfile?.Normalized();
        var populatedCount = profile?.PopulatedCount() ?? 0;
        var hasBusinessProfile = populatedCount > 0;

        var businessName = FirstNonEmpty(profile?.DoingBusinessAs, profile?.LegalName);
        var primaryDomain = InferPrimaryDomain(profile);
        var lookalikes = string.IsNullOrWhiteSpace(primaryDomain)
            ? []
            : ColdOutreachPolicies.SuggestLookalikeDomains(primaryDomain).Take(3).ToArray();

        var serviceArea = FormatServiceArea(profile);
        var offer = NullIfWhiteSpace(profile?.ShortDescription);

        var missingProfileFields = new List<string>();
        if (profile is null || string.IsNullOrWhiteSpace(businessName))
            missingProfileFields.Add("Business Name");
        if (string.IsNullOrWhiteSpace(primaryDomain))
            missingProfileFields.Add("Website URL");
        if (profile is null || string.IsNullOrWhiteSpace(FirstNonEmpty(profile.BillingEmail, profile.SupportEmail)))
            missingProfileFields.Add("Business Email");
        if (string.IsNullOrWhiteSpace(serviceArea))
            missingProfileFields.Add("City / State or Service Area");
        if (string.IsNullOrWhiteSpace(offer))
            missingProfileFields.Add("Short Business Description (your offer)");

        var playbook = input.ColdOutreachPlaybook;
        var totalSteps = playbook?.TotalSteps ?? 6;
        var completedSteps = playbook?.CompletedSteps ?? 0;

        var portalsByDomain = input.ExistingPortals
            .Where(p => p.DeletedAtUtc is null && p.Status != PortalAccountStatus.Archived)
            .ToList();

        var crmIds = input.CrmConnectedProviderIds ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vaultDomains = new HashSet<string>(input.VaultMatchedDomains ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        foreach (var sig in input.VaultSignals ?? [])
        {
            var norm = ColdOutreachPolicies.TryNormalizeDomain(sig.Domain);
            if (!string.IsNullOrWhiteSpace(norm))
                vaultDomains.Add(norm);
        }
        var pendingCheckpoints = input.PendingCheckpointPortalIds ?? new HashSet<Guid>();
        var vaultLoginCount = Math.Max(input.TotalVaultLoginCount, Math.Max(vaultDomains.Count, input.VaultSignals?.Count ?? 0));
        var needsPasswordVaultImport = vaultLoginCount == 0;

        var providerItems = new List<OutreachProviderReadinessItem>(OutreachProviderCatalog.All.Count);
        foreach (var spec in OutreachProviderCatalog.All)
        {
            var matchedPortal = FindMatchingPortal(portalsByDomain, spec);
            var matchedVaultSignal = FindMatchingVaultSignal(input.VaultSignals, spec);
            var hasCheckpoint = matchedPortal is not null && pendingCheckpoints.Contains(matchedPortal.Id);
            var hasVaultLogin = (matchedPortal is not null && !string.IsNullOrWhiteSpace(matchedPortal.VaultSecretName))
                                || matchedVaultSignal is not null
                                || DomainSetMatchesSpec(vaultDomains, spec);

            var connectedInCrm = IsConnectedInCrm(spec, crmIds, playbook);
            var isPlaceholder = matchedPortal is not null && IsSetupPlaceholderPortal(matchedPortal, hasVaultLogin);
            var hasExistingPortalAccount = (matchedPortal is not null && !isPlaceholder) || hasVaultLogin;

            OutreachProviderAccountStatus status;
            if (connectedInCrm)
            {
                status = OutreachProviderAccountStatus.ConnectedInCrm;
            }
            else if (hasCheckpoint)
            {
                status = OutreachProviderAccountStatus.WaitingUserCheckpoint;
            }
            else if (hasExistingPortalAccount)
            {
                status = OutreachProviderAccountStatus.ExistingAccountNeedsCrmConnect;
            }
            else if (spec.IsDefaultStarterStack)
            {
                status = OutreachProviderAccountStatus.AccountNeedsSetup;
            }
            else
            {
                status = OutreachProviderAccountStatus.OptionalNotConfigured;
            }

            var crmConnectUrl = BuildCrmConnectUrl(input.CrmConnected ? input.CrmBaseUrl : null, spec);
            var nextAction = DescribeProviderNextAction(spec, status, input.CrmConnected, hasVaultLogin);
            var savedVaultLoginLabel = hasVaultLogin
                ? FirstNonEmpty(matchedVaultSignal?.Label, "Saved in Passwords & Secrets")
                : null;
            var matchedOwnerEmail = FirstNonEmpty(matchedVaultSignal?.Username, matchedPortal?.OwnerEmailAddress);

            providerItems.Add(new OutreachProviderReadinessItem(
                Spec: spec,
                Status: status,
                PortalAccountId: matchedPortal?.Id,
                PortalDisplayName: matchedPortal?.DisplayName,
                HasSavedVaultLogin: hasVaultLogin,
                HasPendingCheckpoint: hasCheckpoint,
                CrmConnectUrl: crmConnectUrl,
                NextActionSummary: nextAction,
                SavedVaultLoginLabel: savedVaultLoginLabel,
                MatchedOwnerEmail: matchedOwnerEmail));
        }

        var roleSummaries = RoleEvaluationOrder
            .Select(role => BuildRoleSummary(role, providerItems, playbook))
            .ToArray();

        var hasSecondaryOutreachDomain =
            IsStepCompleted(playbook, "domains-and-shield")
            || (!string.IsNullOrWhiteSpace(primaryDomain)
                && (input.RegisteredSecondaryDomains?.Any(d => ColdOutreachPolicies.ValidateSecondaryDomain(d, primaryDomain).IsAllowed) == true));

        var primaryDomainSafetyWarning = !string.IsNullOrWhiteSpace(primaryDomain) && !hasSecondaryOutreachDomain
            ? $"Your matched accounts use your primary domain ({primaryDomain}). Before turning on mailbox warmup or cold sending, register a dedicated secondary lookalike domain (for example {string.Join(", ", lookalikes)}) so your main inbox reputation stays protected."
            : null;

        var automaticActions = new List<string>();
        var humanCheckpoints = new List<string>();

        if (!string.IsNullOrWhiteSpace(input.UserLeadGoal) || !string.IsNullOrWhiteSpace(offer) || !string.IsNullOrWhiteSpace(businessName))
        {
            automaticActions.Add(input.CrmConnected
                ? "Start zero-cost public web lead discovery and prepare a CRM prospect campaign immediately (no warmup or paid API keys required)."
                : "Start immediate local prospect research using your Business Profile and stated goal (draft-only, zero sends).");
        }
        else
        {
            automaticActions.Add("Run immediate local or CRM public prospect discovery as soon as you enter who you want to reach.");
        }

        if (!string.IsNullOrWhiteSpace(primaryDomain) && input.CrmConnected && !IsStepCompleted(playbook, "domains-and-shield"))
        {
            automaticActions.Add($"Protect your primary domain ({primaryDomain}) in CRM and suggest lookalike sending domains ({string.Join(", ", lookalikes)}).");
        }

        if (hasBusinessProfile)
        {
            automaticActions.Add("Open third-party provider signups in your browser and auto-fill saved Business Profile fields, stopping before Submit, Payment, or Terms acceptance.");
        }

        var missingPortalsCount = providerItems.Count(p => p.Spec.IsDefaultStarterStack && p.PortalAccountId is null && p.Status != OutreachProviderAccountStatus.ConnectedInCrm);
        if (missingPortalsCount > 0)
        {
            automaticActions.Add($"Track missing outreach setup accounts ({missingPortalsCount}) in Accounts & Portals so progress and check-ins stay in one place.");
        }

        if (needsPasswordVaultImport)
        {
            humanCheckpoints.Add("Import saved browser passwords in Organize → Notes → Passwords & Secrets (or click Import Chrome passwords) and click Scan accounts so Talavine can match accounts you already own.");
        }

        if (!input.CrmConnected)
        {
            humanCheckpoints.Add("Connect a work email account in Automate → CRM workspace → Connection (or click Connect work email to CRM) so CRM can store secondary domains, verify emails, and run cold sequences.");
        }

        foreach (var role in roleSummaries.Where(r => !r.IsSatisfied))
        {
            var existingMatch = providerItems.FirstOrDefault(p =>
                p.Spec.Role == role.Role && p.Status is OutreachProviderAccountStatus.ExistingAccountNeedsCrmConnect or OutreachProviderAccountStatus.WaitingUserCheckpoint);
            var candidate = existingMatch ?? providerItems.First(p => p.Spec.Role == role.Role && p.Spec.IsDefaultStarterStack);

            if (candidate.Status == OutreachProviderAccountStatus.WaitingUserCheckpoint)
            {
                humanCheckpoints.Add($"{candidate.Spec.DisplayName}: Finish CAPTCHA, Terms, password creation, and plan selection in the open browser window, then click Resume.");
            }
            else if (candidate.Status == OutreachProviderAccountStatus.ExistingAccountNeedsCrmConnect)
            {
                humanCheckpoints.Add($"{candidate.Spec.DisplayName} (account already found in your profile): Click Connect in CRM on the {candidate.Spec.DisplayName} card below to link it.");
            }
            else
            {
                humanCheckpoints.Add($"{candidate.Spec.DisplayName} ({role.RoleTitle}): Complete signup in your browser (CAPTCHA, Terms of Service, password, and plan choice require your approval — {candidate.Spec.CostHint})");
            }
        }

        if (!string.IsNullOrWhiteSpace(primaryDomainSafetyWarning))
        {
            humanCheckpoints.Add(primaryDomainSafetyWarning);
        }

        humanCheckpoints.Add("Review & approve drafted outreach emails before any message is sent (campaigns always start in Review mode).");

        string? recommendedNext = null;
        foreach (var role in roleSummaries.Where(r => !r.IsSatisfied))
        {
            var next = providerItems
                .Where(p => p.Spec.Role == role.Role)
                .OrderBy(p => p.Status switch
                {
                    OutreachProviderAccountStatus.WaitingUserCheckpoint => 0,
                    OutreachProviderAccountStatus.ExistingAccountNeedsCrmConnect => 1,
                    OutreachProviderAccountStatus.AccountNeedsSetup => 2,
                    _ => 3,
                })
                .FirstOrDefault();

            if (next is not null)
            {
                recommendedNext = next.Spec.ProviderId;
                break;
            }
        }

        var canStartImmediateDiscovery =
            !string.IsNullOrWhiteSpace(input.UserLeadGoal)
            || !string.IsNullOrWhiteSpace(offer)
            || !string.IsNullOrWhiteSpace(businessName);

        var readyForColdSend =
            input.CrmConnected
            && roleSummaries.Where(r => r.BlocksColdSending).All(r => r.IsSatisfied)
            && IsStepCompleted(playbook, "dns-and-redirect")
            && IsStepCompleted(playbook, "warmup-and-verifier");

        var matchedCount = providerItems.Count(p =>
            p.Status is OutreachProviderAccountStatus.ConnectedInCrm or OutreachProviderAccountStatus.ExistingAccountNeedsCrmConnect);
        var connectedCount = roleSummaries.Count(r => r.IsSatisfied);

        var summary = canStartImmediateDiscovery
            ? $"You can start finding leads right away with zero-cost public discovery while cold email infrastructure finishes setup ({connectedCount}/{roleSummaries.Length} provider roles connected in CRM; {matchedCount} provider account(s) matched in your profile/CRM)."
            : $"Add who you want to reach (or complete your Business Profile: {populatedCount} field(s) saved) to start finding leads right away. {connectedCount}/{roleSummaries.Length} cold outreach provider roles are connected.";

        return new LeadAutomationReadinessPlan(
            HasBusinessProfile: hasBusinessProfile,
            BusinessProfilePopulatedCount: populatedCount,
            InferredBusinessName: businessName,
            InferredPrimaryDomain: primaryDomain,
            SuggestedLookalikeDomains: lookalikes,
            InferredServiceArea: serviceArea,
            InferredOffer: offer,
            MissingBusinessProfileFields: missingProfileFields,
            CrmConnected: input.CrmConnected,
            CrmBaseUrl: input.CrmBaseUrl,
            PlaybookCompletedSteps: completedSteps,
            PlaybookTotalSteps: totalSteps,
            PlaybookCurrentStepId: playbook?.CurrentStep?.StepId,
            PlaybookCurrentStepTitle: playbook?.CurrentStep?.Title,
            CanStartImmediateLeadDiscovery: canStartImmediateDiscovery,
            ReadyForColdOutreachSending: readyForColdSend,
            RoleSummaries: roleSummaries,
            Providers: providerItems,
            AutomaticActionsAvailable: automaticActions,
            HumanCheckpointsNeeded: humanCheckpoints,
            RecommendedNextProviderId: recommendedNext,
            PlainEnglishSummary: summary,
            VaultLoginCount: vaultLoginCount,
            NeedsPasswordVaultImport: needsPasswordVaultImport,
            HasSecondaryOutreachDomain: hasSecondaryOutreachDomain,
            PrimaryDomainSafetyWarning: primaryDomainSafetyWarning);
    }

    public static bool IsSetupPlaceholderPortal(PortalAccountRecord portal, bool hasVaultLogin)
    {
        ArgumentNullException.ThrowIfNull(portal);
        return portal.DiscoverySource == PortalDiscoverySource.Manual
               && portal.Status == PortalAccountStatus.NeedsAttention
               && !hasVaultLogin
               && string.IsNullOrWhiteSpace(portal.VaultSecretName)
               && portal.LastActivityUtc is null;
    }

    /// <summary>
    /// Derives missing Business Profile fields and a suggested buyer audience strictly from
    /// that customer's own local work portals, CRM sign-in email, and optional markdown/text brief.
    /// Never overwrites already saved profile values and never invents unverified addresses or metrics.
    /// </summary>
    public static BusinessProfileBootstrapSuggestion SuggestBusinessProfileBootstrap(
        BusinessIdentityProfile? existingProfile,
        IReadOnlyList<PortalAccountRecord> portals,
        string? crmAccountEmail = null,
        string? marketingBriefText = null)
    {
        ArgumentNullException.ThrowIfNull(portals);

        var current = existingProfile?.Normalized() ?? new BusinessIdentityProfile();
        var evidence = new List<string>();

        var inferredDomain = InferPrimaryDomain(current);
        var corporateEmails = CollectCorporateEmails(portals, crmAccountEmail, out var usedPortals, out var usedCrmEmail);
        if (usedPortals) evidence.Add("Work accounts");
        if (usedCrmEmail) evidence.Add("CRM work email");

        if (string.IsNullOrWhiteSpace(inferredDomain))
        {
            inferredDomain = PickPrimaryCorporateDomain(corporateEmails, crmAccountEmail, marketingBriefText);
        }

        var brief = marketingBriefText?.Trim();
        var hasBrief = !string.IsNullOrWhiteSpace(brief);
        if (hasBrief) evidence.Add("Marketing brief");

        var suggestedLegalName = string.IsNullOrWhiteSpace(current.LegalName)
            ? ExtractLegalEntityFromBrief(brief)
            : null;

        var suggestedWebsite = string.IsNullOrWhiteSpace(current.WebsiteUrl)
            ? ResolveSuggestedWebsite(inferredDomain, brief)
            : null;

        var domainForEmail = !string.IsNullOrWhiteSpace(inferredDomain)
            ? inferredDomain
            : ColdOutreachPolicies.TryNormalizeDomain(suggestedWebsite);

        var suggestedBillingEmail = string.IsNullOrWhiteSpace(current.BillingEmail)
            ? PickBestEmail(corporateEmails, crmAccountEmail, domainForEmail, preferSupportAddress: false)
            : null;

        var suggestedSupportEmail = string.IsNullOrWhiteSpace(current.SupportEmail)
            ? PickBestEmail(corporateEmails, crmAccountEmail, domainForEmail, preferSupportAddress: true)
              ?? suggestedBillingEmail
            : null;

        var suggestedDba = string.IsNullOrWhiteSpace(current.DoingBusinessAs)
            ? ExtractBrandName(brief, domainForEmail, suggestedLegalName ?? current.LegalName)
            : null;

        var suggestedCountry = string.IsNullOrWhiteSpace(current.Country)
            ? ExtractCountryFromBrief(brief)
            : null;

        var suggestedDescription = string.IsNullOrWhiteSpace(current.ShortDescription)
            ? ExtractOfferSummaryFromBrief(brief)
            : null;

        var suggestedAudience = ExtractTargetAudienceFromBrief(brief);

        var merged = current with
        {
            LegalName = FirstNonEmpty(current.LegalName, suggestedLegalName) ?? "",
            DoingBusinessAs = FirstNonEmpty(current.DoingBusinessAs, suggestedDba) ?? "",
            Country = FirstNonEmpty(current.Country, suggestedCountry) ?? "",
            WebsiteUrl = FirstNonEmpty(current.WebsiteUrl, suggestedWebsite) ?? "",
            BillingEmail = FirstNonEmpty(current.BillingEmail, suggestedBillingEmail) ?? "",
            SupportEmail = FirstNonEmpty(current.SupportEmail, suggestedSupportEmail) ?? "",
            ShortDescription = FirstNonEmpty(current.ShortDescription, suggestedDescription) ?? "",
        };

        var suggestedFieldNames = new List<string>();
        if (!string.IsNullOrWhiteSpace(suggestedLegalName)) suggestedFieldNames.Add("Legal business name");
        if (!string.IsNullOrWhiteSpace(suggestedDba)) suggestedFieldNames.Add("DBA / trade name");
        if (!string.IsNullOrWhiteSpace(suggestedCountry)) suggestedFieldNames.Add("Country");
        if (!string.IsNullOrWhiteSpace(suggestedWebsite)) suggestedFieldNames.Add("Website");
        if (!string.IsNullOrWhiteSpace(suggestedBillingEmail)) suggestedFieldNames.Add("Billing email");
        if (!string.IsNullOrWhiteSpace(suggestedSupportEmail)) suggestedFieldNames.Add("Support email");
        if (!string.IsNullOrWhiteSpace(suggestedDescription)) suggestedFieldNames.Add("Short business description");

        return new BusinessProfileBootstrapSuggestion(
            MergedProfile: merged,
            SuggestedFieldNames: suggestedFieldNames,
            SuggestedTargetAudience: suggestedAudience,
            InferredPrimaryDomain: domainForEmail,
            EvidenceSources: evidence);
    }

    public static string BuildZeroKeyProspectResearchPrompt(string? goal, LeadAutomationReadinessPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var lines = new List<string>
        {
            "Run a zero-cost public web prospect research pass and prepare a verified starter prospect pack."
        };

        var target = FirstNonEmpty(goal, plan.InferredOffer, plan.InferredBusinessName);
        if (!string.IsNullOrWhiteSpace(target))
            lines.Add($"Target audience / goal: {target}");
        if (!string.IsNullOrWhiteSpace(plan.InferredBusinessName))
            lines.Add($"Offer / sender business: {plan.InferredBusinessName}");
        if (!string.IsNullOrWhiteSpace(plan.InferredPrimaryDomain))
            lines.Add($"Website: https://{plan.InferredPrimaryDomain}");
        if (!string.IsNullOrWhiteSpace(plan.InferredServiceArea))
            lines.Add($"Service area: {plan.InferredServiceArea}");

        lines.Add("Rules:");
        lines.Add("- Find 15–20 real companies matching the target audience using public websites only (zero paid API credits).");
        lines.Add("- Include an exact public website / source URL and a concrete fit note for every row.");
        lines.Add("- Leave PublicEmail blank unless the address is explicitly published on the cited source page — never guess email addresses.");
        lines.Add("- Output a Markdown table plus a ready-to-import CSV (`Company,ContactName,Role,Segment,Location,Website,PublicEmail,FitReason`) for review mode.");
        lines.Add("- Do not draft or send any external email automatically.");

        return string.Join("\n", lines);
    }

    private static readonly string[] GenericLeadPhraseTokens =
    [
        "help me", "can you", "please", "generate", "find", "get", "need", "start", "set up", "setup",
        "build", "launch", "run", "my", "our", "me", "more", "new", "some", "leads", "lead", "clients",
        "client", "customers", "customer", "prospects", "prospect", "outreach", "cold email", "cold outreach",
        "sales pipeline", "lead generation", "playbook", "business", "grow", "for"
    ];

    public static bool IsGenericLeadGoal(string? goal)
    {
        if (string.IsNullOrWhiteSpace(goal))
            return true;

        var residual = goal.Trim().ToLowerInvariant();
        foreach (var token in GenericLeadPhraseTokens.OrderByDescending(t => t.Length))
        {
            residual = System.Text.RegularExpressions.Regex.Replace(
                residual,
                $@"\b{System.Text.RegularExpressions.Regex.Escape(token)}\b",
                " ");
        }

        residual = System.Text.RegularExpressions.Regex.Replace(residual, @"[^a-z0-9]+", " ").Trim();
        return residual.Length < 4;
    }

    public static string? ResolveEffectiveDiscoveryGoal(string? rawGoal, LeadAutomationReadinessPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (!IsGenericLeadGoal(rawGoal))
            return rawGoal!.Trim();

        var parts = new[] { plan.InferredOffer, plan.InferredBusinessName, plan.InferredServiceArea }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return parts.Length > 0 ? string.Join(" — ", parts) : null;
    }

    public static IReadOnlyList<OutreachGuidedStep> BuildGuidedStepPlan(
        LeadAutomationReadinessPlan plan,
        IReadOnlyList<string> autoCompletedSteps,
        string? crmNotice,
        bool immediateDiscoveryExecuted,
        string? immediateDiscoverySummary)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(autoCompletedSteps);

        var steps = new List<OutreachGuidedStep>();
        var stepNum = 1;

        // Step 1: Saved Logins & Accounts Scan
        var vaultStepStatus = plan.NeedsPasswordVaultImport ? "NeedsYourClick" : "Ready";
        var vaultInstructions = plan.NeedsPasswordVaultImport
            ? "Open Import Chrome passwords in Passwords & Secrets to load your saved browser logins, then click Scan accounts in Automated Lead Engine so Talavine matches accounts you already own."
            : $"Matched {plan.VaultLoginCount} saved login(s) in your Vault against your Accounts & Portals directory.";
        IReadOnlyList<OutreachActionLink> vaultLinks = plan.NeedsPasswordVaultImport
            ? [
                new OutreachActionLink("Import Chrome passwords", "/notes?system=secrets&walkthrough=import", true),
                new OutreachActionLink("Automated Lead Engine", "/portals?panel=lead-engine", true),
              ]
            : [new OutreachActionLink("Accounts & Portals", "/portals", true)];
        steps.Add(new OutreachGuidedStep(
            stepNum++,
            "Saved logins & accounts matched",
            vaultStepStatus,
            vaultInstructions,
            vaultLinks,
            RequiresUserClick: plan.NeedsPasswordVaultImport));

        // Step 2: Business Profile
        var profileStatus = plan.MissingBusinessProfileFields.Count == 0
            ? "Ready"
            : plan.HasBusinessProfile ? "Partial" : "NeedsYourInput";
        var profileSummary = plan.HasBusinessProfile
            ? $"{plan.BusinessProfilePopulatedCount} Business Profile field(s) saved locally"
              + (plan.InferredPrimaryDomain is not null ? $" (website domain: {plan.InferredPrimaryDomain})." : ".")
              + (plan.MissingBusinessProfileFields.Count > 0 ? $" Optional missing fields: {string.Join(", ", plan.MissingBusinessProfileFields)}." : "")
            : "Your Business Profile has no saved fields yet. Open Automated Lead Engine and click Draft profile from my accounts or Fill Business Profile.";
        steps.Add(new OutreachGuidedStep(
            stepNum++,
            "Business Profile (used to pre-fill signups & target leads)",
            profileStatus,
            profileSummary,
            [new OutreachActionLink("Automated Lead Engine", "/portals?panel=lead-engine", true)],
            RequiresUserClick: !plan.HasBusinessProfile));

        // Step 3: Immediate zero-cost lead discovery
        var discoveryStatus = immediateDiscoveryExecuted ? "RunningOrStarted" : "ReadyNow";
        var discoveryText = !string.IsNullOrWhiteSpace(immediateDiscoverySummary)
            ? immediateDiscoverySummary
            : "Zero-cost public web discovery can start immediately without paid API keys or waiting for domain warmup.";
        steps.Add(new OutreachGuidedStep(
            stepNum++,
            "Immediate zero-cost lead discovery",
            discoveryStatus,
            discoveryText,
            [new OutreachActionLink("Automated Lead Engine", "/portals?panel=lead-engine", true)],
            RequiresUserClick: false));

        // Step 4: CRM workspace connection
        var crmStatus = plan.CrmConnected && string.IsNullOrWhiteSpace(crmNotice)
            ? $"Connected ({plan.PlaybookCompletedSteps}/{plan.PlaybookTotalSteps} playbook step(s) done)"
            : plan.CrmConnected ? "NeedsSignInRefresh" : "NeedsConnect";
        var crmInstructions = plan.CrmConnected && string.IsNullOrWhiteSpace(crmNotice)
            ? "Your work CRM workspace is connected and ready to store secondary domains, verified leads, and Review-mode campaigns."
            : !string.IsNullOrWhiteSpace(crmNotice)
                ? crmNotice!
                : "Connect one work email account in CRM setup so Talavine CRM can protect your primary domain, verify emails, and run Review-first sequences.";
        IReadOnlyList<OutreachActionLink> crmLinks = plan.CrmConnected
            ? [new OutreachActionLink("CRM workspace", "/crm", true)]
            : [new OutreachActionLink("CRM setup", "/crm/setup", true)];
        steps.Add(new OutreachGuidedStep(
            stepNum++,
            "CRM workspace connection",
            crmStatus,
            crmInstructions,
            crmLinks,
            RequiresUserClick: !plan.CrmConnected || !string.IsNullOrWhiteSpace(crmNotice)));

        // Step 5: Third-party outreach accounts & saved logins
        var relevantProviders = plan.Providers
            .Where(p => p.Spec.IsDefaultStarterStack
                        || p.Status is OutreachProviderAccountStatus.ConnectedInCrm
                            or OutreachProviderAccountStatus.ExistingAccountNeedsCrmConnect
                            or OutreachProviderAccountStatus.WaitingUserCheckpoint)
            .ToArray();

        var providerLinks = relevantProviders.Select(item =>
        {
            var hasExisting = item.Status is OutreachProviderAccountStatus.ConnectedInCrm
                              or OutreachProviderAccountStatus.ExistingAccountNeedsCrmConnect;
            var useCrmConnect = item.Status == OutreachProviderAccountStatus.ExistingAccountNeedsCrmConnect
                                && plan.CrmConnected
                                && !string.IsNullOrWhiteSpace(item.CrmConnectUrl);
            var url = useCrmConnect ? item.CrmConnectUrl! : item.Spec.ResolveBrowserUrl(hasExisting);
            var actionVerb = item.Status == OutreachProviderAccountStatus.ConnectedInCrm
                ? $"{item.Spec.DisplayName} (Connected in CRM)"
                : useCrmConnect
                    ? $"Connect {item.Spec.DisplayName} in CRM"
                    : hasExisting
                        ? $"Open {item.Spec.DisplayName} console"
                        : $"Sign up for {item.Spec.DisplayName}";

            var apiKeyUrl = item.Status == OutreachProviderAccountStatus.ExistingAccountNeedsCrmConnect
                            && !string.Equals(item.Spec.ApiKeyOrConnectUrl, item.Spec.SignupOrConsoleUrl, StringComparison.OrdinalIgnoreCase)
                ? item.Spec.ApiKeyOrConnectUrl
                : null;

            return new OutreachActionLink(
                Label: actionVerb,
                Destination: url,
                IsInAppRoute: false,
                SavedVaultLoginLabel: item.SavedVaultLoginLabel,
                OwnerEmailHint: item.MatchedOwnerEmail,
                CostHint: item.Spec.CostHint,
                ApiKeyUrl: apiKeyUrl);
        }).ToArray();

        var allConnected = relevantProviders.All(p => p.Status == OutreachProviderAccountStatus.ConnectedInCrm);
        steps.Add(new OutreachGuidedStep(
            stepNum++,
            "Outreach accounts, logins & CRM links",
            allConnected ? "AllConnected" : "NeedsYourApproval",
            "Use the links below to sign up or connect each provider. For any new account, CAPTCHA checks, Terms of Service, creating a new password, and choosing a plan/credits stay with you in your browser.",
            providerLinks,
            RequiresUserClick: !allConnected));

        // Step 6: Domain protection & Review-mode guarantee
        var safetyText = !string.IsNullOrWhiteSpace(plan.PrimaryDomainSafetyWarning)
            ? $"{plan.PrimaryDomainSafetyWarning} All outbound campaigns always start in Review mode so nothing sends until you approve."
            : "Primary-domain protection is active, and all drafted outreach campaigns always start in Review mode before anything sends.";
        steps.Add(new OutreachGuidedStep(
            stepNum,
            "Secondary sending domain safety & Review-mode approval",
            string.IsNullOrWhiteSpace(plan.PrimaryDomainSafetyWarning) ? "Protected" : "ActionRequiredBeforeWarmup",
            safetyText,
            [new OutreachActionLink("Automated Lead Engine", "/portals?panel=lead-engine", true)],
            RequiresUserClick: !string.IsNullOrWhiteSpace(plan.PrimaryDomainSafetyWarning)));

        return steps;
    }

    public static string FormatChatGuideMarkdown(
        LeadAutomationReadinessPlan plan,
        IReadOnlyList<string> autoCompletedSteps,
        IReadOnlyList<OutreachGuidedStep> steps)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(autoCompletedSteps);
        ArgumentNullException.ThrowIfNull(steps);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("### What Talavine just did automatically");
        if (autoCompletedSteps.Count == 0)
        {
            sb.AppendLine("- Evaluated your Business Profile, Accounts & Portals, saved Vault logins, and CRM workspace.");
        }
        else
        {
            foreach (var item in autoCompletedSteps)
            {
                sb.AppendLine($"- {item}");
            }
        }

        var matchedWithVault = plan.Providers.Where(p => p.HasSavedVaultLogin).ToArray();
        if (matchedWithVault.Length > 0)
        {
            var labels = matchedWithVault.Select(p =>
            {
                var hint = FirstNonEmpty(p.MatchedOwnerEmail, p.SavedVaultLoginLabel);
                return hint is null ? p.Spec.DisplayName : $"{p.Spec.DisplayName} ({hint})";
            });
            sb.AppendLine($"- **Saved logins ready in Vault:** {string.Join(", ", labels)}");
        }

        sb.AppendLine();
        sb.AppendLine("### Your step-by-step checklist");
        foreach (var step in steps)
        {
            sb.AppendLine($"{step.StepNumber}. **{step.Title}** — {step.PlainInstructions}");
            foreach (var link in step.Links)
            {
                if (link.IsInAppRoute)
                {
                    sb.AppendLine($"   - Open **{link.Label}** using the Talavine link below.");
                }
                else
                {
                    var extras = new List<string>();
                    if (!string.IsNullOrWhiteSpace(link.SavedVaultLoginLabel) || !string.IsNullOrWhiteSpace(link.OwnerEmailHint))
                    {
                        var loginNote = !string.IsNullOrWhiteSpace(link.OwnerEmailHint)
                            ? $"Saved login in Vault: `{link.OwnerEmailHint}`"
                            : $"Saved login in Vault: {link.SavedVaultLoginLabel}";
                        extras.Add(loginNote);
                    }
                    if (!string.IsNullOrWhiteSpace(link.ApiKeyUrl))
                    {
                        extras.Add($"API key page: [get key]({link.ApiKeyUrl})");
                    }
                    if (!string.IsNullOrWhiteSpace(link.CostHint))
                    {
                        extras.Add(link.CostHint);
                    }
                    var suffix = extras.Count > 0 ? $" — {string.Join(" · ", extras)}" : "";
                    sb.AppendLine($"   - [{link.Label}]({link.Destination}){suffix}");
                }
            }
        }

        sb.AppendLine();
        sb.AppendLine("> **Tip:** Reply *\"prepare Apollo\"* (or Google Workspace, Cloudflare, MillionVerifier, or Instantly) and I'll open that signup page and auto-fill your saved Business Profile fields before pausing for CAPTCHA, Terms, password setup, or billing.");
        sb.AppendLine();
        sb.AppendLine("Open in Talavine: Automated Lead Engine · Import Chrome passwords · CRM workspace · CRM setup · Accounts & Portals");

        return sb.ToString().TrimEnd();
    }

    private static OutreachVaultSignal? FindMatchingVaultSignal(
        IReadOnlyList<OutreachVaultSignal>? signals,
        OutreachProviderSpec spec)
    {
        if (signals is null || signals.Count == 0)
            return null;

        foreach (var sig in signals)
        {
            var norm = ColdOutreachPolicies.TryNormalizeDomain(sig.Domain);
            if (!string.IsNullOrWhiteSpace(norm) && OutreachProviderCatalog.VaultDomainMatchesSpec(norm, spec))
                return sig;
        }
        return null;
    }

    private static PortalAccountRecord? FindMatchingPortal(
        IReadOnlyList<PortalAccountRecord> portals,
        OutreachProviderSpec spec)
        => portals.FirstOrDefault(portal => OutreachProviderCatalog.PortalMatchesSpec(portal, spec));

    private static bool DomainSetMatchesSpec(IReadOnlySet<string> domains, OutreachProviderSpec spec)
    {
        foreach (var raw in domains)
        {
            var normalized = ColdOutreachPolicies.TryNormalizeDomain(raw);
            if (string.IsNullOrWhiteSpace(normalized))
                continue;
            if (OutreachProviderCatalog.VaultDomainMatchesSpec(normalized, spec))
                return true;
        }
        return false;
    }

    private static bool IsConnectedInCrm(
        OutreachProviderSpec spec,
        IReadOnlySet<string> crmIds,
        PlaybookRunSnapshot? playbook)
    {
        if (crmIds.Contains(spec.ProviderId)
            || (!string.IsNullOrWhiteSpace(spec.CrmConnectProviderSlug) && crmIds.Contains(spec.CrmConnectProviderSlug)))
        {
            return true;
        }

        if (playbook is null)
            return false;

        if (spec.Role == OutreachProviderRole.DomainRegistrarAndDns && IsStepCompleted(playbook, "dns-and-redirect"))
            return true;

        var stepEvidence = string.Join(" ", playbook.Steps.Select(s => s.LiveEvidenceSummary ?? string.Empty));
        if (spec.Role == OutreachProviderRole.EmailVerifier
            && stepEvidence.Contains(spec.DisplayName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static OutreachRoleReadinessSummary BuildRoleSummary(
        OutreachProviderRole role,
        IReadOnlyList<OutreachProviderReadinessItem> items,
        PlaybookRunSnapshot? playbook)
    {
        var roleItems = items.Where(i => i.Spec.Role == role).ToArray();
        var connected = roleItems.FirstOrDefault(i => i.Status == OutreachProviderAccountStatus.ConnectedInCrm);
        var existing = roleItems.FirstOrDefault(i => i.Status is OutreachProviderAccountStatus.ExistingAccountNeedsCrmConnect or OutreachProviderAccountStatus.WaitingUserCheckpoint);

        var (title, blocksColdSend, stepSatisfied) = role switch
        {
            OutreachProviderRole.DomainRegistrarAndDns => (
                "Secondary Domain & DNS",
                true,
                IsStepCompleted(playbook, "domains-and-shield") && IsStepCompleted(playbook, "dns-and-redirect")),
            OutreachProviderRole.SendingMailboxHost => (
                "Sending Mailboxes (Secondary Domain)",
                true,
                IsStepCompleted(playbook, "sending-mailboxes")),
            OutreachProviderRole.EmailVerifier => (
                "Email Bounce Verifier",
                true,
                false),
            OutreachProviderRole.LeadDataSource => (
                "Contact Database (Optional)",
                false,
                IsStepCompleted(playbook, "verified-leads-and-review-batch")),
            OutreachProviderRole.WarmupSequencer => (
                "Inbox Warmup & Sequence Pool",
                true,
                IsStepCompleted(playbook, "warmup-and-verifier")),
            _ => ("Provider", true, false),
        };

        var isSatisfied = connected is not null || stepSatisfied;
        var satisfiedBy = connected?.Spec.ProviderId;
        var summary = isSatisfied
            ? connected is not null
                ? $"Connected via {connected.Spec.DisplayName}."
                : "Verified in CRM Cold Outreach playbook."
            : existing is not null
                ? $"{existing.Spec.DisplayName} account found — connect it to CRM to verify this step."
                : $"Needs {title} setup ({roleItems.First(i => i.Spec.IsDefaultStarterStack).Spec.DisplayName} recommended).";

        return new OutreachRoleReadinessSummary(
            Role: role,
            RoleTitle: title,
            IsSatisfied: isSatisfied,
            SatisfiedByProviderId: satisfiedBy,
            Summary: summary,
            BlocksColdSending: blocksColdSend,
            BlocksImmediateLeadDiscovery: false);
    }

    private static bool IsStepCompleted(PlaybookRunSnapshot? playbook, string stepId)
        => playbook?.Steps.Any(s =>
            string.Equals(s.StepId, stepId, StringComparison.OrdinalIgnoreCase)
            && s.Status == PlaybookStepStatus.Completed) == true;

    private static string? BuildCrmConnectUrl(string? crmBaseUrl, OutreachProviderSpec spec)
    {
        if (string.IsNullOrWhiteSpace(crmBaseUrl))
            return null;

        var path = spec.CrmConnectProviderSlug is not null
            ? $"/business/outreach/connect/{spec.CrmConnectProviderSlug}/setup"
            : spec.Role is OutreachProviderRole.EmailVerifier or OutreachProviderRole.LeadDataSource
                ? "/settings/data-providers"
                : "/business/outreach";

        return PlaybookPolicies.CombineOrigin(crmBaseUrl, path);
    }

    private static string DescribeProviderNextAction(
        OutreachProviderSpec spec,
        OutreachProviderAccountStatus status,
        bool crmConnected,
        bool hasVaultLogin)
    {
        return status switch
        {
            OutreachProviderAccountStatus.ConnectedInCrm =>
                "Connected and verified in CRM.",
            OutreachProviderAccountStatus.WaitingUserCheckpoint =>
                "Browser checkpoint is waiting for your approval — complete CAPTCHA, Terms, password creation, and plan choice in Chrome, then click Resume.",
            OutreachProviderAccountStatus.ExistingAccountNeedsCrmConnect =>
                crmConnected
                    ? $"{(hasVaultLogin ? "Saved login + portal account matched." : "Portal account matched.")} Open CRM connect to link {spec.DisplayName}.{(string.IsNullOrWhiteSpace(spec.CrmConnectionHint) ? "" : " " + spec.CrmConnectionHint)}"
                    : $"{(hasVaultLogin ? "Saved login + portal account matched." : "Portal account matched.")} Connect a work email to CRM to link {spec.DisplayName}.{(string.IsNullOrWhiteSpace(spec.CrmConnectionHint) ? "" : " " + spec.CrmConnectionHint)}",
            OutreachProviderAccountStatus.AccountNeedsSetup =>
                $"Open {spec.DisplayName} signup (auto-fills your Business Profile where applicable; CAPTCHA, Terms, password, and plan choices stay with you), then link to CRM.",
            _ =>
                $"Optional alternative if you already use {spec.DisplayName}.",
        };
    }

    private static IReadOnlyList<(string Email, string Domain, int Weight)> CollectCorporateEmails(
        IReadOnlyList<PortalAccountRecord> portals,
        string? crmAccountEmail,
        out bool usedPortals,
        out bool usedCrmEmail)
    {
        usedPortals = false;
        usedCrmEmail = false;
        var counts = new Dictionary<string, (string Domain, int Weight)>(StringComparer.OrdinalIgnoreCase);

        void AddEmail(string? rawEmail, int weight)
        {
            if (string.IsNullOrWhiteSpace(rawEmail)) return;
            var clean = rawEmail.Trim();
            var at = clean.IndexOf('@');
            if (at <= 0 || at >= clean.Length - 1) return;
            var domain = ColdOutreachPolicies.TryNormalizeDomain(clean[(at + 1)..]);
            if (string.IsNullOrWhiteSpace(domain) || ConsumerFreemailHosts.Contains(domain)) return;

            if (counts.TryGetValue(clean, out var existing))
                counts[clean] = (domain, existing.Weight + weight);
            else
                counts[clean] = (domain, weight);
        }

        if (!string.IsNullOrWhiteSpace(crmAccountEmail))
        {
            var before = counts.Count;
            AddEmail(crmAccountEmail, 10);
            usedCrmEmail = counts.Count > before || counts.ContainsKey(crmAccountEmail.Trim());
        }

        foreach (var portal in portals.Where(p => p.DeletedAtUtc is null && p.Status != PortalAccountStatus.Archived))
        {
            if (string.IsNullOrWhiteSpace(portal.OwnerEmailAddress)) continue;
            var weight = portal.Scope == PortalAccountScope.Work ? 3 : 1;
            var before = counts.Count;
            AddEmail(portal.OwnerEmailAddress, weight);
            if (counts.Count > before || counts.ContainsKey(portal.OwnerEmailAddress.Trim()))
                usedPortals = true;
        }

        return counts
            .OrderByDescending(kv => kv.Value.Weight)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => (kv.Key, kv.Value.Domain, kv.Value.Weight))
            .ToArray();
    }

    private static string? PickPrimaryCorporateDomain(
        IReadOnlyList<(string Email, string Domain, int Weight)> corporateEmails,
        string? crmAccountEmail,
        string? marketingBriefText)
    {
        if (!string.IsNullOrWhiteSpace(crmAccountEmail))
        {
            var at = crmAccountEmail.IndexOf('@');
            if (at > 0 && at < crmAccountEmail.Length - 1)
            {
                var crmDomain = ColdOutreachPolicies.TryNormalizeDomain(crmAccountEmail[(at + 1)..]);
                if (!string.IsNullOrWhiteSpace(crmDomain) && !ConsumerFreemailHosts.Contains(crmDomain))
                    return crmDomain;
            }
        }

        var briefUrlDomain = ColdOutreachPolicies.TryNormalizeDomain(ExtractWebsiteFromBrief(marketingBriefText));
        if (!string.IsNullOrWhiteSpace(briefUrlDomain) && !ConsumerFreemailHosts.Contains(briefUrlDomain))
            return briefUrlDomain;

        return corporateEmails
            .GroupBy(e => e.Domain, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Sum(x => x.Weight))
            .Select(g => g.Key)
            .FirstOrDefault();
    }

    private static string? ResolveSuggestedWebsite(string? inferredDomain, string? marketingBriefText)
    {
        var fromBrief = ExtractWebsiteFromBrief(marketingBriefText);
        if (!string.IsNullOrWhiteSpace(fromBrief))
            return fromBrief;

        if (!string.IsNullOrWhiteSpace(inferredDomain) && !ConsumerFreemailHosts.Contains(inferredDomain))
            return $"https://{inferredDomain}";

        return null;
    }

    private static string? PickBestEmail(
        IReadOnlyList<(string Email, string Domain, int Weight)> corporateEmails,
        string? crmAccountEmail,
        string? domainFilter,
        bool preferSupportAddress)
    {
        var candidates = string.IsNullOrWhiteSpace(domainFilter)
            ? corporateEmails
            : corporateEmails.Where(e => string.Equals(e.Domain, domainFilter, StringComparison.OrdinalIgnoreCase)).ToArray();

        if (candidates.Count == 0)
            candidates = corporateEmails;

        if (preferSupportAddress)
        {
            var supportMatch = candidates.FirstOrDefault(e =>
                e.Email.StartsWith("support@", StringComparison.OrdinalIgnoreCase)
                || e.Email.StartsWith("hello@", StringComparison.OrdinalIgnoreCase)
                || e.Email.StartsWith("info@", StringComparison.OrdinalIgnoreCase)
                || e.Email.StartsWith("contact@", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(supportMatch.Email))
                return supportMatch.Email;
        }

        if (!preferSupportAddress && !string.IsNullOrWhiteSpace(crmAccountEmail))
            return crmAccountEmail.Trim();

        return candidates.FirstOrDefault().Email;
    }

    private static string? ExtractWebsiteFromBrief(string? brief)
    {
        if (string.IsNullOrWhiteSpace(brief)) return null;
        var matches = System.Text.RegularExpressions.Regex.Matches(
            brief,
            @"https?://([a-z0-9](?:[a-z0-9\-]*[a-z0-9])?(?:\.[a-z0-9\-]+)+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        foreach (System.Text.RegularExpressions.Match m in matches)
        {
            var host = ColdOutreachPolicies.TryNormalizeDomain(m.Groups[1].Value);
            if (string.IsNullOrWhiteSpace(host) || ConsumerFreemailHosts.Contains(host))
                continue;
            if (OutreachProviderCatalog.MatchDomain(host) is not null)
                continue;
            if (host.EndsWith("example.com", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".example", StringComparison.OrdinalIgnoreCase))
                continue;
            return $"https://{host}";
        }

        return null;
    }

    private static string? ExtractLegalEntityFromBrief(string? brief)
    {
        if (string.IsNullOrWhiteSpace(brief)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(
            brief,
            @"\b([A-Z][A-Za-z0-9&'’.\- ]{1,50}?\s+(?:LLC|L\.L\.C\.|Inc\.|Incorporated|Corp\.|Corporation|Ltd\.|Limited|LLP|PLLC))(?:\b|(?=[""',.)\s]))");
        if (!m.Success) return null;
        var clean = System.Text.RegularExpressions.Regex.Replace(m.Groups[1].Value, @"[ \t]+", " ").Trim();
        return clean.Length is >= 4 and <= 80 ? clean : null;
    }

    private static string? ExtractBrandName(string? brief, string? domain, string? legalName)
    {
        if (!string.IsNullOrWhiteSpace(brief))
        {
            foreach (var rawLine in brief.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.StartsWith('#'))
                {
                    var heading = line.TrimStart('#').Trim();
                    var colonIdx = heading.IndexOf(':');
                    if (colonIdx > 0) heading = heading[..colonIdx].Trim();
                    var words = heading.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (words.Length is >= 1 and <= 4 && !heading.Contains("kit", StringComparison.OrdinalIgnoreCase))
                        return heading;
                    if (words.Length > 0 && words[0].Length is >= 2 and <= 30 && !words[0].Equals("Marketing", StringComparison.OrdinalIgnoreCase))
                        return words[0];
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(domain))
        {
            var stem = domain.Split('.')[0];
            if (!string.IsNullOrWhiteSpace(stem))
            {
                var parts = stem.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => char.ToUpperInvariant(p[0]) + p[1..]);
                var formatted = string.Join(" ", parts);
                if (!string.IsNullOrWhiteSpace(formatted))
                    return formatted;
            }
        }

        if (!string.IsNullOrWhiteSpace(legalName))
            return legalName.Trim();

        return null;
    }

    private static string? ExtractCountryFromBrief(string? brief)
    {
        if (string.IsNullOrWhiteSpace(brief)) return null;
        if (System.Text.RegularExpressions.Regex.IsMatch(brief, @"\bUnited States\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return "United States";
        if (System.Text.RegularExpressions.Regex.IsMatch(brief, @"\bCanada\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return "Canada";
        if (System.Text.RegularExpressions.Regex.IsMatch(brief, @"\bUnited Kingdom\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return "United Kingdom";
        if (System.Text.RegularExpressions.Regex.IsMatch(brief, @"\bAustralia\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return "Australia";
        return null;
    }

    private static string? ExtractOfferSummaryFromBrief(string? brief)
    {
        if (string.IsNullOrWhiteSpace(brief)) return null;
        var lines = brief.Split(['\r', '\n']);
        string[] sectionMarkers = ["one-line promise", "elevator pitch", "summary", "about us", "what we do", "overview"];

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim().TrimStart('#', '*', '-', ' ').Trim();
            if (sectionMarkers.Any(m => trimmed.Contains(m, StringComparison.OrdinalIgnoreCase)))
            {
                for (var j = i + 1; j < lines.Length && j <= i + 4; j++)
                {
                    var candidate = lines[j].Trim().TrimStart('#', '*', '-', '>').Trim();
                    if (candidate.Length >= 25 && !candidate.StartsWith('|'))
                        return TruncateAtBoundary(candidate, 320);
                }
            }
        }

        foreach (var raw in lines)
        {
            var candidate = raw.Trim();
            if (candidate.Length < 30 || candidate.StartsWith('#') || candidate.StartsWith('|') || candidate.StartsWith("---"))
                continue;
            if (candidate.StartsWith("Prepared ", StringComparison.OrdinalIgnoreCase) || candidate.StartsWith("Working draft", StringComparison.OrdinalIgnoreCase))
                continue;
            return TruncateAtBoundary(candidate.TrimStart('-', '*', '>').Trim(), 320);
        }

        return null;
    }

    private static string? ExtractTargetAudienceFromBrief(string? brief)
    {
        if (string.IsNullOrWhiteSpace(brief)) return null;
        string[] markers = ["beachhead", "target audience", "ideal customer", "icp", "who they are", "targeting:"];
        var lines = brief.Split(['\r', '\n']);

        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i].Trim();
            var clean = raw.TrimStart('#', '*', '-', ' ').Trim();
            var colonIdx = clean.IndexOf(':');
            if (colonIdx > 0)
            {
                var label = clean[..colonIdx].Replace("*", "", StringComparison.Ordinal).Trim();
                if (markers.Any(m => label.Contains(m, StringComparison.OrdinalIgnoreCase)))
                {
                    var remainder = clean[(colonIdx + 1)..].Replace("*", "", StringComparison.Ordinal).Trim();
                    if (remainder.Length >= 10)
                        return TruncateAtBoundary(remainder, 220);
                }
            }

            if (raw.StartsWith('#') && markers.Any(m => clean.Contains(m, StringComparison.OrdinalIgnoreCase)))
            {
                for (var j = i + 1; j < lines.Length && j <= i + 4; j++)
                {
                    var next = lines[j].Trim().TrimStart('-', '*', ' ').Replace("[assumption]", "", StringComparison.OrdinalIgnoreCase).Trim();
                    if (next.Length >= 10 && !next.StartsWith('#'))
                        return TruncateAtBoundary(next, 220);
                }
            }
        }

        return null;
    }

    private static string TruncateAtBoundary(string value, int maxLength)
    {
        var singleLine = System.Text.RegularExpressions.Regex.Replace(value, @"\s+", " ").Trim();
        if (singleLine.Length <= maxLength)
            return singleLine;

        var slice = singleLine[..maxLength];
        var lastPeriod = slice.LastIndexOf('.');
        if (lastPeriod > maxLength / 2)
            return slice[..(lastPeriod + 1)];

        var lastSpace = slice.LastIndexOf(' ');
        return (lastSpace > maxLength / 2 ? slice[..lastSpace] : slice).TrimEnd() + "…";
    }

    private static string? InferPrimaryDomain(BusinessIdentityProfile? profile)
    {
        if (profile is null)
            return null;

        var fromWebsite = ColdOutreachPolicies.TryNormalizeDomain(profile.WebsiteUrl);
        if (!string.IsNullOrWhiteSpace(fromWebsite) && !ConsumerFreemailHosts.Contains(fromWebsite))
            return fromWebsite;

        foreach (var email in new[] { profile.BillingEmail, profile.SupportEmail })
        {
            if (string.IsNullOrWhiteSpace(email))
                continue;
            var at = email.IndexOf('@');
            if (at <= 0 || at == email.Length - 1)
                continue;
            var domain = ColdOutreachPolicies.TryNormalizeDomain(email[(at + 1)..]);
            if (!string.IsNullOrWhiteSpace(domain) && !ConsumerFreemailHosts.Contains(domain))
                return domain;
        }

        return null;
    }

    private static string? FormatServiceArea(BusinessIdentityProfile? profile)
    {
        if (profile is null)
            return null;

        var parts = new[] { profile.City, profile.StateOrProvince, profile.Country }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim())
            .ToArray();

        return parts.Length == 0 ? null : string.Join(", ", parts);
    }

    private static string? FirstNonEmpty(params string?[] candidates)
        => candidates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))?.Trim();

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
