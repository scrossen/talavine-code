namespace SwarmCore.Chat.Components;

/// <summary>The host binds a source to one checked task and project folder. The panel calls it off the UI dispatcher.</summary>
public interface ICheckoutPreparationSource
{
    string RelativeDirectory { get; }
    Task<CheckoutPreparationView> ReadAsync(CancellationToken ct);
    Task<CheckoutPreparationActivityView?> ReadActivityAsync(CancellationToken ct);
    Task<Guid> StartAsync(long expectedVersion);
    Task StopAsync(Guid runId);
    Task InspectAsync(long expectedVersion);
    Task RestoreAsync(long expectedVersion, Guid revisionId);
}

public sealed record CheckoutPreparationView(long Version, Guid? ActiveRevisionId,
    IReadOnlyList<CheckoutPreparationRevisionView> Revisions, bool NeedsInspection, bool CanInspect, CheckoutPreparationActivityView? Activity)
{
    public CheckoutPreparationPendingCommandView? PendingCommand { get; init; }
}

public sealed record CheckoutPreparationPendingCommandView(Guid InvocationId, string Label, string? CommandRunId);

public sealed record CheckoutPreparationRevisionView(Guid Id, DateTimeOffset VerifiedAt, bool Compatible)
{
    public CheckoutPreparationRouteView? StartingRoute { get; init; }
    public CheckoutPreparationRouteView? ActualRoute { get; init; }
}

public sealed record CheckoutPreparationRouteView(string Lane, string Provider, string Model);

public sealed record CheckoutPreparationActivityView(Guid RunId, string RelativeDirectory, string Phase, int Step,
    int TotalSteps, string? Message, CheckoutPreparationResultView? Result);

public sealed record CheckoutPreparationResultView(bool Replayed, string ReportKind, int Passed, int Skipped)
{
    public CheckoutPreparationRouteView? StartingRoute { get; init; }
    public CheckoutPreparationRouteView? ActualRoute { get; init; }
}
