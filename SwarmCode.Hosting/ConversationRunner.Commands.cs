using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Agent.Catalog;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace SwarmCode.Hosting;

public sealed partial class ConversationRunner
{
    private RunnerCommands? _commands;
    private int _commandStarts;
    private TaskCompletionSource? _commandsAdmitted;

    public ITaskCommandControl? CommandControl
    {
        get
        {
            lock (_gate)
            {
                if (_disposed || _taskOwner is null) return null;
                if (_commands is not null) return _commands;
                if (_ownedShells is not { } shells ||
                    _services.GetService<WorkspaceSessionCatalog>() is not { } catalog ||
                    _services.GetService<SwarmCodeDataPaths>() is not { } paths) return null;
                return _commands = new RunnerCommands(this, shells, catalog, paths);
            }
        }
    }

    private sealed partial class RunnerCommands : ITaskCommandControl, ITaskTerminalControl
    {
        private readonly ConversationRunner _runner;
        private readonly BackgroundShellManager _shells;
        private readonly WorkspaceSessionCatalog _catalog;
        private readonly SwarmCodeDataPaths _paths;
        private readonly CancellationTokenSource _closing = new();

        public RunnerCommands(ConversationRunner runner, BackgroundShellManager shells, WorkspaceSessionCatalog catalog, SwarmCodeDataPaths paths)
        {
            (_runner, _shells, _catalog, _paths) = (runner, shells, catalog, paths);
            _shells.Changed += OnChange;
        }

        public string TaskId => _runner.ConversationId;
        public event Action<BackgroundShellChange>? Changed;
        public void Close()
        {
            _shells.Changed -= OnChange;
            _closing.Cancel();
        }
        public void AdmissionsDrained() => _closing.Dispose();
        private void OnChange(BackgroundShellChange change)
        {
            if (change.Owner == TaskId) Changed?.Invoke(change);
        }

        private IDisposable EnterOwner(bool start = false)
        {
            lock (_runner._gate)
            {
                if (_runner._disposed) throw new InvalidOperationException("This task owner closed. Reopen the task.");
                if (start && !_runner._taskReady) throw new InvalidOperationException("Finish opening or recovering this task to run a command.");
                return _runner.BindTaskOwner()!;
            }
        }

        public Task<TaskCommandBinding> ReadBindingAsync(CancellationToken ct = default)
            => Task.Run(async () =>
            {
                using var owner = EnterOwner(start: true);
                return (await ResolveAsync(ct).ConfigureAwait(false)).Binding;
            }, ct);

