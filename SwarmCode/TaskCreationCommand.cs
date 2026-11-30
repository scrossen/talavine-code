using System.Text.Json;
using SwarmCode.Hosting;
using SwarmCore.Coding.Ide;

namespace SwarmCode;

internal static class TaskCreationCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static async Task<int> RunAsync(CliOptions cli, SwarmCodeDataPaths paths, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        try
        {
            var catalog = new WorkspaceSessionCatalog(paths);
            var service = new TaskWorkspaceService(catalog, paths);
            if (cli.PreviewTask)
            {
                var preview = await service.PreviewCreationAsync(cli.Repo!, ct).ConfigureAwait(false);
                await output.WriteLineAsync(JsonSerializer.Serialize(preview, Json)).ConfigureAwait(false);
                return 0;
            }
            var operationId = cli.CreationOperation ?? Guid.NewGuid();
            var previous = await catalog.ObserveAsync(operationId.ToString("N"), ct).ConfigureAwait(false);
            var mode = cli.StartingBranch is not null ? "worktree" : cli.ExistingCheckout is not null ? "existing" : "local";
            TaskCreationSelection selection;
            if (previous?.CreationSelection is { } original)
            {
                if (original.Mode != mode || original.Branch?.Ref != cli.StartingBranch
                    || !string.Equals(original.Branch?.Commit, cli.BaseCommit, StringComparison.OrdinalIgnoreCase)
                    || (original.Checkout is { } prior && SwarmCore.Abstractions.Processes.PhysicalPathIdentity.Resolve(prior.Path)
                        != SwarmCore.Abstractions.Processes.PhysicalPathIdentity.Resolve(cli.ExistingCheckout!)))
                    throw new TaskCreationException("operationConflict", "This operation ID belongs to a different creation request.");
                selection = original;
            }
            else
            {
                var preview = await service.PreviewCreationAsync(cli.Repo!, ct).ConfigureAwait(false);
                var branch = cli.StartingBranch is null ? null : preview.Branches.SingleOrDefault(item =>
                item.Ref == cli.StartingBranch && string.Equals(item.Commit, cli.BaseCommit, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("The selected branch or base commit changed. Preview the checkout again.");
                var checkout = cli.ExistingCheckout is null ? null : preview.Checkouts.SingleOrDefault(item =>
                SwarmCore.Abstractions.Processes.PhysicalPathIdentity.Resolve(item.Path) ==
                SwarmCore.Abstractions.Processes.PhysicalPathIdentity.Resolve(cli.ExistingCheckout))
                ?? throw new InvalidOperationException("Choose an existing checkout from the preview.");
                selection = new(preview.SourceId, preview.Destination, mode, branch, checkout);
            }
            var saved = await service.CreateWithProfileDefaultsAsync(cli.Repo!, operationId, selection, ct).ConfigureAwait(false);
            var tasks = new IdeCompanionTasks(catalog, paths, _ => null);
            var task = await tasks.FindAsync(saved.WorkingRoot!, saved.Id, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The saved task's checkout is unavailable.");
            await output.WriteLineAsync(JsonSerializer.Serialize(new { operationId, tasks.ProfileId, taskId = task.Id, task.BindingId,
                checkout = task.WorkingRoot, serveArgs = new[] { "--serve", "--repo", task.WorkingRoot, "--task", task.Id } }, Json)).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or JsonException)
        { await error.WriteLineAsync(ex.Message).ConfigureAwait(false); return 1; }
    }
}
