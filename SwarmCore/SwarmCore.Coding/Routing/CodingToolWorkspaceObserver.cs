using SwarmCore.Agent.Catalog;

namespace SwarmCore.Coding.Routing;

internal sealed class CodingToolWorkspaceObserver : IToolWorkspaceObserver
{
    public static CodingToolWorkspaceObserver Shared { get; } = new();

    public async Task<IToolWorkspaceObservation?> BeginAsync(string? workspaceRoot, string toolId, ToolSideEffect effect, CancellationToken ct)
    {
        if (effect is not (ToolSideEffect.Exec or ToolSideEffect.WritesLocal or ToolSideEffect.Destructive)
            || WorkspaceObservation.Begin(workspaceRoot) is not { } observation) return null;
        try
        {
            var before = toolId == "shell.exec" && effect == ToolSideEffect.Exec
                ? await WorkspaceChangeSnapshot.CaptureAsync(workspaceRoot, ct).ConfigureAwait(false) : null;
            return new Call(observation, before);
        }
        catch
        {
            observation.Dispose();
            throw;
        }
    }

    private sealed class Call(WorkspaceObservation observation, WorkspaceChangeSnapshot? before) : IToolWorkspaceObservation
    {
        public async Task<bool> HasChangedAsync(CancellationToken ct)
            => before is not null && await before.HasChangedAsync(ct).ConfigureAwait(false) && observation.Complete();

        public void Dispose() => observation.Dispose();
    }
}
