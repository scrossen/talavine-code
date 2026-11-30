using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SwarmCode.Hosting.Agents;
using SwarmCode.Hosting.Projects;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding;
using SwarmCore.Coding.Commands;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Projects;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace SwarmCode.Hosting;

internal sealed class CheckoutPreparationAgentHost(IConversationRunnerSource source) : ICheckoutPreparationAgent
{
    private ConversationRunner Owner(string task) => source.TryGetRunner(task) ?? throw new InvalidOperationException("The task is no longer open.");
    public Task<CheckoutPreparationAgentView> ReadAsync(string task, string checkout, string directory, Func<bool> grant, CancellationToken ct)
        => Owner(task).ReadAgentPreparationAsync(checkout, directory, grant, ct);
    public Task<CheckoutPreparationResult> RunAsync(string task, string checkout, string directory, long version, IReadOnlyList<string> commands,
        Func<bool> grant, CancellationToken ct) => Owner(task).RunAgentPreparationAsync(checkout, directory, version, commands, grant, ct);
}

public sealed partial class ConversationRunner
{
    private async Task<(RunnerCommands Commands, TaskCommandBinding Binding)> PreparationOwnerAsync(string checkout, Func<bool> grant, CancellationToken ct)
    {
        if (!grant() || CommandControl is not RunnerCommands commands) throw new InvalidOperationException("The checkout preparation owner is unavailable.");
        var binding = await commands.ReadBindingAsync(ct).ConfigureAwait(false);
        if (!grant() || !SameTaskPath(binding.WorkingDirectory, checkout)) throw new InvalidOperationException("The active task checkout changed.");
        return (commands, binding);
    }

    internal async Task<CheckoutPreparationAgentView> ReadAgentPreparationAsync(string checkout, string directory, Func<bool> grant, CancellationToken ct)
    {
        var (commands, binding) = await PreparationOwnerAsync(checkout, grant, ct).ConfigureAwait(false);
        return await commands.ReadAgentAsync(binding, directory, grant, ct).ConfigureAwait(false);
    }

    internal async Task<CheckoutPreparationResult> RunAgentPreparationAsync(string checkout, string directory, long version,
        IReadOnlyList<string> selected, Func<bool> grant, CancellationToken ct)
    {
        var (commands, binding) = await PreparationOwnerAsync(checkout, grant, ct).ConfigureAwait(false);
        var run = await commands.StartPreparationRunAsync(binding, directory, version, selected.ToArray(), grant, ct).ConfigureAwait(false);
        return await run.Completion.ConfigureAwait(false);
    }
    private sealed partial class RunnerCommands : ITaskCheckoutPreparation
    {
        private readonly CheckoutPreparationRuns _preparations = new();
        private TaskCommandBinding? _preparationOwner;
        private sealed record Inputs(AgentProcedureKey Key, string Compatibility, string Authority, string Directory,
            IReadOnlyList<TaskProjectCommandRevision> Commands);

