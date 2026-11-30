using SwarmCore.Coding.Tools;

namespace SwarmCore.Coding.Agents;

public enum TaskWorktreeOwnership { Managed, Borrowed, Shared }

/// <summary>The immutable file and Git identity recorded when a task starts.</summary>
public sealed record TaskWorktreeBinding(AgentWorktree Worktree, string CommonGitDirectory,
    string DestinationPath, string DestinationRef, string DestinationCommit, TaskWorktreeOwnership Ownership)
{
    public TaskWorktreeSnapshotOwner? SnapshotOwner { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CheckedWorkingIdentity { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CheckedSourceIdentity { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CheckedCommonIdentity { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CheckedProjectPath { get; init; }
}

public sealed record TaskBranch(string Ref, string Commit);
public sealed record TaskCheckout(string Path, string Ref, string Commit);
public sealed record TaskWorktreeChoices(string ProjectPath, string CommonGitDirectory, TaskCheckout Destination,
    IReadOnlyList<TaskBranch> Branches, IReadOnlyList<TaskCheckout> Borrowable)
{
    public IReadOnlyList<string> RetainedWorktrees { get; init; } = [];
}
public sealed record TaskWorktreeReview(string SourceCommit, string DestinationCommit, string Summary, string Changes, bool CanIntegrate)
{
    public bool HasUncommittedChanges { get; init; }
}
public sealed class TaskWorktreeUnavailableException(string message) : InvalidOperationException(message);

/// <summary>Repository operations for a task's dedicated or explicitly shared checkout.</summary>
public static class TaskWorktrees
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private const string TaskBranchPrefix = "swarmcode/task-";

    public static async Task<TaskWorktreeChoices> ListAsync(string projectPath, CancellationToken ct = default)
    {
        var root = await RequiredAsync(projectPath, ["rev-parse", "--show-toplevel"], ct).ConfigureAwait(false);
        var common = await CommonDirectoryAsync(root, ct).ConfigureAwait(false);
        var destination = await ReadCheckoutAsync(root, ct).ConfigureAwait(false);
        var branches = await RequiredAsync(root, ["for-each-ref", "--format=%(refname)%09%(objectname)", "refs/heads"], ct).ConfigureAwait(false);
        var choices = branches.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r').Split('\t', 2))
            .Where(fields => fields.Length == 2).Select(fields => new TaskBranch(fields[0], fields[1])).ToList();
        var registered = await RegisteredAsync(root, ct).ConfigureAwait(false);
        return new(projectPath, common, destination, choices,
            registered.Where(checkout => !SamePath(checkout.Path, root) && Directory.Exists(checkout.Path)).ToList());
    }

    public static async Task<TaskWorktreeBinding> PrepareNewAsync(TaskWorktreeChoices preview, TaskBranch selected,
        string worktreesRoot, string id, CancellationToken ct = default)
    {
        await CheckStartingBranchAsync(preview, selected, ct).ConfigureAwait(false);
        var subfolder = Path.GetRelativePath(preview.Destination.Path, preview.ProjectPath);
        if (subfolder != ".")
        {
            var entry = await RequiredAsync(preview.Destination.Path, ["--literal-pathspecs", "ls-tree", "--full-tree",
                selected.Commit, "--", subfolder.Replace('\\', '/')], ct).ConfigureAwait(false);
            if (!entry.StartsWith("040000 tree ", StringComparison.Ordinal))
                throw new InvalidOperationException("The selected commit does not contain the open project folder.");
        }
        var worktree = AgentWorktrees.PlanTask(preview.Destination.Path, worktreesRoot, id, TaskBranchPrefix + id, selected.Commit, subfolder);
        return new(worktree, preview.CommonGitDirectory, preview.Destination.Path, preview.Destination.Ref,
            preview.Destination.Commit, TaskWorktreeOwnership.Managed);
    }

    public static async Task MaterializeAsync(TaskWorktreeChoices preview, TaskBranch selected, TaskWorktreeBinding planned,
        CancellationToken ct = default)
    {
        await CheckStartingBranchAsync(preview, selected, ct).ConfigureAwait(false);
        if (Directory.Exists(planned.Worktree.Path) || File.Exists(planned.Worktree.Path))
            throw new InvalidOperationException("The planned worktree path is already in use.");
        await AgentWorktrees.AddAsync(planned.Worktree, ct).ConfigureAwait(false);
        await ValidateBindingAsync(planned, ct).ConfigureAwait(false);
    }

    public static async Task RequireUnusedTaskTargetAsync(TaskWorktreeBinding plan, CancellationToken ct)
    {
        var branch = "refs/heads/" + plan.Worktree.Branch;
        var (exit, _, _) = await GitProcess.RunAsync(plan.DestinationPath, ["show-ref", "--verify", "--quiet", branch], Timeout, ct).ConfigureAwait(false);
        if (exit != 1 || File.Exists(plan.Worktree.Path) || Directory.Exists(plan.Worktree.Path)
            || (await RegisteredAsync(plan.DestinationPath, ct, includePrunable: true).ConfigureAwait(false))
                .Any(checkout => SamePath(checkout.Path, plan.Worktree.Path) || checkout.Ref == branch))
            throw new InvalidOperationException("The task branch or worktree path is already in use. Its files were kept.");
    }

    private static async Task CheckStartingBranchAsync(TaskWorktreeChoices preview, TaskBranch selected, CancellationToken ct)
    {
        if (!preview.Branches.Contains(selected)) throw new InvalidOperationException("Choose a branch and commit from the current project.");
        await CheckOriginAsync(preview, ct).ConfigureAwait(false);
        var branch = await RequiredAsync(preview.Destination.Path, ["rev-parse", "--verify", "--end-of-options", selected.Ref], ct).ConfigureAwait(false);
        if (branch != selected.Commit) throw new InvalidOperationException("The selected branch moved. Refresh and choose its starting commit again.");
    }

    internal static Task CheckSnapshotBaseAsync(TaskWorktreeChoices preview, TaskBranch branch, CancellationToken ct)
    {
        if (branch.Commit != preview.Destination.Commit)
            throw new InvalidOperationException("To include current changes, choose a starting commit that matches the source checkout.");
        return CheckStartingBranchAsync(preview, branch, ct);
    }

    public static async Task<TaskWorktreeBinding> BorrowAsync(TaskWorktreeChoices preview, TaskCheckout selected, CancellationToken ct = default)
        => await UseCheckoutAsync(preview, selected, false, ct).ConfigureAwait(false);

    public static Task<TaskWorktreeBinding> UseLocalAsync(TaskWorktreeChoices preview, CancellationToken ct = default)
        => UseCheckoutAsync(preview, preview.Destination, true, ct);

    private static async Task<TaskWorktreeBinding> UseCheckoutAsync(TaskWorktreeChoices preview, TaskCheckout selected, bool local, CancellationToken ct)
    {
        if (!local && !preview.Borrowable.Contains(selected)) throw new InvalidOperationException("Choose a registered checkout from the current project.");
        await CheckOriginAsync(preview, ct).ConfigureAwait(false);
        var registered = await RegisteredAsync(preview.Destination.Path, ct).ConfigureAwait(false);
        if (!registered.Contains(selected))
            throw new InvalidOperationException("The selected checkout changed. Refresh the list and choose it again.");
        await CheckCommonDirectoryAsync(selected.Path, preview.CommonGitDirectory, ct).ConfigureAwait(false);
        var subfolder = Path.GetRelativePath(preview.Destination.Path, preview.ProjectPath);
        var root = Path.GetFullPath(subfolder, selected.Path);
        if (!Directory.Exists(root)) throw new InvalidOperationException("The selected checkout does not contain the open project folder.");
        var worktree = new AgentWorktree
        {
            Path = selected.Path, WorkingRoot = root, Branch = ShortRef(selected.Ref), BaseCommit = selected.Commit,
            RepositoryRoot = preview.Destination.Path,
        };
        return new(worktree, preview.CommonGitDirectory, preview.Destination.Path, preview.Destination.Ref,
            preview.Destination.Commit, TaskWorktreeOwnership.Borrowed);
    }

    public static async Task<TaskWorktreeReview> ReviewAsync(TaskWorktreeBinding binding, CancellationToken ct = default)
    {
        var source = await CheckSourceAsync(binding, ct).ConfigureAwait(false);
        var destination = await ReadCheckoutAsync(binding.DestinationPath, ct).ConfigureAwait(false);
        await CheckCommonDirectoryAsync(destination.Path, binding.CommonGitDirectory, ct).ConfigureAwait(false);
        var changes = await RequiredAsync(destination.Path, ["diff", "--stat=100,70,120", "--no-ext-diff", destination.Commit, source.Commit, "--"], ct).ConfigureAwait(false);
        if (changes.Length > 8000) changes = changes[..8000] + "\n…";
        var (ancestor, _, _) = await GitProcess.RunAsync(destination.Path, ["merge-base", "--is-ancestor", destination.Commit, source.Commit], Timeout, ct).ConfigureAwait(false);
        if (ancestor is not (0 or 1)) throw new InvalidOperationException("Git could not compare the task and destination commits.");
        var dirty = await IsDirtyAsync(source.Path, ct).ConfigureAwait(false);
        var summary = binding.Ownership != TaskWorktreeOwnership.Managed ? "This task uses a shared checkout."
            : dirty ? "Commit the task changes before integrating."
            : source.Commit == destination.Commit ? "The destination already includes this commit."
            : ancestor != 0 ? "The branches diverged. Review the comparison before merging with Git."
            : destination.Ref != binding.DestinationRef || destination.Commit != binding.DestinationCommit || !destination.Ref.StartsWith("refs/heads/", StringComparison.Ordinal)
                ? "The destination branch or starting commit changed. Review the comparison again."
            : await IsDirtyAsync(destination.Path, ct).ConfigureAwait(false) ? "The destination has uncommitted changes."
            : await GitWorktreeSafety.HasActiveOperationAsync(destination.Path, ct).ConfigureAwait(false) ? "Finish the Git operation already in progress in the destination."
            : null;
        return new(source.Commit, destination.Commit, summary ?? "Ready to fast-forward the destination.", changes, summary is null)
        {
            HasUncommittedChanges = dirty,
        };
    }

    public static async Task IntegrateAsync(TaskWorktreeBinding binding, TaskWorktreeReview reviewed, string scratchRoot,
        string operationId, CancellationToken ct = default)
    {
        var current = await ReviewAsync(binding, ct).ConfigureAwait(false);
        if (!reviewed.CanIntegrate || !current.CanIntegrate || current.SourceCommit != reviewed.SourceCommit || current.DestinationCommit != reviewed.DestinationCommit)
            throw new InvalidOperationException(current.CanIntegrate ? "The reviewed commits changed. Compare them again." : current.Summary);

        await TaskWorktreeFastForward.ApplyAsync(binding, current, scratchRoot, operationId, ct).ConfigureAwait(false);
        try
        {
            var destination = await ReadCheckoutAsync(binding.DestinationPath, CancellationToken.None).ConfigureAwait(false);
            if (destination.Ref != binding.DestinationRef || destination.Commit != current.SourceCommit)
                throw new InvalidOperationException("Git no longer reports the reviewed destination.");
        }
        catch (Exception ex)
        {
            throw new TaskWorktreeIntegrationException("The destination could not be verified after integration. Check its Git status before retrying.", ex);
        }
    }

    public static async Task<bool> IntegrationIsSettledAsync(TaskWorktreeBinding binding, TaskWorktreeReview reviewed,
        string operationId, CancellationToken ct = default)
    {
        var root = binding.DestinationPath;
        await CheckCommonDirectoryAsync(root, binding.CommonGitDirectory, ct).ConfigureAwait(false);
        var checkout = await ReadCheckoutAsync(root, ct).ConfigureAwait(false);
        return checkout.Ref == binding.DestinationRef && (checkout.Commit == reviewed.DestinationCommit || checkout.Commit == reviewed.SourceCommit)
            && !await GitWorktreeSafety.HasActiveOperationAsync(root, ct).ConfigureAwait(false)
            && await TaskWorktreeFastForward.ReconcileAsync(binding, reviewed, operationId, ct).ConfigureAwait(false);
    }

    public static async Task<string> DescribeIntegrationRecoveryAsync(TaskWorktreeBinding binding, TaskWorktreeReview reviewed, CancellationToken ct = default)
    {
        var path = binding.DestinationPath;
        var refs = $"Recorded destination {binding.DestinationRef} at {reviewed.DestinationCommit}, task commit {reviewed.SourceCommit}.";
        try
        {
            await CheckCommonDirectoryAsync(path, binding.CommonGitDirectory, ct).ConfigureAwait(false);
            var index = await TaskWorktreeFastForward.IndexPathAsync(path, ct).ConfigureAwait(false);
            return $"Review the interrupted integration at {path}. {refs} Git index {index}. Check {index}.lock and the checkout state before continuing.";
        }
        catch (InvalidOperationException) { return $"Review the interrupted integration at {path}. {refs} The original index is unavailable."; }
    }

    public static async Task<AgentWorktreeCleanup> TryRemoveAsync(TaskWorktreeBinding binding, CancellationToken ct = default)
    {
        if (binding.Ownership != TaskWorktreeOwnership.Managed) return new(false, "The shared checkout was kept.");
        if (!Directory.Exists(binding.Worktree.Path)) return new(false, "The checkout is missing. Its branch and registration were kept.");
        try
        {
            await CheckSourceAsync(binding, ct).ConfigureAwait(false);
            await CheckCommonDirectoryAsync(binding.DestinationPath, binding.CommonGitDirectory, ct).ConfigureAwait(false);
            var destination = await ReadCheckoutAsync(binding.DestinationPath, ct).ConfigureAwait(false);
            if (destination.Ref != binding.DestinationRef) return new(false, "Switch to the recorded destination branch before removing the worktree.");
            return await AgentWorktrees.TryRemoveAsync(binding.Worktree, ct, pruneMissing: false).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) { return new(false, ex.Message); }
    }

    /// <summary>Rolls back an unpublished, unchanged managed checkout. A moved branch or dirty folder is retained.</summary>
    public static async Task DiscardUnpublishedAsync(TaskWorktreeBinding binding, CancellationToken ct = default)
    {
        if (binding.Ownership != TaskWorktreeOwnership.Managed) return;
        if (!Directory.Exists(binding.Worktree.Path))
        {
            await DiscardMissingUnpublishedAsync(binding, ct).ConfigureAwait(false);
            return;
        }
        var source = await CheckSourceAsync(binding, ct).ConfigureAwait(false);
        if (binding.SnapshotOwner is { } owner
            && !await TaskSnapshotCheckoutFence.TryRecoverAsync(source.Path, source.Commit, owner, ct).ConfigureAwait(false))
            throw new InvalidOperationException("The snapshot's Git reservation could not be released. Its checkout and Git state were kept.");
        await RequireUnchangedUnpublishedAsync(binding, source, ct).ConfigureAwait(false);
        await RequiredAsync(binding.DestinationPath, ["worktree", "remove", source.Path], ct).ConfigureAwait(false);
        await RequiredAsync(binding.DestinationPath, ["update-ref", "-d", source.Ref, source.Commit], ct).ConfigureAwait(false);
    }

    /// <summary>Reuse an interrupted publication only when Git proves the exact complete and unchanged checkout.
    /// Missing paths must also have an unused ref and registration before any new materialization.</summary>
    public static async Task<bool> CanPublishInterruptedAsync(TaskWorktreeBinding binding, CancellationToken ct)
    {
        if (!Directory.Exists(binding.Worktree.Path))
        {
            await RequireUnusedTaskTargetAsync(binding, ct).ConfigureAwait(false);
            return false;
        }
        var checkout = await CheckSourceAsync(binding, ct).ConfigureAwait(false);
        await RequireUnchangedUnpublishedAsync(binding, checkout, ct).ConfigureAwait(false);
        return true;
    }

    private static async Task RequireUnchangedUnpublishedAsync(TaskWorktreeBinding binding, TaskCheckout source, CancellationToken ct)
    {
        if (source.Commit != binding.Worktree.BaseCommit || await IsDirtyAsync(source.Path, ct).ConfigureAwait(false))
            throw new InvalidOperationException($"The new checkout now contains changes. It was kept at {source.Path}.");
        if (await GitWorktreeSafety.CleanupBlockerAsync(source.Path, ct).ConfigureAwait(false) is { } blocker)
            throw new InvalidOperationException(blocker);
    }

    private static async Task DiscardMissingUnpublishedAsync(TaskWorktreeBinding binding, CancellationToken ct)
    {
        var root = binding.DestinationPath;
        var path = binding.Worktree.Path;
        var branch = "refs/heads/" + binding.Worktree.Branch;
        var baseline = binding.Worktree.BaseCommit;
        await CheckCommonDirectoryAsync(root, binding.CommonGitDirectory, ct).ConfigureAwait(false);
        var checkouts = await RegisteredAsync(root, ct, includePrunable: true).ConfigureAwait(false);
        var references = checkouts.Where(checkout => checkout.Ref == branch || SamePath(checkout.Path, path)).ToList();
        var (exit, commit, error) = await GitProcess.RunAsync(root, ["rev-parse", "--verify", "--quiet", branch], Timeout, ct).ConfigureAwait(false);
        if (exit == 1 && references.Count == 0) return;
        if (references.Count != 0)
            throw new InvalidOperationException("The registered checkout is missing. Its branch and Git state were kept.");
        if (exit != 0 || commit.Trim() != baseline || File.Exists(path) || Directory.Exists(path))
        {
            throw new InvalidOperationException("The incomplete worktree has a changed branch, path, or registration. " + error.Trim());
        }
        await RequiredAsync(root, ["update-ref", "-d", branch, baseline], ct).ConfigureAwait(false);
    }

    public static async Task ValidateBindingAsync(TaskWorktreeBinding binding, CancellationToken ct = default)
    {
        try { await CheckSourceAsync(binding, ct).ConfigureAwait(false); }
        catch (InvalidOperationException ex) { throw new TaskWorktreeUnavailableException(ex.Message); }
    }

    /// <summary>Releases an abandoned snapshot's proved reservation without changing checkout files or Git refs.</summary>
    public static async Task RecoverSnapshotFenceAsync(TaskWorktreeBinding binding, CancellationToken ct = default)
    {
        if (binding.SnapshotOwner is not { } owner || !owner.DefinitelyExited()) return;
        var source = await CheckSourceAsync(binding, ct).ConfigureAwait(false);
        await TaskSnapshotCheckoutFence.TryRecoverAsync(source.Path, source.Commit, owner, ct).ConfigureAwait(false);
    }

    private static async Task<TaskCheckout> CheckSourceAsync(TaskWorktreeBinding binding, CancellationToken ct)
    {
        var root = binding.Worktree.Path;
        if (!Directory.Exists(binding.Worktree.WorkingRoot)) throw new InvalidOperationException("The task's working folder is unavailable.");
        var physicalRoot = SwarmCore.Missions.SandboxPathResolver.ResolvePhysicalPath(root);
        var workingRoot = SwarmCore.Missions.SandboxPathResolver.ResolvePhysicalPath(binding.Worktree.WorkingRoot);
        if (!SwarmCore.Coding.Ide.EditorPathPolicy.IsUnder(workingRoot, physicalRoot)
            || !SamePath(workingRoot, Path.GetFullPath(Path.GetRelativePath(root, binding.Worktree.WorkingRoot), physicalRoot)))
            throw new InvalidOperationException("The task's working folder now points outside its recorded checkout.");
        await CheckCommonDirectoryAsync(root, binding.CommonGitDirectory, ct).ConfigureAwait(false);
        var checkout = await ReadCheckoutAsync(root, ct).ConfigureAwait(false);
        if ((binding.CheckedWorkingIdentity is not null && binding.CheckedWorkingIdentity != Ide.TaskCreationIdentity.Capture(root, workingRoot))
            || (binding.CheckedCommonIdentity is not null && binding.CheckedCommonIdentity != Ide.TaskCreationIdentity.Capture(binding.CommonGitDirectory))
            || (binding.CheckedSourceIdentity is not null && binding.CheckedSourceIdentity !=
                Ide.TaskCreationIdentity.Capture(binding.CheckedProjectPath!, binding.DestinationPath, binding.CommonGitDirectory))
            || checkout.Ref != (binding.Worktree.Branch.Length == 0 ? "" : "refs/heads/" + binding.Worktree.Branch)
            || !(await RegisteredAsync(binding.CheckedCommonIdentity is null ? binding.DestinationPath : root, ct).ConfigureAwait(false)).Contains(checkout))
            throw new InvalidOperationException("The task's checkout or branch changed. Restore its recorded binding before proceeding.");
        return checkout;
    }

    private static async Task CheckOriginAsync(TaskWorktreeChoices preview, CancellationToken ct)
    {
        var root = await RequiredAsync(preview.ProjectPath, ["rev-parse", "--show-toplevel"], ct).ConfigureAwait(false);
        await CheckCommonDirectoryAsync(root, preview.CommonGitDirectory, ct).ConfigureAwait(false);
        if (await ReadCheckoutAsync(root, ct).ConfigureAwait(false) != preview.Destination)
            throw new InvalidOperationException("The project checkout changed. Refresh and choose a starting commit again.");
    }

    private static async Task CheckCommonDirectoryAsync(string root, string expected, CancellationToken ct)
    {
        if (!SamePath(await CommonDirectoryAsync(root, ct).ConfigureAwait(false), expected))
            throw new InvalidOperationException("This checkout belongs to a different Git repository.");
    }

    private static async Task<string> CommonDirectoryAsync(string root, CancellationToken ct)
        => Path.GetFullPath(await RequiredAsync(root, ["rev-parse", "--git-common-dir"], ct).ConfigureAwait(false), root);

    private static async Task<TaskCheckout> ReadCheckoutAsync(string root, CancellationToken ct)
    {
        var (exit, branch, _) = await GitProcess.RunAsync(root, ["symbolic-ref", "-q", "HEAD"], Timeout, ct).ConfigureAwait(false);
        if (exit is not (0 or 1)) throw new InvalidOperationException("Git could not identify the checked-out branch.");
        return new(Path.GetFullPath(root), branch.Trim(), await RequiredAsync(root, ["rev-parse", "--verify", "HEAD"], ct).ConfigureAwait(false));
    }

    private static async Task<IReadOnlyList<TaskCheckout>> RegisteredAsync(string root, CancellationToken ct, bool includePrunable = false)
    {
        var output = await RequiredAsync(root, ["worktree", "list", "--porcelain", "-z"], ct).ConfigureAwait(false);
        var list = new List<TaskCheckout>();
        foreach (var item in output.Split("\0\0", StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = item.Split('\0');
            var path = Field(fields, "worktree ");
            var branch = Field(fields, "branch ");
            var head = Field(fields, "HEAD ");
            if (branch is null && fields.Contains("detached")) branch = "";
            if (path is not null && branch is not null && head is not null
                && (includePrunable || !fields.Any(field => field.StartsWith("prunable", StringComparison.Ordinal))))
                list.Add(new(Path.GetFullPath(path), branch, head));
        }
        return list;
    }

    private static string? Field(IEnumerable<string> fields, string prefix)
        => fields.FirstOrDefault(field => field.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];

    private static async Task<bool> IsDirtyAsync(string root, CancellationToken ct)
        => (await RequiredAsync(root, ["status", "--porcelain", "--untracked-files=all"], ct).ConfigureAwait(false)).Length != 0;


    private static async Task<string> RequiredAsync(string root, string[] args, CancellationToken ct)
    {
        if (!Directory.Exists(root)) throw new InvalidOperationException("The checkout folder is unavailable.");
        var (exit, output, error) = await GitProcess.RunAsync(root, args, Timeout, ct).ConfigureAwait(false);
        return exit == 0 ? output.Trim() : throw new InvalidOperationException(GitProcess.ErrorText(exit, output, error));
    }

    private static bool SamePath(string left, string right)
        => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public static string ShortRef(string branch) => branch.StartsWith("refs/heads/", StringComparison.Ordinal) ? branch[11..] : branch;
}
