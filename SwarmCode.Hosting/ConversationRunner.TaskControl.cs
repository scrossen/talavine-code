using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SwarmCore.Agent.Runtime;
using SwarmCore.Skills.Models;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.TaskControl;

namespace SwarmCode.Hosting;

public sealed partial class ConversationRunner
{
    private LocalTaskControlServer? _desktopEndpoint;
    private OwnedTaskControl? _desktopControl;
    public bool HasPublishedDesktopControl { get { lock (_gate) return !_disposed && _desktopEndpoint is not null; } }

    public async Task PublishDesktopControlAsync(CancellationToken ct = default, string? discoveryDirectory = null)
    {
        if (HasPublishedDesktopControl) return;
        if (_taskOwner is null || !_taskReady || await ResolveSessionWorkspaceAsync(ct).ConfigureAwait(false) is not { } workspace) return;
        var control = await AttachLocalControlAsync(workspace.FullRoot, ct, alreadyRestored: true).ConfigureAwait(false);
        var server = new LocalTaskControlServer(control, discoveryDirectory ?? HeadlessTaskHost.DiscoveryDirectory, _logger);
        lock (_gate)
        {
            if (_disposed) return;
            if (_desktopEndpoint is not null) return;
            // StartAsync publishes synchronously on success. Dispose cannot release this owner between publication and registration.
            server.StartAsync().GetAwaiter().GetResult();
            _desktopEndpoint = server;
            _desktopControl = control;
        }
    }

    internal async Task<OwnedTaskControl> AttachLocalControlAsync(string checkout, CancellationToken ct, bool alreadyRestored = false)
    {
        var paths = _services.GetRequiredService<SwarmCodeDataPaths>();
        var catalog = _services.GetRequiredService<WorkspaceSessionCatalog>();
        var tasks = new IdeCompanionTasks(catalog, paths, _ => null);
        var task = await tasks.FindAsync(checkout, ConversationId, ct).ConfigureAwait(false)
            ?? throw new TaskControlConflictException("The saved task does not match this checkout.");
        var binding = new TaskControlBinding(tasks.ProfileId, task.Id, task.WorkingRoot, task.BindingId,
            _taskOwner?.Generation ?? throw new InvalidOperationException("A task owner is required."));
        string? hold = null;
        try { if (!alreadyRestored) await LoadHistoryAsync(ct).ConfigureAwait(false); }
        catch (TaskRecoveryRequiredException ex) { hold = ex.Message; }
        var saved = hold is null ? null : _jobs?.Load(task.Id);
        return new(this, binding, tasks, catalog, paths, hold, hold is null ? null : TaskObservation.Read(paths, task.Id),
            saved?.RouteSwitchTurnId ?? saved?.RouteSwitches.LastOrDefault()?.TurnId, alreadyRestored ? "desktop" : "headless");
    }

