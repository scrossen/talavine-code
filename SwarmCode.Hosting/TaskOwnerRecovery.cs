using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding;

namespace SwarmCode.Hosting;

public sealed class TaskRecoveryRequiredException(string reason) : InvalidOperationException(reason);

public static class TaskOwnerRecovery
{
    public static async Task CheckAsync(IServiceProvider services, string taskId, CancellationToken ct)
    {
        if (services.GetService<SwarmCodeDataPaths>() is { } paths)
            new FileTaskControlJournal(paths, taskId).Recover(new FileConversationJobStore(paths));
        var journal = services.GetService<IPendingToolCallJournal>();
        if (journal is not null)
        {
            var calls = await journal.LoadAsync(taskId, ct).ConfigureAwait(false);
            if (calls.Any(c => c.StartedUtc is not null && c.SideEffect != ToolSideEffect.ReadOnly))
            {
                // Provider call IDs can repeat, so a receipt in an older batch cannot settle this journal.
                throw new TaskRecoveryRequiredException("A previous tool started and its journal is still open. Inspect its result before resuming.");
            }
        }
        using var scope = services.CreateScope();
        if (services.GetService<SwarmCore.Coding.Tools.BackgroundShell.BackgroundShellOwnership>() is { } shells
            && !await shells.PreviousWorkersStoppedAsync(taskId, services.GetRequiredService<ILoggerFactory>().CreateLogger("TaskOwnership"), ct).ConfigureAwait(false))
            throw new TaskRecoveryRequiredException("A previous background shell could still be running. Check it before resuming.");
        if (scope.ServiceProvider.GetService<ICodingWorkspaceResolver>() is { } resolver)
        {
            var workspace = await resolver.ResolveAsync(taskId, ct).ConfigureAwait(false);
            if (workspace is not null && !await CodingTaskWorkerRecovery.StoppedAsync(workspace.FullRoot, taskId,
                services.GetRequiredService<ILoggerFactory>().CreateLogger("TaskOwnership"), ct).ConfigureAwait(false))
                throw new TaskRecoveryRequiredException("A previous task worker could still be running. Check the worker before resuming.");
        }
        if (services.GetService<FileTaskOwnership>()?.IsBound(taskId) == true
            && services.GetService<WorkspaceSessionCatalog>() is { } catalog)
            await catalog.RecoverTaskSnapshotFenceAsync(taskId, ct).ConfigureAwait(false);
    }
}
