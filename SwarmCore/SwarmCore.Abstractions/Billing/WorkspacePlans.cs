namespace SwarmCore.Abstractions.Billing;

/// <summary>Commercial units shared by checkout and workspace hosts.</summary>
public static class WorkspacePlans
{
    public const string Crm = "crm-seat";
    public const string Growth = "growth-workspace-v1";
    public const string TalavineDesktop = "talavine-desktop-v1";
    public const string BuilderPack = "talavine-builder-pack-v1";
    public const string SwarmSpan = "swarmspan-onetime-v2";

    public const int CrmMonthlyPerSeatCents = 3900;
    public const int CrmAnnualPerSeatCents = 34800;
    public const int CrmTrialDays = 14;

    public const int TalavineDesktopMonthlyCents = 1900;
    public const int TalavineDesktopAnnualCents = 18000;
    public const int TalavineDesktopOneTimeCents = 14900;
    public const int TalavineDesktopTrialDays = 14;

    public const int SwarmSpanOneTimeCents = 2900;
    public const int BuilderPackAnnualCents = 9900;

    public const int GrowthMonthlyCents = 9900;
    public const int GrowthOperators = 3;
    public const int GrowthProspectsPerSearch = 100;
    public const int GrowthLookupsPerMonth = 1000;

    public static bool IsGrowth(string? code) => string.Equals(code, Growth, StringComparison.Ordinal);
    public static int CheckoutQuantity(string? code, int seats) => IsGrowth(code) ? 1 : Math.Max(1, seats);
    public static int OperatorLimit(string? code, int quantity) => IsGrowth(code) ? GrowthOperators : quantity;

    public static int CrmPerSeatCents(string? interval) =>
        string.Equals(interval?.Trim(), "year", StringComparison.OrdinalIgnoreCase)
            ? CrmAnnualPerSeatCents
            : CrmMonthlyPerSeatCents;

    public static int CrmUpgradeTotalCents(int seats, string? interval) =>
        Math.Max(1, seats) * CrmPerSeatCents(interval);
}

public interface IWorkspacePlanReader
{
    Task<string?> GetPlanCodeAsync(CancellationToken cancellationToken = default);
    Task<bool> CanStartPaidWorkAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
}

/// <summary>Plain-language upgrade pitch shown when a Growth workspace opens a full-CRM capability.</summary>
public sealed record WorkspaceUpgradePitch(
    string Headline,
    string Summary,
    IReadOnlyList<string> Highlights);

/// <summary>Resolves tailored upgrade copy for a gated CRM path without hardcoding brand or tenant specifics.</summary>
public static class WorkspaceUpgradeCatalog
{
    private static readonly WorkspaceUpgradePitch OutreachPitch = new(
        "Unlock Cold outreach with Talavine CRM",
        "Keep every prospect and draft you already built in Growth, and add automated domain verification, warmed inboxes, and plain-text outreach queues.",
        [
            "Attach secondary domains with live DNS, SPF, DKIM, DMARC, and 301 redirect checks",
            "14-day inbox warmup ramp with automatic 2% hard-bounce protection",
            "Plain-text outreach sequences with human review before anything sends"
        ]);

    private static readonly WorkspaceUpgradePitch PlaybooksPitch = new(
        "Unlock Process playbooks with Talavine CRM",
        "Turn your Growth leads into a complete sales, outreach, and support system with guided wizards verified against live workspace data.",
        [
            "Step-by-step guided setup wizards with live checks and 1-click copy values",
            "Run playbooks on screen or by talking to Talavine Desktop and connected AI assistants",
            "Keep all existing Growth prospects, drafts, and logins intact with zero migration"
        ]);

    private static readonly WorkspaceUpgradePitch DefaultPitch = new(
        "Upgrade to Full Talavine CRM",
        "Your Growth workspace unlocks into the full CRM in one click — same address, same logins, and every prospect and draft preserved.",
        [
            "Cold outreach & Process playbooks with live domain, DNS, and mailbox wizards",
            "Full contacts, deals pipeline, follow-ups, support tickets, orders, and billing",
            "Two-way sync with Talavine Desktop, Talavine Code, and connected MCP assistants"
        ]);

    public static WorkspaceUpgradePitch DescribeForPath(string? path)
    {
        var normalized = (path ?? string.Empty).Split('?', '#')[0].TrimEnd('/');
        if (normalized.StartsWith("/business/outreach", StringComparison.OrdinalIgnoreCase))
            return OutreachPitch;
        if (normalized.StartsWith("/business/playbooks", StringComparison.OrdinalIgnoreCase))
            return PlaybooksPitch;
        return DefaultPitch;
    }
}
