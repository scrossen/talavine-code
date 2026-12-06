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
}

public interface IWorkspacePlanReader
{
    Task<string?> GetPlanCodeAsync(CancellationToken cancellationToken = default);
    Task<bool> CanStartPaidWorkAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
}
