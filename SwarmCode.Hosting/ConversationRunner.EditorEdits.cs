using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.TaskControl;

namespace SwarmCode.Hosting;

public sealed partial class ConversationRunner
{
    // Ephemeral presentation from the currently admitted proposal. Ordinary chat persistence keeps
    // its own lane, phase and usage, including when a follow-up is queued during the edit.
    private sealed record EditActivity(string Id, DateTime Started, IReadOnlyList<AgentModelRoute> Routes,
        string? ExecutionId = null, AgentModelRoute? Reported = null, long? ReportedTokens = null)
    {
        public AgentModelRoute? Selected => Routes.LastOrDefault();
    }
    private EditActivity? _editActivity;
    private string? _editorEditRunId => _editActivity?.Id;
    private string? ControlledActiveRunId => _running ? _editorEditRunId ?? LastRouteSwitchTurnId : null;

    internal sealed partial class OwnedTaskControl
    {
        private TaskEditorEditResult? _editResult;
        private TaskEditorContextRef? _editSelection;
        private bool _listeningForStage;
        private bool _editLocalOnly;

        private void RetireSelection(string token)
        {
            lock (runner._gate)
                if (_editSelection?.Token == token && _editResult is { } edit) ExpireEdit(edit.RunId);
        }

        public async Task<TaskEditorEditResult> ReadEditorEditAsync(string runId, TaskEditorContextRef selection, CancellationToken ct)
        {
            await SessionAsync(ct).ConfigureAwait(false);
            lock (runner._gate)
            {
                if (_closed || runner._disposed) throw new TaskControlConflictException("This task owner has closed.");
                if (_editResult?.RunId == runId && _editSelection == selection)
                {
                    try { EditorSelections.Resolve(selection); return _editResult; }
                    catch (TaskControlConflictException) { ExpireEdit(runId); }
                }
                return new(runId, "Expired", "The proposal or selection is no longer available. Request a new edit.");
            }
        }

        private void ExpireEdit(string runId)
        {
            lock (runner._gate)
            {
                if (_editResult?.RunId != runId) return;
                _editResult = null;
                _editSelection = null;
                if (runner._editorEditRunId == runId) runner._turnCts?.Cancel();
            }
        }

