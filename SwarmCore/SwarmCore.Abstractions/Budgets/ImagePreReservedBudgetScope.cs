using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.Abstractions.Budgets;

/// <summary>The trusted image host owns this already-dispatched durable reservation and its settlement.</summary>
public sealed record ImagePreReservedBudgetContext(MissionBudgetExecutionContext Owner, string OperationId,
    string Provider, string Model, string PromptSha256, string AspectRatio, LlmImagePriceQuote PriceQuote)
{
    private int claimed;
    public bool TryClaimForPhysicalCall() => Interlocked.CompareExchange(ref claimed, 1, 0) == 0;
}

/// <summary>Narrow handoff for one exact image call. Other model calls retain ordinary physical accounting.</summary>
public static class ImagePreReservedBudgetScope
{
    private static readonly AsyncLocal<ImagePreReservedBudgetContext?> Ambient = new();
    public static ImagePreReservedBudgetContext? Current => Ambient.Value;
    public static IDisposable Enter(ImagePreReservedBudgetContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var previous = Ambient.Value; Ambient.Value = context; return new Restore(previous);
    }
    private sealed class Restore(ImagePreReservedBudgetContext? previous) : IDisposable
    { public void Dispose() => Ambient.Value = previous; }
}