        private async Task<(WorkspaceSessionInfo Session, TaskCommandBinding Binding)> ResolveAsync(CancellationToken ct)
        {
            _shells.CheckContainment();
            var session = await _catalog.ObserveAsync(TaskId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("This task was deleted.");
            var workspace = await _runner.ResolveSessionWorkspaceAsync(ct).ConfigureAwait(false);
            var recorded = session.TaskWorktree?.Worktree.WorkingRoot ?? session.WorkingRoot ?? session.RepositoryRoot;
            if (workspace is null || workspace.TaskWorktree != session.TaskWorktree || !SameTaskPath(recorded, workspace.FullRoot))
                throw new InvalidOperationException("This task's working folder changed. Reopen the task.");
            // Forks can share an explicitly selected managed worktree. Legacy isolated agents
            // also have a recorded working root within the profile's dedicated worktrees folder.
            var worktrees = SwarmCore.Missions.SandboxPathResolver.ResolvePhysicalPath(_paths.WorktreesDirectory);
            var physical = SwarmCore.Missions.SandboxPathResolver.ResolvePhysicalPath(workspace.FullRoot);
            var inWorktrees = physical.StartsWith(Path.TrimEndingDirectorySeparator(worktrees) + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            var check = CodingWorkspacePolicy.ValidateShape(workspace.FullRoot, inWorktrees ? [] : [_paths.RootDirectory]);
            if (!check.IsValid) throw new InvalidOperationException(check.Error);
            var root = check.NormalizedPath!;
            if (session.TaskWorktree?.Ownership == TaskWorktreeOwnership.Managed && !inWorktrees)
                throw new InvalidOperationException("This task's managed worktree is outside the profile's worktree folder.");
            if (await _catalog.ObservePendingIntegrationAsync(root, ct).ConfigureAwait(false))
                throw new InvalidOperationException("Review the interrupted checkout integration before running a command.");
            var rules = await SwarmCodePermissions.PolicyAsync(CodingPermissionMode.Auto, _runner._services, repositoryRoot: root, ct: ct).ConfigureAwait(false);
            if (rules.Decide(BackgroundShellTools.StartToolId, ToolSideEffect.WritesLocal).Verdict == CodingPermissionVerdict.Deny)
                throw new InvalidOperationException("Permission rules for this checkout block background commands.");
            return (session, new(TaskId, _runner._taskOwner!.Generation, root, session.CreatedUtc, session.RepositoryRoot,
                session.WorkingRoot, session.TaskWorktree, TaskCreationIdentity.Capture(root)));
        }

        public Task<BackgroundShellInfo> StartAsync(TaskCommandBinding expected, string command, CancellationToken ct = default)
            => StartBoundAsync(expected, validate => _shells.StartUserAsync(TaskId, command, expected.WorkingDirectory, validate, ct), ct);

        public Task<BackgroundShellInfo> StartTerminalAsync(TaskCommandBinding expected, int columns, int rows, CancellationToken ct = default)
            => StartBoundAsync(expected, validate => _shells.StartTerminalAsync(expected, columns, rows, validate, resume =>
            {
                lock (_runner._gate)
                {
                    if (_runner._disposed) throw new InvalidOperationException("The task owner closed during terminal startup.");
                    ct.ThrowIfCancellationRequested();
                    resume();
                }
            }, ct), ct);

        private async Task<T> StartBoundAsync<T>(TaskCommandBinding expected,
            Func<Func<CancellationToken, Task>, Task<T>> launch, CancellationToken ct)
        {
            // The close path sees the admission before the first await, including validation and secret lookup.
            lock (_runner._gate)
            {
                if (_runner._disposed || !_runner._taskReady) throw new InvalidOperationException("Reopen this task before starting a command.");
                if (_runner._commandStarts++ == 0) _runner._commandsAdmitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            try
            {
                // A pre-commit start vetoes a settings replacement. If the old owner is already
                // retiring, cancel its waiter so shutdown never waits on its own replacement.
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, _closing.Token);
                using var admission = _runner.RuntimeWork is { } work ? await work.EnterAsync(waiting.Token).ConfigureAwait(false) : null;
                return await Task.Run(async () =>
                {
                    using var owner = EnterOwner(start: true);
                    var (session, binding) = await ResolveAsync(ct).ConfigureAwait(false);
                    if (expected != binding) throw new InvalidOperationException("The displayed task checkout changed. Reopen the command panel.");
                    // Catalog writes and integration are fenced through child creation. Recheck the physical
                    // checkout after credentials resolve, immediately before launching in the checked root.
                    return await _catalog.RunSessionWorkspaceActionAsync(session, binding.WorkingDirectory,
                        () => launch(async token =>
                        {
                            var current = await ResolveAsync(token).ConfigureAwait(false);
                            if (binding != current.Binding) throw new InvalidOperationException("The task checkout changed before the command started.");
                            lock (_runner._gate)
                                if (_runner._disposed) throw new InvalidOperationException("This task owner closed before the command started.");
                        }), ct).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_runner._gate)
                    if (--_runner._commandStarts == 0) _runner._commandsAdmitted!.TrySetResult();
            }
        }

        public IReadOnlyList<BackgroundShellInfo> List()
        {
            using var owner = EnterOwner();
            return _shells.ListForTask(TaskId);
        }

        public async Task<TaskCommandOutput> ReadOutputAsync(string id, string? search = null, CancellationToken ct = default)
        {
            using var owner = EnterOwner();
            return await _shells.InspectForTaskAsync(TaskId, id, search, ct).ConfigureAwait(false);
        }

        public BackgroundShellInfo Stop(string id)
        {
            using var owner = EnterOwner();
            return _shells.StopForTask(TaskId, id);
        }

        public bool Remove(string id)
        {
            using var owner = EnterOwner();
            return _shells.ForgetForTask(TaskId, id);
        }

        private IDisposable EnterTerminalOwner(TaskCommandBinding expected)
        {
            lock (_runner._gate)
            {
                if (expected.TaskId != TaskId || expected.OwnerGeneration != _runner._taskOwner?.Generation)
                    throw new InvalidOperationException("This terminal belongs to a different task owner.");
                return EnterOwner();
            }
        }

        public IReadOnlyList<BackgroundShellInfo> ListTerminals(TaskCommandBinding expected)
        {
            using var owner = EnterTerminalOwner(expected);
            return _shells.ListTerminals(expected);
        }

        public IReadOnlyList<(TaskCommandBinding Binding, BackgroundShellInfo Info)> ListTerminals()
        {
            using var owner = EnterOwner();
            return _shells.ListTerminals(TaskId, _runner._taskOwner!.Generation);
        }

        public TaskTerminalOutput ReadTerminal(TaskCommandBinding expected, string id, long cursor)
        {
            using var owner = EnterTerminalOwner(expected);
            return _shells.ReadTerminal(expected, id, cursor);
        }

        public async Task WriteTerminalAsync(TaskCommandBinding expected, string id, byte[] data, CancellationToken ct = default)
        {
            using var owner = EnterTerminalOwner(expected);
            await _shells.WriteTerminalAsync(expected, id, data, ct).ConfigureAwait(false);
        }

        public async Task ResizeTerminalAsync(TaskCommandBinding expected, string id, int columns, int rows, CancellationToken ct = default)
        {
            using var owner = EnterTerminalOwner(expected);
            await _shells.ResizeTerminalAsync(expected, id, columns, rows, ct).ConfigureAwait(false);
        }

        public async Task<BackgroundShellInfo> StopTerminalAsync(TaskCommandBinding expected, string id, CancellationToken ct = default)
        {
            using var owner = EnterTerminalOwner(expected);
            return await _shells.StopTerminalAsync(expected, id, ct).ConfigureAwait(false);
        }

        public bool RemoveTerminal(TaskCommandBinding expected, string id)
        {
            using var owner = EnterTerminalOwner(expected);
            return _shells.RemoveTerminal(expected, id);
        }
    }
}
