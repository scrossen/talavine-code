using Microsoft.Extensions.Configuration;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Ide;

namespace SwarmCode.Hosting;

internal sealed record CheckedTaskPlan(TaskWorktreeBinding Binding, Func<Task>? Materialize, Func<Task> Verify);
internal sealed record CheckedTaskPublication(string Fingerprint, TaskCreationSelection Selection, Func<TaskWorktreeBinding?, Task<CheckedTaskPlan>> Prepare)
{
    public void CheckFingerprint(string? actual)
    {
        if (actual != Fingerprint) throw new TaskCreationException("operationConflict", "This operation ID already belongs to a different task request.");
    }
}

public sealed partial class TaskWorkspaceService
{
    // The host keeps the original profile identity for its lifetime. A removed or replaced profile is never recreated by a retry.
    private readonly Lazy<string> _creationProfile = new(() => TaskCreationIdentity.Capture(paths.RootDirectory));

    public async Task<WorkspaceSessionInfo> CreateWithProfileDefaultsAsync(string workspace, Guid operationId, TaskCreationSelection selection, CancellationToken ct)
    {
        if ((await sessions.ObserveAsync(operationId.ToString("N"), ct).ConfigureAwait(false))?.CreationFingerprint is not null)
            return await CreateCheckedAsync(workspace, operationId, selection, ct: ct).ConfigureAwait(false);
        var prefs = new AppPreferencesStore(paths).ReadForTaskControl();
        var config = SwarmCodeHostComposer.BuildConfiguration(paths);
        var configured = config.GetSection(SwarmCore.Coding.Routing.CodingLaneOptions.SectionName).Get<SwarmCore.Coding.Routing.CodingLaneOptions>();
        var lane = prefs.DefaultLane ?? configured?.DefaultLane;
        var model = prefs.DefaultModel;
        if (prefs.DefaultLane is not null && model is null)
        {
            var folder = CodingWorkspacePolicy.ValidateShape(workspace, [paths.RootDirectory], [AppContext.BaseDirectory]);
            if (folder.NormalizedPath is not { } root) throw new InvalidOperationException(folder.Error);
            // Use the same registered lane source as execution. Reading its configuration never refreshes providers.
            await using var catalog = new ModelSelectionCatalog(new() { RepositoryRoot = root, DataPaths = paths, Configuration = config });
            model = catalog.Lanes.FirstOrDefault(item => item.Name == prefs.DefaultLane)?.Model;
        }
        return await CreateCheckedAsync(workspace, operationId, selection, lane, prefs.DefaultLane is null ? null : model,
            prefs.DefaultLane is not null, ct).ConfigureAwait(false);
    }
    public async Task<TaskCreationPreview> PreviewCreationAsync(string workspace, CancellationToken ct = default)
    {
        var choices = await ChoicesAsync(workspace, ct).ConfigureAwait(false);
        var offered = choices.Borrowable.Where(item => Permitted(item.Path) && Permitted(CheckoutFolder(choices, item))).Select(item =>
            new TaskCreationCheckout(item.Path, item.Ref, item.Commit, CheckoutIdentity(choices, item))).ToArray();
        return new(choices.ProjectPath, PreviewIdentity(choices), choices.Destination, choices.Branches, offered);
    }

