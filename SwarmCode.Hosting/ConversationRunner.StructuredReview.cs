using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Review;

namespace SwarmCode.Hosting;

public sealed partial class ConversationRunner
{
    private sealed record ReviewBinding(WorkspaceSessionCatalog Catalog, WorkspaceSessionInfo Session, CodingWorkspace Workspace,
        GitChangeReviewService Git, string RootIdentity, TaskStructuredReviewStore Store);

    private async Task<ReviewBinding> BindReviewAsync(string path, string? original, GitReviewSide side, CancellationToken ct)
    {
        if (!Enum.IsDefined(side)) throw new InvalidOperationException("Select a staged or unstaged change.");
        var (catalog, session, workspace, git) = await ResolveChangeReviewAsync(ct).ConfigureAwait(false);
        var rootIdentity = TaskCreationIdentity.Capture(workspace.FullRoot);
        var store = new TaskStructuredReviewStore(_services.GetRequiredService<SwarmCodeDataPaths>(), session, rootIdentity, path, original, side);
        return new(catalog, session, workspace, git, rootIdentity, store);
    }

    private Task<T> AtReviewOwnerAsync<T>(ReviewBinding binding, bool write, Func<T> action, CancellationToken ct)
        => binding.Catalog.RunSessionWorkspaceActionAsync(binding.Session, binding.Workspace.FullRoot, () =>
        {
            using var owner = write ? BindTaskOwner() : null;
            if (write && owner is null) throw new InvalidOperationException("Open this task as the execution owner before saving a review.");
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                if (_disposed || write && (!_taskReady || AwaitingSavedHistory))
                    throw new InvalidOperationException("Reopen this task before continuing its review.");
            }
            if (!MatchesReviewWorkspace(binding.Session, binding.Workspace) || TaskCreationIdentity.Capture(binding.Workspace.FullRoot) != binding.RootIdentity)
                throw new InvalidOperationException("The task's working folder changed. Refresh changes.");
            return Task.FromResult(action());
        }, ct);

    private static async Task RequireReviewRevisionAsync(ReviewBinding binding, GitReviewRevision revision, CancellationToken ct)
    {
        if (!SameTaskPath(revision.Source.WorkingRoot, binding.Workspace.FullRoot) || revision.CheckoutIdentity is null
            || await binding.Git.ReadRevisionAsync(binding.Workspace, revision.Path, revision.OriginalPath, ct).ConfigureAwait(false) != revision)
            throw new InvalidOperationException("The reviewed file or checkout changed. Refresh changes.");
    }

    public Task<StructuredReviewView> ReadStructuredReviewAsync(string path, string? originalPath, GitReviewSide side,
        GitReviewRevision? displayedRevision, CancellationToken ct = default) => Task.Run(async () =>
    {
        var binding = await BindReviewAsync(path, originalPath, side, ct).ConfigureAwait(false);
        await AtReviewOwnerAsync(binding, false, () => true, ct).ConfigureAwait(false);
        GitReviewRevision? current = null;
        try { current = await binding.Git.ReadRevisionAsync(binding.Workspace, path, originalPath, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException) { }
        return await AtReviewOwnerAsync(binding, false, () =>
        {
            var state = binding.Store.Observe();
            if (state.LatestRun is { } last && !SameReviewCheckout(last.Revision, current))
                state = state with { LatestRun = null };
            var view = state.Observe(current, side, current is not null);
            return displayedRevision is not null && current is not null && displayedRevision != current
                ? view with { Freshness = StructuredReviewFreshness.Stale, Viewed = false } : view;
        }, ct).ConfigureAwait(false);
    }, ct);

    private static bool SameReviewCheckout(GitReviewRevision saved, GitReviewRevision? current)
    {
        if (current is not null) return current.CheckoutIdentity == saved.CheckoutIdentity && current.Source.Key == saved.Source.Key;
        try
        {
            var s = saved.Source;
            return TaskCreationIdentity.Capture(s.WorkingRoot, s.CheckoutRoot, s.GitDirectory, s.CommonGitDirectory) == saved.CheckoutIdentity;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public Task<StructuredReviewView> SetReviewViewedAsync(GitReviewRevision revision, GitReviewSide side,
        long expectedViewedVersion, bool viewed, CancellationToken ct = default) => Task.Run(async () =>
    {
        var binding = await BindReviewAsync(revision.Path, revision.OriginalPath, side, ct).ConfigureAwait(false);
        await AtReviewOwnerAsync(binding, true, () => true, ct).ConfigureAwait(false);
        await RequireReviewRevisionAsync(binding, revision, ct).ConfigureAwait(false);
        return await AtReviewOwnerAsync(binding, true, () => binding.Store.Update((row, next) =>
            row.SetViewed(revision, expectedViewedVersion, next, viewed)).Observe(revision, side, true), ct).ConfigureAwait(false);
    }, ct);

    public Task<StructuredReviewView> RunStructuredReviewAsync(GitReviewRevision revision, GitReviewSide side,
        long expectedRunVersion, StructuredReviewPick primary, StructuredReviewPick? second, CancellationToken ct = default) => Task.Run(async () =>
    {
        using var runtime = RuntimeWork is null ? null : await RuntimeWork.EnterAsync(ct).ConfigureAwait(false);
        var binding = await BindReviewAsync(revision.Path, revision.OriginalPath, side, ct).ConfigureAwait(false);
        await AtReviewOwnerAsync(binding, true, () => true, ct).ConfigureAwait(false);
        var panel = _services.GetRequiredService<ModelPanelReviewService>();
        var frame = await binding.Git.ReadAsync(binding.Workspace, revision.Path, revision.OriginalPath, ct).ConfigureAwait(false);
        var input = await panel.PrepareChangeAsync(frame, revision, side, ct).ConfigureAwait(false);
        var pending = await AtReviewOwnerAsync(binding, true, () => binding.Store.Update((row, next) => row.Begin(expectedRunVersion, next)),
            ct).ConfigureAwait(false);
        async Task Admit(CancellationToken token)
        {
            await AtReviewOwnerAsync(binding, true, CheckPending, token).ConfigureAwait(false);
            await RequireReviewRevisionAsync(binding, revision, token).ConfigureAwait(false);
            await AtReviewOwnerAsync(binding, true, CheckPending, token).ConfigureAwait(false);
        }
        bool CheckPending() => binding.Store.Observe().RunVersion == pending.RunVersion ? true
            : throw new InvalidOperationException("A newer review replaced this request.");
        var result = await panel.ReviewChangeAsync(ConversationId, input, primary, second, Admit, ct).ConfigureAwait(false);
        // A completed opinion may remain useful after an edit. Publish it only to its original physical
        // checkout and mark it stale against the new revision. Failed reads retain the last saved result.
        await AtReviewOwnerAsync(binding, true, CheckPending, ct).ConfigureAwait(false);
        var current = await binding.Git.ReadRevisionAsync(binding.Workspace, revision.Path, revision.OriginalPath, ct).ConfigureAwait(false);
        if (!SameReviewCheckout(revision, current)) throw new InvalidOperationException("The review belongs to a different checkout.");
        return await AtReviewOwnerAsync(binding, true, () => binding.Store.Update((row, next) =>
            row.Publish(pending.RunVersion, next, result)).Observe(current, side, true), ct).ConfigureAwait(false);
    }, ct);
}