        // Called under the owner's gate, after checking the exact stage and durably claiming the operation.
        private TaskControlReceipt StartEdit(TaskControlCommand command, IdeDocumentContext document, WorkspaceSessionInfo task,
            AppPreferences prefs, TaskControlReceipt claim, string fingerprint)
        {
            var selection = command.EditorContext!;
            if (document.SelectionText.Length == 0 || document.StartLine == document.EndLine && document.StartColumn == document.EndColumn)
                return Finish(claim, fingerprint, "Rejected", "Select a nonempty range before requesting an edit.");
            TimeSpan remaining;
            try { remaining = EditorSelections.Remaining(selection); }
            catch (TaskControlConflictException) { remaining = TimeSpan.Zero; }
            if (remaining <= TimeSpan.Zero) return Finish(claim, fingerprint, "Rejected", "The selection expired.");
            var admission = runner._runAdmission.TryEnterTurn();
            if (admission is null) return Finish(claim, fingerprint, "Rejected", "The execution owner is busy.");
            TaskControlReceipt accepted;
            try { accepted = Finish(claim, fingerprint, "Accepted", "Selection edit accepted."); }
            catch { admission.Dispose(); throw; }
            var runId = claim.RunId!;
            var (lane, model) = Starting(task);
            var request = new CodingTurnRequest
            {
                ConversationId = task.Id, UserMessage = command.Text!, SelectionEdit = new(document.SelectionText),
                Workspace = new CodingWorkspace { RepositoryRoot = binding.Checkout }, LaneName = lane, ModelOverride = model,
                LocalInferenceOnly = task.LocalInferenceOnly, AllowHandOff = prefs.HandOffOnRefusal, HostToolsWithheld = true,
            };
            if (!_listeningForStage)
            {
                EditorSelections.TokenRetired += RetireSelection;
                _listeningForStage = true;
            }
            _editSelection = selection;
            _editResult = new(runId, "Running", "Preparing an edit proposal.");
            _editLocalOnly = task.LocalInferenceOnly;
            runner._editActivity = new(runId, DateTime.UtcNow, []);
            runner._turnCts?.Dispose();
            runner._turnCts = new();
            var cancellation = runner._turnCts.Token;
            runner._runtimeHandoffEligible = false;
            runner._completionCommitted = false;
            runner._running = true;
            runner._turnTask = Task.Run(async () =>
            {
                using (admission)
                using (runner.BindTaskOwner())
                {
                    try
                    {
                        runner.NotifyRouteSwitch();
                        using var stopping = cancellation.Register(() => ThreadPool.QueueUserWorkItem(_ => runner.NotifyRouteSwitch()));
                        var worker = runner._services.GetRequiredService<ICodingTurnOrchestrator>();
                        var final = new TaskEditorEditResult(runId, "Held", "The selected route could not produce an edit.");
                        await foreach (var e in worker.RunAsync(request, cancellation).ConfigureAwait(false))
                        {
                            cancellation.ThrowIfCancellationRequested();
                            var notify = false;
                            lock (runner._gate)
                            {
                                if (_editResult?.RunId != runId || runner._editActivity is not { } activity) break;
                                EditorSelections.Resolve(selection);
                                if (e is CodingLaneSelected selected)
                                {
                                    var selectedRoute = new AgentModelRoute(selected.Lane.Name, selected.Lane.Provider, selected.Lane.Model,
                                        selected.Lane.ModelLocation, DateTime.UtcNow, "Selected for edit proposal");
                                    runner._editActivity = activity with { Routes = [..activity.Routes, selectedRoute], ExecutionId = selected.TurnId, Reported = null };
                                    notify = true;
                                    var route = new TaskControlRoute(selected.Lane.Provider, selected.Lane.Model);
                                    _editResult = _editResult with { Starting = _editResult.Starting ?? route, Selected = route,
                                        Reported = null, UsedFallback = selected.Attempt > 1 };
                                    final = final with { Starting = _editResult.Starting, Selected = route, Reported = null, UsedFallback = selected.Attempt > 1 };
                                }
                                if (activity.ExecutionId == e.TurnId && activity.Selected is { } working)
                                {
                                    var usage = e as TurnUsageReported;
                                    var proposal = e as CodingSelectionEditResult;
                                    var reported = proposal?.ReportedModel ??
                                        (usage is not null && working.Provider == usage.Provider ? usage.Model : null);
                                    if (proposal is not null || usage is not null)
                                    {
                                        var observed = reported is not null && ModelResponseLearning.IsExactModel(reported)
                                            ? working with { Model = reported!, ObservedUtc = DateTime.UtcNow, Origin = "Provider-reported model",
                                                Location = reported == working.Model ? working.Location : CodingModelLocation.Unknown }
                                            : activity.Reported;
                                        var measured = usage is { Estimated: false } ? (activity.ReportedTokens ?? 0) +
                                            Math.Max(0L, usage.InputTokens) + Math.Max(0L, usage.OutputTokens) : activity.ReportedTokens;
                                        runner._editActivity = activity with { Reported = observed, ReportedTokens = measured };
                                        _editResult = _editResult with { Reported = observed is null ? null : new(observed.Provider, observed.Model) };
                                        final = final with { Reported = _editResult.Reported };
                                        notify = true;
                                    }
                                    if (proposal is not null)
                                        final = final with { State = proposal.Replacement is null ? "Held" : "Ready",
                                            Detail = proposal.Detail, Replacement = proposal.Replacement };
                                }
                                if (e is CodingLanesExhausted exhausted) final = final with { Detail = exhausted.Reason };
                                if (e is CodingLaneSkipped skipped) final = final with { Detail = skipped.Reason };
                            }
                            if (notify) runner.NotifyRouteSwitch();
                        }
                        lock (runner._gate)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            if (_editResult?.RunId == runId) EditorSelections.Confirm(selection, () => _editResult = final);
                        }
                    }
                    catch (TaskControlConflictException) { ExpireEdit(runId); }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                    catch (Exception)
                    {
                        lock (runner._gate) if (_editResult?.RunId == runId)
                            _editResult = _editResult with { State = "Held", Detail = "The route did not finish the edit." };
                    }
                    finally
                    {
                        lock (runner._gate)
                        {
                            if (_editResult?.RunId == runId && cancellation.IsCancellationRequested)
                                _editResult = _editResult with { State = "Cancelled", Detail = "The edit was cancelled.", Replacement = null };
                            runner._editActivity = null;
                            runner._running = false;
                        }
                    }
                }
                runner.NotifyRouteSwitch();
                runner.StartNextQueued();
            });
            return accepted;
        }
    }
}