    public async Task<WorkspaceSessionInfo> CreateCheckedAsync(string workspace, Guid operationId, TaskCreationSelection selection,
        string? lane = null, string? model = null, bool userSelected = false, CancellationToken ct = default)
    {
        if (operationId == Guid.Empty || !selection.Valid) throw new ArgumentException("A checked selection and operation ID are required.");
        CheckProfile();
        var id = operationId.ToString("N");
        var physical = CodingWorkspacePolicy.ValidateShape(workspace, [paths.RootDirectory], [AppContext.BaseDirectory]);
        var root = physical.NormalizedPath;
        if (root is null)
        {
            // A settled isolated task can outlive its initiating project folder. Only the original
            // exact pathname and a durable receipt can take this route, never a new creation.
            var existing = await sessions.ObserveAsync(id, ct).ConfigureAwait(false);
            if (existing?.CreationFingerprint is null || Directory.Exists(workspace) || workspace != existing.RepositoryRoot)
                throw new InvalidOperationException(physical.Error);
            root = existing.RepositoryRoot;
        }
        var publication = new CheckedTaskPublication(selection.Fingerprint(root, _creationProfile.Value), selection, async pending =>
        {
            var choices = await ChoicesAsync(root, ct).ConfigureAwait(false);
            var effectsPossible = pending is not null;
            void Require(bool condition)
            {
                if (!condition) throw new TaskCreationException(effectsPossible ? "pending" : "staleChoice",
                    "The selected checkout or branch changed. Check the saved creation request and refresh the preview.");
            }
            void Check(TaskWorktreeChoices observed)
            {
                Require(observed.ProjectPath == root && PreviewIdentity(observed) == selection.SourceId && observed.Destination == selection.Destination);
                if (selection.Branch is { } branch) Require(observed.Branches.Contains(branch));
                if (selection.Checkout is { } target)
                {
                    var checkout = new TaskCheckout(target.Path, target.Ref, target.Commit);
                    Require(observed.Borrowable.Contains(checkout) && Permitted(target.Path) && Permitted(CheckoutFolder(observed, checkout))
                        && CheckoutIdentity(observed, checkout) == target.Identity);
                }
            }
            Check(choices);
            var binding = selection.Branch is { } branch
                ? await TaskWorktrees.PrepareNewAsync(choices, branch, paths.WorktreesDirectory, id, ct).ConfigureAwait(false)
                : selection.Checkout is { } selected
                    ? await TaskWorktrees.BorrowAsync(choices, new(selected.Path, selected.Ref, selected.Commit), ct).ConfigureAwait(false)
                    : await TaskWorktrees.UseLocalAsync(choices, ct).ConfigureAwait(false);
            binding = binding with { CheckedSourceIdentity = SourceIdentity(choices), CheckedProjectPath = root };
            var materialized = false;
            if (pending is not null)
            {
                if (pending != binding) throw new InvalidOperationException("The interrupted worktree no longer matches its saved request. Its files were kept.");
                materialized = await TaskWorktrees.CanPublishInterruptedAsync(pending, ct).ConfigureAwait(false);
            }
            if (!materialized && selection.Branch is not null) await TaskWorktrees.RequireUnusedTaskTargetAsync(binding, ct).ConfigureAwait(false);
            return new(binding, materialized || selection.Branch is null ? null : () =>
                {
                    effectsPossible = true;
                    return TaskWorktrees.MaterializeAsync(choices, selection.Branch, binding, ct);
                },
                async () => Check(await ChoicesAsync(root, ct).ConfigureAwait(false)));
        });
        var saved = await sessions.PublishCheckedTaskAsync(id, root, lane, model, userSelected, publication, ct).ConfigureAwait(false);
        CheckProfile();
        await TaskWorktrees.ValidateBindingAsync(saved.TaskWorktree!, ct).ConfigureAwait(false);
        return saved;
    }

    private async Task<TaskWorktreeChoices> ChoicesAsync(string workspace, CancellationToken ct)
    {
        var physical = await CodingWorkspacePolicy.ValidateAsync(workspace, [paths.RootDirectory], ct, [AppContext.BaseDirectory]).ConfigureAwait(false);
        if (physical.NormalizedPath is not { } root) throw new InvalidOperationException(physical.Error);
        var choices = await TaskWorktrees.ListAsync(root, ct).ConfigureAwait(false);
        if (!Permitted(choices.Destination.Path) || !Permitted(choices.CommonGitDirectory))
            throw new InvalidOperationException("Select a Git checkout outside application and profile data.");
        return choices;
    }

    private bool Permitted(string path) => CodingWorkspacePolicy.ValidateShape(path, [paths.RootDirectory], [AppContext.BaseDirectory]).IsValid;
    private void CheckProfile()
    {
        if (_creationProfile.Value != TaskCreationIdentity.Capture(paths.RootDirectory)) throw new InvalidOperationException("The selected profile changed. Reopen Talavine Code.");
    }
    private string PreviewIdentity(TaskWorktreeChoices choices)
    {
        CheckProfile();
        return TaskCreationIdentity.Capture(paths.RootDirectory, choices.ProjectPath, choices.Destination.Path, choices.CommonGitDirectory);
    }
    private static string SourceIdentity(TaskWorktreeChoices choices) =>
        TaskCreationIdentity.Capture(choices.ProjectPath, choices.Destination.Path, choices.CommonGitDirectory);
    private static string CheckoutIdentity(TaskWorktreeChoices choices, TaskCheckout checkout) =>
        TaskCreationIdentity.Capture(checkout.Path, CheckoutFolder(choices, checkout));
    private static string CheckoutFolder(TaskWorktreeChoices choices, TaskCheckout checkout) =>
        Path.GetFullPath(Path.GetRelativePath(choices.Destination.Path, choices.ProjectPath), checkout.Path);
}
