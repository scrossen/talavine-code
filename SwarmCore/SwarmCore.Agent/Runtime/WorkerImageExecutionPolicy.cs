namespace SwarmCore.Agent.Runtime;

/// <summary>Host-sealed paid image authority. Models never choose its route, account or reservation terms.</summary>
public sealed record WorkerImageExecutionPolicy
{
    public int SchemaVersion { get; init; } = 1;
    public required Guid WorkspaceId { get; init; }
    public required Guid CycleId { get; init; }
    public required Guid EmployeeId { get; init; }
    public required string Provider { get; init; }
    public required string Model { get; init; }
    public required Guid BudgetProfileId { get; init; }
    public required Guid BudgetOwnerMissionId { get; init; }
    public required string BudgetReference { get; init; }
    public required string BudgetUtcDate { get; init; }
    public required decimal DailyCloudLimitUsd { get; init; }
    public required decimal PerCallReservationUsd { get; init; }
    public required string PriceVersion { get; init; }
    public int MaximumImageBytes { get; init; } = 12 * 1024 * 1024;
    public IReadOnlyList<string> AllowedAspectRatios { get; init; } = ["16:9"];

    public void Validate()
    {
        if (SchemaVersion != 1 || WorkspaceId == Guid.Empty || CycleId == Guid.Empty || EmployeeId == Guid.Empty
            || BudgetProfileId == Guid.Empty || BudgetOwnerMissionId == Guid.Empty
            || string.IsNullOrWhiteSpace(Provider) || Provider.Length > 120 || string.IsNullOrWhiteSpace(Model) || Model.Length > 300
            || string.IsNullOrWhiteSpace(BudgetReference) || BudgetReference.Length > 300
            || !DateOnly.TryParseExact(BudgetUtcDate, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _)
            || DailyCloudLimitUsd <= 0 || PerCallReservationUsd <= 0 || PerCallReservationUsd > DailyCloudLimitUsd
            || string.IsNullOrWhiteSpace(PriceVersion) || PriceVersion.Length > 300
            || MaximumImageBytes is < 1 or > 12 * 1024 * 1024 || AllowedAspectRatios is null || AllowedAspectRatios.Count is < 1 or > 7
            || AllowedAspectRatios.Distinct(StringComparer.Ordinal).Count() != AllowedAspectRatios.Count
            || AllowedAspectRatios.Any(a => a is not ("1:1" or "16:9" or "9:16" or "4:3" or "3:4" or "3:2" or "2:3")))
            throw new InvalidOperationException("The host image execution policy is invalid.");
    }
}