        private async Task<Inputs> PreparationInputsAsync(TaskCommandBinding expected, string directory, bool agent, CancellationToken ct,
            bool allowUnready = false)
        {
            var (task, actual) = await ResolveAsync(ct).ConfigureAwait(false);
            if (actual != expected) throw new InvalidOperationException("The task checkout changed. Reopen the command panel.");
            var authorization = await PreparationAuthorityAsync(actual, task, agent, ct).ConfigureAwait(false);
            var discovered = await _discovery.DiscoverAsync(actual.WorkingDirectory, directory, ct).ConfigureAwait(false);
            var store = new TaskProjectCommandStore(_paths, actual);
            var saved = discovered.Candidates.Where(c => c.Purpose is ProjectCommandPurpose.Build or ProjectCommandPurpose.Test)
                .Select(store.Load).ToArray();
            string compatibility;
            try { compatibility = await CheckoutPreparationIdentity.CompatibilityAsync(actual, discovered, saved, authorization, ct).ConfigureAwait(false); }
            catch (Exception ex) when (allowUnready && ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            { compatibility = ""; } // Keep prior run evidence readable if a tool is removed or replaced.
            return new(CheckoutPreparationIdentity.Key(_paths.RootDirectory, actual, discovered.RelativeDirectory), compatibility, authorization,
                discovered.RelativeDirectory, saved);
        }

        private async Task<string> PreparationAuthorityAsync(TaskCommandBinding binding, WorkspaceSessionInfo task, bool agent, CancellationToken ct)
        {
            var mode = SwarmCodePermissions.ForSession(new AppPreferencesStore(_paths).ReadForTaskControl().Mode, task);
            var policy = await SwarmCodePermissions.PolicyAsync(mode, _runner._services, repositoryRoot: binding.WorkingDirectory, ct: ct).ConfigureAwait(false);
            var shell = policy.Decide(BackgroundShellTools.StartToolId, ToolSideEffect.Exec);
            var prepare = policy.Decide(CheckoutPreparationTools.RunId, ToolSideEffect.Exec);
            if (shell.Verdict == CodingPermissionVerdict.Deny || prepare.Verdict == CodingPermissionVerdict.Deny || agent && !shell.Runs)
                throw new InvalidOperationException("This task's current permissions do not authorize preparation commands.");
            return JsonSerializer.Serialize(new { policy.Mode, policy.Allow, policy.Deny });
        }

        private Task<Inputs> ReadPreparationInputsAsync(TaskCommandBinding binding, string directory, bool agent, CancellationToken ct, bool allowUnready = false)
            => StartBoundAsync(binding, _ => PreparationInputsAsync(binding, directory, agent, ct, allowUnready), ct);

        public Task<CheckoutPreparationAgentView> ReadAgentAsync(TaskCommandBinding binding, string directory, Func<bool> grant, CancellationToken ct)
            => StartBoundAsync<CheckoutPreparationAgentView>(binding, async validate =>
            {
                var input = await PreparationInputsAsync(binding, directory, false, ct).ConfigureAwait(false);
                var view = await new CheckoutPreparation(FileAppProcedureStore.ForTask(_paths, binding.TaskId), input.Key).ReadAsync(input.Compatibility, ct).ConfigureAwait(false);
                var policy = await SwarmCodePermissions.PolicyAsync(CodingPermissionMode.Auto, _runner._services, repositoryRoot: binding.WorkingDirectory, ct: ct).ConfigureAwait(false);
                await validate(ct).ConfigureAwait(false);
                if (!grant() || !policy.Decide(CheckoutPreparationTools.ReadId, ToolSideEffect.ReadOnly).Runs)
                    throw new InvalidOperationException("The task no longer grants preparation discovery.");
                return new(view.Version, view.Revisions.Any(r => r.Id == view.ActiveRevisionId && r.Compatible), view.NeedsInspection,
                    input.Commands.Where(CheckoutPreparation.Eligible).Select(c => new CheckoutPreparationChoice(c.Candidate.Id, c.Candidate.SourcePath,
                        c.Candidate.Purpose, c.Definition.ExpectedEvidence)).ToArray());
            }, ct);

        private sealed class OwnerStore(RunnerCommands commands, TaskCommandBinding binding, Inputs baseline, bool agent,
            Func<bool>? grant) : ICheckoutPreparationCommitStore
        {
            private readonly FileAppProcedureStore _files = FileAppProcedureStore.ForTask(commands._paths, binding.TaskId);
            public Task<AgentProcedureHistory?> GetAsync(AgentProcedureKey key, CancellationToken ct = default)
                => key == baseline.Key ? _files.GetAsync(key, ct) : throw new InvalidOperationException("The preparation belongs to another task.");
            public Task<IReadOnlyList<AgentProcedureHistory>> ListAsync(string profileId, string agentId, CancellationToken ct = default)
                => throw new NotSupportedException();
            public Task<bool> CompareExchangeAsync(AgentProcedureKey key, long version, AgentProcedureHistory replacement, CancellationToken ct = default)
                => CompareExchangeCheckedAsync(key, version, replacement, _ => Task.FromResult(true), ct);
            public Task<bool> CompareExchangeCheckedAsync(AgentProcedureKey key, long version, AgentProcedureHistory replacement,
                Func<CancellationToken, Task<bool>> check, CancellationToken ct)
                => commands.StartBoundAsync(binding, async validate =>
                {
                    if (key != baseline.Key) return false;
                    await validate(ct).ConfigureAwait(false);
                    return await _files.CompareExchangeAsync(key, version, replacement, () =>
                    {
                        commands.CheckPreparationAsync(binding, baseline, agent, grant, ct).GetAwaiter().GetResult();
                        if (!check(ct).GetAwaiter().GetResult()) return false;
                        var task = commands._catalog.ObserveAsync(binding.TaskId, ct).GetAwaiter().GetResult();
                        if (task is null || commands.PreparationAuthorityAsync(binding, task, agent, ct).GetAwaiter().GetResult() != baseline.Authority) return false;
                        lock (commands._runner._gate)
                        {
                            ct.ThrowIfCancellationRequested();
                            return !commands._runner._disposed && grant?.Invoke() != false;
                        }
                    }, ct).ConfigureAwait(false);
                }, ct);
        }

        private async Task CheckPreparationAsync(TaskCommandBinding binding, Inputs baseline, bool agent, Func<bool>? grant, CancellationToken ct)
        {
            if (grant?.Invoke() == false) throw new InvalidOperationException("The current turn no longer authorizes this preparation.");
            var now = await PreparationInputsAsync(binding, baseline.Directory, agent, ct).ConfigureAwait(false);
            if (now.Key != baseline.Key || now.Compatibility != baseline.Compatibility)
                throw new InvalidOperationException("The reviewed commands, toolchain or task permissions changed. Refresh the preparation.");
            ct.ThrowIfCancellationRequested();
        }

        public async Task<CheckoutPreparationState> GetPreparationAsync(TaskCommandBinding binding, string relativeDirectory, CancellationToken ct = default)
        {
            var input = await ReadPreparationInputsAsync(binding, relativeDirectory, false, ct, allowUnready: true).ConfigureAwait(false);
            var procedure = new CheckoutPreparation(FileAppProcedureStore.ForTask(_paths, binding.TaskId), input.Key);
            var state = await procedure.ReadAsync(input.Compatibility, ct).ConfigureAwait(false);
            var pending = state.PendingCommand;
            if (pending is not null)
            {
                using var owner = EnterOwner();
                var shell = _shells.ListForTask(binding.TaskId).FirstOrDefault(s => s.ProjectInvocation == pending.InvocationId);
                pending = pending with { CommandRunId = shell?.Id };
            }
            return state with { Activity = _preparations.Activity, PendingCommand = pending };
        }

        public async Task<CheckoutPreparationActivity?> GetPreparationActivityAsync(TaskCommandBinding binding, CancellationToken ct = default)
        {
            if (await ReadBindingAsync(ct).ConfigureAwait(false) != binding) throw new InvalidOperationException("The preparation owner changed.");
            return _preparations.Activity;
        }

        public Task StopPreparationAsync(TaskCommandBinding binding, Guid runId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            using var owner = EnterOwner();
            lock (_runner._gate)
            {
                if (binding != _preparationOwner || binding.OwnerGeneration != _runner._taskOwner!.Generation)
                    throw new InvalidOperationException("The preparation owner changed.");
                _preparations.Stop(runId);
            }
            return Task.CompletedTask;
        }

        public async Task RollbackPreparationAsync(TaskCommandBinding binding, string relativeDirectory, long expectedVersion,
            Guid revisionId, CancellationToken ct = default)
        {
            var input = await ReadPreparationInputsAsync(binding, relativeDirectory, false, ct).ConfigureAwait(false);
            await new CheckoutPreparation(new OwnerStore(this, binding, input, false, null), input.Key)
                .RollbackAsync(expectedVersion, revisionId, input.Compatibility, ct).ConfigureAwait(false);
        }

        public async Task InspectPreparationAsync(TaskCommandBinding binding, string relativeDirectory, long expectedVersion, CancellationToken ct = default)
        {
            var input = await ReadPreparationInputsAsync(binding, relativeDirectory, false, ct).ConfigureAwait(false);
            await new CheckoutPreparation(new OwnerStore(this, binding, input, false, null), input.Key)
                .InspectAsync(binding, expectedVersion, input.Compatibility, ct).ConfigureAwait(false);
        }

        public async Task<Guid> StartPreparationAsync(TaskCommandBinding binding, string relativeDirectory, long expectedVersion, CancellationToken ct = default)
            => (await StartPreparationRunAsync(binding, relativeDirectory, expectedVersion, null, null, ct).ConfigureAwait(false)).Id;

        internal async Task<(Guid Id, Task<CheckoutPreparationResult> Completion)> StartPreparationRunAsync(TaskCommandBinding binding,
            string directory, long version, IReadOnlyList<string>? selected, Func<bool>? grant, CancellationToken ct)
        {
            var agent = grant is not null;
            var input = await ReadPreparationInputsAsync(binding, directory, agent, ct).ConfigureAwait(false);
            var procedure = new CheckoutPreparation(new OwnerStore(this, binding, input, agent, grant), input.Key);
            var view = await procedure.ReadAsync(input.Compatibility, ct).ConfigureAwait(false);
            if (view.Version != version || view.NeedsInspection) throw new InvalidOperationException("Refresh or inspect this preparation before starting.");
            if (!input.Commands.Any(c => c.Candidate.Purpose == ProjectCommandPurpose.Test && CheckoutPreparation.Eligible(c)))
                throw new InvalidOperationException("Save a supported reviewed test command with a TRX or JUnit report.");
            lock (_runner._gate)
            {
                if (_runner._disposed || grant?.Invoke() == false) throw new InvalidOperationException("The preparation owner is unavailable.");
                ct.ThrowIfCancellationRequested();
                var admission = _runner._runAdmission.TryEnterTurn() ?? throw new InvalidOperationException("The host is restarting.");
                if (_runner._commandStarts++ == 0) _runner._commandsAdmitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    var started = _preparations.Start(input.Directory, _closing.Token, async (progress, token) =>
                    {
                        using (admission)
                        using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, agent ? ct : CancellationToken.None))
                        try
                        {
                            var cancel = lifetime.Token;
                            using var owner = EnterOwner(start: true);
                            return await procedure.RunAsync(binding, version, input.Compatibility, input.Commands,
                                (choices, t) => selected is not null ? Task.FromResult(new CheckoutPreparationPlan(selected, null, null))
                                    : PlanPreparationAsync(binding, input, choices, t),
                                async (command, id, t) =>
                                {
                                    var shell = await RunReviewedAsync(binding, command, id,
                                        v => CheckPreparationAsync(binding, input, agent, grant, v), t).ConfigureAwait(false);
                                    return await _shells.WaitForProjectAsync(TaskId, shell.Id, id, t).ConfigureAwait(false);
                                }, t => CheckPreparationAsync(binding, input, agent, grant, t), progress, cancel,
                                useOnlyCommand: selected is null || selected.Count == 0).ConfigureAwait(false);
                        }
                        finally { FinishAdmission(); }
                    });
                    _preparationOwner = binding;
                    return started;
                }
                catch { admission.Dispose(); FinishAdmission(); throw; }
            }
            void FinishAdmission()
            {
                lock (_runner._gate) if (--_runner._commandStarts == 0) _runner._commandsAdmitted!.TrySetResult();
            }
        }

        private async Task<CheckoutPreparationPlan> PlanPreparationAsync(TaskCommandBinding binding, Inputs baseline,
            IReadOnlyList<CheckoutPreparationChoice> choices, CancellationToken ct)
        {
            using var scope = _runner._services.CreateScope();
            async Task<InlineGenerationPlan> ReadRoute(CancellationToken token)
            {
                await CheckPreparationAsync(binding, baseline, false, null, token).ConfigureAwait(false);
                var (task, actual) = await ResolveAsync(token).ConfigureAwait(false);
                if (binding != actual) throw new InvalidOperationException("The planning checkout changed.");
                var prefs = new AppPreferencesStore(_paths).ReadForTaskControl();
                var lane = task.Selection?.Route ?? task.LaneName;
                var model = task.Selection?.Model ?? (lane is null ? null : task.ModelChoices.GetValueOrDefault(lane));
                var routes = _runner.ReadRouteStatus(lane, model, prefs.HandOffOnRefusal);
                if (routes.StartingLane is not { } start || routes.StartingModel is not { } selectedModel)
                    throw new InvalidOperationException("Choose a planning model for this task.");
                var selected = routes.Options.FirstOrDefault(l => l.Provider == start.Provider && l.Model == selectedModel && l.LocalInferenceRoute is not null)
                    ?? start with { Model = selectedModel };
                return new(selected with { Name = start.Name },
                    prefs.HandOffOnRefusal && routes.Fallback.State == CodingRefusalFallbackState.Configured ? routes.Fallback.Lane : null,
                    task.LocalInferenceOnly, task.StartingPreferenceRevision, task.DestinationRevision, prefs.HandOffOnRefusal);
            }
            var (task, _) = await ResolveAsync(ct).ConfigureAwait(false);
            var prefs = new AppPreferencesStore(_paths).ReadForTaskControl();
            var request = await SwarmCodePermissions.BindTaskTurnAsync(new() { ConversationId = TaskId, UserMessage = "Prepare checkout",
                Workspace = new CodingWorkspace { RepositoryRoot = binding.WorkingDirectory, TaskWorktree = binding.Worktree } },
                SwarmCodePermissions.ForSession(prefs.Mode, task), scope.ServiceProvider, scope.ServiceProvider.GetService<ICodingWorkspaceResolver>(),
                null, task, ct).ConfigureAwait(false);
            return await CheckoutPreparationPlanner.PlanAsync(scope.ServiceProvider, SwarmCodeTurnPolicy.Apply(request, request.Permissions!, "swarmcode-app"),
                choices, ReadRoute, ct).ConfigureAwait(false);
        }
    }
}
