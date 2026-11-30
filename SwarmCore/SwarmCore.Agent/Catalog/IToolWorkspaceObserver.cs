using Microsoft.Extensions.Logging;

namespace SwarmCore.Agent.Catalog;

/// <summary>Optional host evidence about workspace changes during an admitted tool call.</summary>
public interface IToolWorkspaceObserver
{
    Task<IToolWorkspaceObservation?> BeginAsync(string? workspaceRoot, string toolId, ToolSideEffect effect, CancellationToken ct);
}

public interface IToolWorkspaceObservation : IDisposable
{
    Task<bool> HasChangedAsync(CancellationToken ct);
}

/// <summary>Optional diagnostics must never change the caller's dispatch receipt.</summary>
internal sealed class ToolWorkspaceObservation(IToolWorkspaceObservation inner, ILogger logger) : IDisposable
{
    internal static async Task<ToolWorkspaceObservation?> BeginAsync(IToolWorkspaceObserver? observer,
        string? root, ToolDescriptor tool, object input, ILogger logger, CancellationToken ct)
    {
        if (observer is null) return null;
        try
        {
            var observation = await observer.BeginAsync(root, tool.ToolId, tool.EffectiveSideEffect(input), ct).ConfigureAwait(false);
            return observation is null ? null : new(observation, logger);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Could not establish workspace change evidence for {Tool}", tool.ToolId);
            return null;
        }
    }

    internal async Task<bool> HasChangedAsync(CancellationToken ct)
    {
        try { return await inner.HasChangedAsync(ct).ConfigureAwait(false); }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not verify workspace change after tool dispatch");
            return false;
        }
    }

    public void Dispose()
    {
        try { inner.Dispose(); }
        catch (Exception ex) { logger.LogDebug(ex, "Could not close workspace observation"); }
    }
}
