using SwarmCore.Coding.Projects;

namespace SwarmCode.Hosting.Projects;

public sealed partial class TaskPreviewService : ITaskPreviewChecks
{
    private readonly TaskPreviewCheckProcedure _checks;

    public async Task<IReadOnlyList<TaskPreviewSavedCheck>> ListAsync(TaskPreviewRun run, CancellationToken ct)
    {
        var entry = Require(run);
        await CheckLiveAsync(entry, ct).ConfigureAwait(false);
        return await _checks.ListAsync(run, ct).ConfigureAwait(false);
    }

    public Task<TaskPreviewCheckReceipt> VerifyAndSaveAsync(TaskPreviewRun run, long humanEpoch, Guid checkId, long expectedVersion,
        TaskPreviewCheckDefinition definition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return ExecuteCheckAsync(run, humanEpoch, checkId, expectedVersion, definition, null, ct);
    }

    public Task<TaskPreviewCheckReceipt> RunAsync(TaskPreviewRun run, long humanEpoch, Guid checkId, long expectedVersion,
        TaskPreviewCheckOverrides? inputs, CancellationToken ct) => ExecuteCheckAsync(run, humanEpoch, checkId, expectedVersion, null, inputs, ct);

    private async Task<TaskPreviewCheckReceipt> ExecuteCheckAsync(TaskPreviewRun run, long epoch, Guid id, long version,
        TaskPreviewCheckDefinition? definition, TaskPreviewCheckOverrides? inputs, CancellationToken ct)
    {
        var entry = Require(run);
        using var lease = entry.Control.Begin(TaskPreviewOwner.Human, epoch);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, entry.Lifetime.Token);
        var browser = entry.Browser as ITaskPreviewCheckBrowser ?? throw new InvalidOperationException("This preview cannot run browser checks.");
        async Task Authorize(CancellationToken token)
        {
            await CheckInputAsync(entry, lease, token).ConfigureAwait(false);
            if ((await ReviewAsync(run.Binding.TaskId, run.Binding.WorkingRoot, token).ConfigureAwait(false)).ApprovedPlan != entry.ApprovedPlan)
                throw new InvalidOperationException("The launch plan changed. Reopen the preview before checking it.");
            lease.Check();
        }
        await Authorize(lifetime.Token).ConfigureAwait(false);
        return await _checks.ExecuteAsync(run, id, version, definition, inputs, TaskPreviewCheckProcedure.Hash(entry.ApprovedPlan),
            async (assertion, token) =>
            {
                var result = await browser.AssertAsync(run, assertion, Authorize, token).ConfigureAwait(false);
                entry.InputViewport = assertion.Viewport;
                return result;
            }, async (observed, token) =>
            {
                await browser.ValidateDocumentAsync(run, observed, token).ConfigureAwait(false);
                await Authorize(token).ConfigureAwait(false);
            }, lifetime.Token).ConfigureAwait(false);
    }

    public async Task RollbackAsync(TaskPreviewRun run, long humanEpoch, Guid checkId, long expectedVersion, Guid revisionId, CancellationToken ct)
    {
        var entry = Require(run);
        using var lease = entry.Control.Begin(TaskPreviewOwner.Human, humanEpoch);
        await CheckLiveAsync(entry, ct).ConfigureAwait(false);
        lease.Check();
        await _checks.RollbackAsync(run, checkId, expectedVersion, revisionId, ct).ConfigureAwait(false);
    }
}
