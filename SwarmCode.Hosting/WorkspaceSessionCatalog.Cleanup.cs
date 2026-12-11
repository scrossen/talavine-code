using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding.Planning;
using SwarmCore.Coding.Goals;

namespace SwarmCode.Hosting;

public sealed partial class WorkspaceSessionCatalog
{
    public async Task FinishDeletedTaskCleanupAsync(string id, IServiceProvider? services = null, CancellationToken ct = default)
    {
        using var lease = new FileTaskOwnership(_paths).Write(id, explicitOperation: true, cleanup: true);
        var doc = await ParseAsync(ct).ConfigureAwait(false);
        if (!doc.DeletedSessionIds.Contains(id) || !doc.PendingPayloadCleanup.Contains(id)) return;
        await (services?.GetService<IConversationStore>() ?? new FileConversationStore(_paths)).DeleteAsync(id, ct).ConfigureAwait(false);
        await (services?.GetService<FileAgentSessionStore>() ?? new FileAgentSessionStore(_paths)).ClearAsync(id).ConfigureAwait(false);
        (services?.GetService<FileConversationJobStore>() ?? new(_paths)).Delete(id);
        new FileTaskControlJournal(_paths, id).Delete();
        if (File.Exists(BudgetFile(id))) File.Delete(BudgetFile(id));
        File.Delete(TaskProjectCommandStore.FileFor(_paths, id));
        File.Delete(TaskStructuredReviewStore.FileFor(_paths, id));
        Projects.FileAppProcedureStore.DeleteTask(_paths, id);
        (services?.GetService<FileTranscriptJournal>() ?? new(_paths)).Delete(id);
        await (services?.GetService<IPendingToolCallJournal>() ?? new FilePendingToolCallJournal(_paths)).ClearAsync(id, ct).ConfigureAwait(false);
        await (services?.GetService<IConversationPlanStore>() ?? new FileConversationPlanStore(_paths)).DeleteAsync(id, ct).ConfigureAwait(false);
        await (services?.GetService<ICodingGoalStore>() ?? new Goals.FileCodingGoalStore(_paths)).DeleteConversationAsync(id, ct).ConfigureAwait(false);
        (services?.GetService<IToolOutputSpillStore>()
            ?? new FileToolOutputSpillStore(Path.Combine(_paths.RootDirectory, "scratch", "tool-outputs"), new ToolOutputSpillOptions { Enabled = true }))
            .ClearConversation(id);
        if (!(services?.GetService<AttachmentStore>() ?? new(_paths)).DeleteConversation(id))
            throw new IOException("The task's attachments are still in use. Cleanup will retry when this profile opens.");
        await MutateAsync(current => current.PendingPayloadCleanup.Remove(id), ct).ConfigureAwait(false);
    }

    internal async Task<IReadOnlyList<string>> PendingCleanupAsync(CancellationToken ct)
        => File.Exists(_path) ? (await ParseAsync(ct).ConfigureAwait(false)).PendingPayloadCleanup.ToArray() : [];
}

internal sealed class DeletedTaskCleanup(WorkspaceSessionCatalog catalog, ILogger<DeletedTaskCleanup> logger) : IHostedService
{
    public Task StartAsync(CancellationToken ct) => Task.Run(async () =>
    {
        try
        {
            foreach (var id in await catalog.PendingCleanupAsync(ct).ConfigureAwait(false))
            {
                try { await catalog.FinishDeletedTaskCleanupAsync(id, ct: ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TaskOwnedElsewhereException)
                { logger.LogWarning(ex, "Cleanup remains pending for deleted task {Task}.", id); }
            }
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidDataException)
        { logger.LogWarning(ex, "The deleted task inventory could not be read."); }
    }, ct);
    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