    internal sealed partial class OwnedTaskControl(ConversationRunner runner, TaskControlBinding binding,
        IdeCompanionTasks tasks, WorkspaceSessionCatalog catalog, SwarmCodeDataPaths paths, string? recoveryHold,
        TaskObservation? heldObservation, string? heldLastRun, string ownerKind) : ILocalTaskControl, ILocalInlineCompletion, ILocalTaskDebugger
    {
        private readonly FileTaskControlJournal _journal = new(paths, binding.TaskId);
        private readonly AppPreferencesStore _preferences = new(paths);
        private readonly Dictionary<Guid, Task<TaskControlReceipt>> _pending = [];
        private bool _closed;
        private Task? _openingHooks;
        public TaskControlBinding Binding => binding;
        public string OwnerKind => ownerKind;
        public TaskEditorSelections EditorSelections { get; } = new(binding.Checkout);
        public async Task<string> ReadTitleAsync(CancellationToken ct)
        {
            var task = await SessionAsync(ct).ConfigureAwait(false);
            lock (runner._gate)
                if (_closed || runner._disposed) throw new TaskControlConflictException("This task owner has closed.");
            return task.Title.Length <= 160 ? task.Title : task.Title[..160];
        }

        public Task OpenSessionHooksAsync(CancellationToken ct)
        {
            lock (runner._gate)
            {
                if (_closed || runner._disposed) throw new ObjectDisposedException(nameof(OwnedTaskControl));
                if (recoveryHold is not null) return Task.CompletedTask;
                return _openingHooks ??= runner.RunSessionStartHooksAsync(runner._entries.Count == 0 ? "new" : "resume", ct);
            }
        }

        private async Task<WorkspaceSessionInfo> SessionAsync(CancellationToken ct)
        {
            var view = await tasks.FindAsync(binding.Checkout, binding.TaskId, ct).ConfigureAwait(false);
            var task = await catalog.ObserveAsync(binding.TaskId, ct).ConfigureAwait(false);
            if (task is null || view?.BindingId != binding.BindingId)
                throw new TaskControlConflictException("The task checkout changed. Attach again.");
            return task;
        }

        private static (string? Lane, string? Model) Starting(WorkspaceSessionInfo task)
        {
            var lane = task.Selection?.Route ?? task.LaneName;
            return (lane, task.Selection?.Model ?? (lane is null ? null : task.ModelChoices.GetValueOrDefault(lane)));
        }

        public async Task<TaskControlStatus> ReadAsync(int cursor, CancellationToken ct)
        {
            var task = await SessionAsync(ct).ConfigureAwait(false);
            SwarmCore.Abstractions.Budgets.TaskModelBudgetView? budgetView = null;
            string? budgetError = null;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
                try { budgetView = await catalog.ReadBudgetAsync(task.Id, deadline.Token).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or InvalidDataException or JsonException
                    or TimeoutException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
                { budgetError = "Provider budget unavailable. Spending is held. Reopen or restore the saved budget."; }
            }
            var prefs = _preferences.ReadForTaskControl();
            var (lane, model) = Starting(task);
            var local = task.LocalInferenceOnly;
            var route = runner.ReadRouteStatus(lane, model, prefs.HandOffOnRefusal);
            lock (runner._gate)
            {
                if (_closed || runner._disposed) throw new TaskControlConflictException("This task owner has closed.");
                var count = heldObservation?.Entries.Count ?? runner._entries.Count;
                if (cursor < 0 || cursor > count) throw new TaskControlConflictException("Refresh the transcript from its beginning.");
                var journal = _journal.Read();
                var hold = recoveryHold ?? (journal.Items.Any(i => i.Receipt.State == "Uncertain") ? "Inspect the unsettled command." : null);
                var entries = heldObservation is null ? runner._entries.Skip(cursor).Take(16).Select(Project).ToArray()
                    : heldObservation.Entries.Skip(cursor).Take(16).Select((e, n) => Bounded("saved-" + (cursor + n), e.Kind, e.Text)).ToArray();
                var state = hold is not null ? "Held" : !runner._running ? runner._jobState ?? "Idle"
                    : runner._turnCts?.IsCancellationRequested == true ? "Stopping"
                    : runner._editorEditRunId is not null ? "EditingSelection"
                    : runner._entries.OfType<PermissionEntry>().Any(p => p.IsPending && runner._broker?.IsPendingFor(p.RequestId, binding.TaskId) == true) ? "WaitingForPermission"
                    : runner._entries.OfType<QuestionEntry>().Any(q => q.IsPending && runner._questions?.PendingRequestIds.Contains(q.RequestId) == true) ? "WaitingForAnswer"
                    : "Running";
                var editing = runner._editorEditRunId is not null;
                var fallback = route.Fallback.Lane;
                var activeLocal = runner._running && (runner._editorEditRunId is null ? runner._jobLocalInferenceOnly : _editLocalOnly);
                var fallbackState = (local || activeLocal) && fallback is not null && (fallback.IsNative
                    || fallback.LocalInferenceRoute?.Matches(fallback.Provider, fallback.Model) != true)
                    ? "HeldByLocalInference" : route.Fallback.State.ToString();
                return new(binding, journal.Revision, runner.ControlledActiveRunId, heldLastRun ?? runner.LastRouteSwitchTurnId,
                    state, hold, new(route.StartingLane?.Provider, route.StartingModel),
                    editing ? _editResult?.Reported : route.ReportedRoute is { } reported ? new(reported.Provider, reported.Model) : null,
                    fallbackState, new(fallback?.Provider, fallback?.Model), local, runner._planMode,
                    CodingPermissionPolicy.Name(SwarmCodePermissions.ForSession(prefs.Mode, task)), cursor + entries.Length,
                    cursor + entries.Length < count, entries, journal.Items.Select(i => i.Receipt).ToArray())
                {
                    Budget = budgetView, BudgetError = budgetError, OwnerKind = ownerKind, SettingsStamp = Stamp(task, prefs, budgetView), EntryCount = count,
                    StartingLane = route.StartingLane?.Name ?? lane, HandOffOnRefusal = prefs.HandOffOnRefusal,
                    Selected = editing ? _editResult?.Selected : route.SelectedRoute is { } selected ? new(selected.Provider, selected.Model) : null,
                    FallbackExplanation = route.Fallback.Explanation,
                    PlanEntries = runner._plan.Items.Take(32).Select(i => new TaskControlPlanEntry(Clip(i.Content, 512), i.Status.ToString())).ToArray(),
                    Proposal = runner.PlanAwaitingApproval && runner._proposalId is { } id && runner._proposalText is { } text
                        ? new(id, Clip(text, 8192), text.Length > 8192) : null,
                    ActiveLocalInferenceOnly = runner._running && (local || activeLocal),
                    Routes = Options(route, local, activeLocal), PendingInputs = Inputs(),
                    Switches = runner.RouteSwitches.TakeLast(16).Select(s => new TaskControlSwitch(s.RequestId,s.TurnId,s.LaneName,s.Provider,
                        s.Model,s.Status.ToString(),s.Reason is { } reason ? Clip(reason, 512) : null)).ToArray()
                };
            }
        }

        private static string Clip(string text, int limit) => text.Length > limit ? text[..limit] : text;

        private string Stamp(WorkspaceSessionInfo task, AppPreferences prefs, SwarmCore.Abstractions.Budgets.TaskModelBudgetView? budget) => Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { BudgetRoot = budget?.RootTaskId, BudgetRevision = budget?.Revision, task.Selection, task.StartingPreferenceRevision, task.LaneName, task.DestinationRevision, task.LocalInferenceOnly,
                task.PermissionMode, prefs.Mode, prefs.HandOffOnRefusal, prefs.ControlRevision, runner._planRevision, runner._proposalId, runner._plan.UpdatedUtc })));

        private static IReadOnlyList<TaskControlOption> Options(CodingRouteStatusSnapshot route, bool local, bool activeLocal = false)
            => route.Options.Take(96).Select(l => {
                var qualified = !l.IsNative && l.LocalInferenceRoute?.Matches(l.Provider, l.Model) == true;
                return new TaskControlOption(l.Name, l.Provider, l.Model, l.SelectionLabel, l.IsNative, qualified, !local || qualified, !(local || activeLocal) || qualified);
            }).ToArray();

        private static TaskControlInput PermissionInput(PermissionEntry permission)
        {
            var truncated = permission.Permissions.Count > 16 || permission.Permissions.Any(p => p.Length > 256) || permission.Title.Length > 1024;
            return new(permission.RequestId, "permission", Clip(permission.Title,1024),
                permission.Permissions.Take(16).Select(p => Clip(p,256)).ToArray(), [], false, false,
                !truncated, truncated, truncated ? "Open the full permission request on desktop to approve it." : null);
        }

        private IReadOnlyList<TaskControlInput> Inputs()
        {
            if (!runner._running || runner._turnCts?.IsCancellationRequested == true) return [];
            var permissions = runner._broker;
            var questions = runner._questions?.PendingRequestIds;
            return runner._entries.Select(e => e switch {
                PermissionEntry p when p.IsPending && permissions?.IsPendingFor(p.RequestId, binding.TaskId) == true =>
                    PermissionInput(p),
                QuestionEntry q when q.IsPending && questions?.Contains(q.RequestId) == true =>
                    new TaskControlInput(q.RequestId,"question",Clip(q.Question,2000),[],q.Options.Take(16).Select(o => Clip(o.Label, 512)).ToArray(),q.AllowMultiple,q.AllowFreeText),
                _ => null }).OfType<TaskControlInput>().Take(8).ToArray();
        }

        private static TaskControlEntry Project(TranscriptEntry entry)
        {
            var (kind, text) = entry switch
            {
                UserEntry e => ("user", e.Text), AssistantEntry e => ("assistant", e.Text),
                ToolCallEntry e => ("tool", e.ToolName + " " + e.State),
                NoticeEntry e => ("notice", e.Text), PermissionEntry e => ("permission", e.Title),
                QuestionEntry e => ("question", e.Question),
                SideBySideComparisonEntry e => ("comparison", $"{e.Comparison.ModeLabel}: {e.Comparison.Prompt}"),
                _ => ("changes", "Workspace changes"),
            };
            return Bounded(entry.Id, kind, text);
        }

        private static TaskControlEntry Bounded(string id, string kind, string text)
            => new(id, kind, text.Length <= 1024 ? text : text[..1024], text.Length > 1024);

        public async Task<TaskControlReceipt> ApplyAsync(TaskControlCommand command, CancellationToken ct)
        {
            if (!LocalTaskControlServer.Valid(command) || command.Binding with { OwnerGeneration = binding.OwnerGeneration } != binding)
                throw new TaskControlConflictException("The command does not identify this task and checkout.");
            var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(command)));
            // Cancellation names an existing run and cannot widen authority. File mutation still checks
            // the live owner and deletion fence. A preference writer must never delay Stop.
            if (command.Operation is "stop" or "editorEdit.cancel")
            {
                var current = await SessionAsync(ct).ConfigureAwait(false);
                return await Admit(command, current, null, fingerprint, ct).ConfigureAwait(false);
            }
            // A command bound to a retiring generation must reconnect, never wait on the endpoint being drained.
            using var admission = runner.RuntimeWork?.TryEnter();
            if (runner.RuntimeWork is not null && admission is null) throw new TaskControlConflictException("The desktop runtime is changing. Refresh the connection.");
            Task<TaskControlReceipt> result;
            using (await catalog.AcquireControlAdmissionAsync(ct).ConfigureAwait(false))
            {
                var task = await SessionAsync(ct).ConfigureAwait(false);
                Task<TaskControlReceipt>? existing;
                lock (runner._gate)
                {
                    if (_closed || runner._disposed) throw new TaskControlConflictException("This task owner has closed.");
                    existing = Prior(command, fingerprint, _journal.Read());
                }
                if (existing is not null) result = existing;
                else
                {
                    var budget = command.Version == 2 ? await catalog.ReadBudgetUnderLeaseAsync(task.Id, ct).ConfigureAwait(false) : null;
                    result = _preferences.WithControlSettings(prefs => Admit(command, task, prefs, fingerprint, ct, budget));
                }
            }
            var receipt = await result.ConfigureAwait(false);
            if (receipt.Operation == "route.setStarting" && receipt.State == "Accepted")
            {
                runner.NotifyRouteSwitch();
                try { catalog.NotifyControlSelectionChanged(); }
                catch (Exception ex) { runner._logger.LogDebug(ex, "An observer failed after saving the starting route."); }
            }
            return receipt;
        }

        private Task<TaskControlReceipt>? Prior(TaskControlCommand command, string fingerprint, FileTaskControlJournal.State journal)
        {
            var existing = journal.Items.FirstOrDefault(i => i.Receipt.OperationId == command.OperationId);
            if (existing is null) return null;
            if (existing.Fingerprint != fingerprint) throw new TaskControlConflictException("That operation ID belongs to another command.");
            return _pending.GetValueOrDefault(command.OperationId) ?? Task.FromResult(existing.Receipt);
        }

        private Task<TaskControlReceipt> Admit(TaskControlCommand command, WorkspaceSessionInfo task, AppPreferences? prefs, string fingerprint, CancellationToken ct, SwarmCore.Abstractions.Budgets.TaskModelBudgetView? budget = null)
        {
            lock (runner._gate)
            {
                if (_closed || runner._disposed) throw new TaskControlConflictException("This task owner has closed.");
                using var owner = runner.BindTaskOwner();
                var journal = _journal.Read();
                if (Prior(command, fingerprint, journal) is { } existing) return existing;
                if (command.Binding != binding || command.ExpectedRevision != journal.Revision
                    || command.ExpectedRunId != (runner.ControlledActiveRunId)
                    || command.ExpectedLastRunId != runner.LastRouteSwitchTurnId)
                    throw new TaskControlConflictException("The owner, run or control revision changed. Refresh the task.");
                var stopping = command.Operation is "stop" or "editorEdit.cancel";
                if (command.Operation == "editorEdit.cancel" && runner._editorEditRunId != command.ExpectedRunId)
                    throw new TaskControlConflictException("That selection edit is no longer running.");
                if (!stopping && runner._editorEditRunId is not null) throw new TaskControlConflictException("Finish the active edit before changing this task.");
                if (!stopping && (recoveryHold is not null || !runner._taskReady || journal.Items.Any(i => i.Receipt.State == "Uncertain")))
                    throw new TaskControlConflictException("Inspect the unsettled work before sending a command.");
                if (!stopping && (runner._forking || runner._clearing || runner._undoing))
                    throw new TaskControlConflictException("Wait for the current task operation.");
                if (!stopping && runner._savingPlan) throw new TaskControlConflictException("Wait for the pending plan setting.");
                if (command.Operation is "send" or "plan.approve" or "editorEdit.request" && (runner.HasActiveOrQueuedWork || journal.Items.Any(i => i.Receipt.State == "Claimed")))
                    throw new TaskControlConflictException("Finish the active work before sending a new request.");
                if (!stopping && command.Version == 2 && command.ExpectedSettingsStamp != Stamp(task, prefs!, budget))
                    throw new TaskControlConflictException("Task settings changed. Refresh the task.");
                if (command.Operation == "plan.approve" && (!runner.PlanAwaitingApproval || runner._proposalId != command.Value!.ProposalId || runner._proposalText is { Length: > 8192 }))
                    throw new TaskControlConflictException("This plan is no longer awaiting approval.");
                if (command.ExpectedRunId is not null && !stopping && runner._turnCts?.IsCancellationRequested != false)
                    throw new TaskControlConflictException("This run is stopping.");
                var value = command.Value;
                if (command.Operation is "budget.set" or "budget.account")
                {
                    var currentBudget = budget!;
                    if (task.Id != currentBudget.RootTaskId || value!.BudgetRoot != currentBudget.RootTaskId || value.BudgetRevision != currentBudget.Revision)
                        throw new TaskControlConflictException("Refresh the root task before changing its provider budget.");
                }
                TaskControlInput? input = null;
                if (command.Operation is "permission.respond" or "question.answer")
                {
                    input = Inputs().FirstOrDefault(i => i.Id == value!.InputId);
                    if (input is null || input.Kind != (command.Operation == "permission.respond" ? "permission" : "question"))
                        throw new TaskControlConflictException("This input is no longer pending.");
                    if (!input.CanApprove && value!.Choice != "deny") throw new TaskControlConflictException(input.Reason!);
                    if (input.Kind == "question" && ((!input.AllowFreeText && !string.IsNullOrEmpty(value!.Text))
                        || !input.AllowMultiple && value!.Selected is { Length: > 1 }
                        || value!.Selected?.Any(s => !input.Options.Contains(s, StringComparer.Ordinal)) == true))
                        throw new TaskControlConflictException("Choose one of the offered answers.");
                }
                if (command.Operation is "route.setStarting" or "route.switchActive")
                {
                    var (startingLane, startingModel) = Starting(task);
                    var routes = Options(runner.ReadRouteStatus(startingLane, startingModel, prefs!.HandOffOnRefusal),
                        task.LocalInferenceOnly || (command.Operation == "route.switchActive" && runner._jobLocalInferenceOnly));
                    if (!routes.Any(r => r.CanStart && r.Lane == value!.Lane && r.Provider == value.Provider && (value.Model == null || r.Model == value.Model)))
                        throw new TaskControlConflictException("The selected route is unavailable under this task's policy.");
                }
                IdeDocumentContext? document = null;
                ct.ThrowIfCancellationRequested();
                var run = command.Operation is "send" or "plan.approve" or "editorEdit.request" ? Guid.NewGuid().ToString("N") : command.ExpectedRunId;
                var claim = new TaskControlReceipt(command.OperationId, checked(journal.Revision + 1), command.Operation, "Claimed", run, "Command saved.");
                if (command.EditorContext is { } included)
                    document = EditorSelections.Confirm(included, () => _journal.Save(journal, new(claim, fingerprint)));
                else _journal.Save(journal, new(claim, fingerprint));
                try
                {
                    if (command.Operation == "editorEdit.request")
                        return Task.FromResult(StartEdit(command, document!, task, prefs!, claim, fingerprint));
                    if (stopping)
                    {
                        if (command.Operation == "editorEdit.cancel") runner._turnCts!.Cancel();
                        else runner.Cancel();
                        return Task.FromResult(Finish(claim, fingerprint, "Accepted", "Stop requested for this run."));
                    }
                    if (command.Operation == "plan.set")
                    {
                        var plan = CompleteAsync(runner.SavePlanModeAsync(value!.Enabled!.Value, command.OperationId), claim, fingerprint, "Plan mode saved.");
                        if (!plan.IsCompleted) _pending[claim.OperationId] = plan;
                        return plan;
                    }
                    if (command.Operation == "budget.account")
                    {
                        catalog.AccountUnderLeaseAsync(task.Id, value!.BudgetRoot!, value.BudgetRevision!.Value, value.ChargeId!.Value,
                            command.OperationId, CancellationToken.None).GetAwaiter().GetResult();
                        return Task.FromResult(Finish(claim, fingerprint, "Accepted", "The full provider ceiling was accounted."));
                    }
                    if (command.Operation == "budget.set")
                    {
                        catalog.SetBudgetUnderLeaseAsync(task.Id, value!.BudgetRoot!, value.BudgetRevision!.Value, value.LimitUsd,
                            command.OperationId, CancellationToken.None).GetAwaiter().GetResult();
                        return Task.FromResult(Finish(claim, fingerprint, "Accepted", "Provider budget saved."));
                    }
                    if (command.Operation == "route.setStarting")
                    {
                        catalog.SetControlStartingUnderLease(task.Id, task.StartingPreferenceRevision, value!.Lane!, value.Model, command.OperationId);
                        return Task.FromResult(Finish(claim, fingerprint, "Accepted", "Starting route saved."));
                    }
                    if (command.Operation == "route.switchActive")
                        return SwitchAsync(claim, fingerprint, value!);
                    if (input is not null)
                    {
                        var delivered = input.Kind == "permission" ? runner.TryRespond(input.Id, value!.Choice != "deny",
                            value.Choice == "task" ? PermissionGrantScope.Conversation : PermissionGrantScope.Once)
                            : runner.AnswerQuestion(input.Id, value!.Text, value.Selected);
                        return Task.FromResult(Finish(claim, fingerprint, delivered ? "Accepted" : "Rejected",
                            delivered ? "Response delivered." : "The input is no longer pending."));
                    }
                    var (lane, model) = Starting(task);
                    var intake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!runner.TrySendCore(command.Operation == "plan.approve" ? SwarmCore.Coding.Planning.CodingPlanMode.ApprovalMessage : command.Text!, lane, prefs!.Mode, prefs.HandOffOnRefusal, model, false, null, null, null,
                        reportIntake: intake, logicalRunId: run, localInferenceOnly: task.LocalInferenceOnly, editorDocument: document))
                        return Task.FromResult(Finish(claim, fingerprint, "Rejected", "The task is busy. The command did not start."));
                    if (command.Operation == "plan.approve") runner.ChangePlanMode(false, command.OperationId);
                    // The completion outlives this HTTP request. Only protected durable intake can settle the receipt.
                    var result = CompleteAsync(intake.Task, claim, fingerprint, "Request saved for this run.");
                    _pending[command.OperationId] = result;
                    return result;
                }
                catch (InvalidOperationException ex) when (command.Operation is "budget.set" or "budget.account")
                {
                    return Task.FromResult(Finish(claim, fingerprint, "Rejected", ex.Message));
                }
                catch (Exception ex)
                {
                    runner._logger.LogWarning(ex, "A claimed task control operation could not be settled.");
                    return Task.FromResult(Finish(claim, fingerprint, "Uncertain", "Inspect the saved task before sending more commands."));
                }
            }
        }

        private Task<TaskControlReceipt> SwitchAsync(TaskControlReceipt claim, string fingerprint, TaskControlValue value)
        {
            var queued = runner.RequestRouteSwitchAsync(claim.RunId!, claim.OperationId.ToString("N"), value.Lane!, value.Provider!, value.Model!);
            var result = CompleteAsync(queued, claim, fingerprint, "Switch request saved.", () => queued.Result.Status != RouteSwitchStatus.Held);
            if (!result.IsCompleted) _pending[claim.OperationId] = result;
            return result;
        }

        private async Task<TaskControlReceipt> CompleteAsync(Task intake, TaskControlReceipt claim, string fingerprint, string detail, Func<bool>? accepted = null)
        {
            bool saved;
            try { await intake.ConfigureAwait(false); saved = true; }
            catch (Exception) { saved = false; }
            lock (runner._gate)
            {
                try
                {
                    using var owner = runner.BindTaskOwner();
                    var confirmed = saved && (accepted?.Invoke() ?? true);
                    var receipt = Finish(claim, fingerprint, confirmed ? "Accepted" : saved ? "Rejected" : "Uncertain",
                        confirmed ? detail : saved ? "The request was held." : "Durable intake was not confirmed. Inspect the task.");
                    runner.NotifyRouteSwitch();
                    return receipt;
                }
                finally { _pending.Remove(claim.OperationId); }
            }
        }

        private TaskControlReceipt Finish(TaskControlReceipt claim, string fingerprint, string state, string detail)
        {
            var receipt = claim with { State = state, Detail = detail };
            _journal.Save(_journal.Read(), new(receipt, fingerprint));
            return receipt;
        }

        public async Task StopAndDrainAsync()
        {
            Task[] pending;
            lock (runner._gate)
            {
                _closed = true;
                _debugger?.Close();
                if (runner._debuggerOwner == this) runner._debuggerOwner = null;
                EditorSelections.TokenRetired -= RetireSelection;
                _editResult = null;
                if (runner._running) runner.Cancel();
                pending = _pending.Values.ToArray();
            }
            await Task.WhenAll([.. pending, Completions.CloseAsync()]).ConfigureAwait(false);
        }
    }
}
