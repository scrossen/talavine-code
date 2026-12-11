using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Actions;
using SwarmCore.Coding.Routing;

namespace SwarmCode.App.Components.Pages;

public partial class Session
{
    private IReadOnlyList<CodingActionResolved> _sessionActions = [];
    private CodingActionRunProgress? _sessionActionRun;
    private IDisposable? _sessionActionHostRegistration;
    private bool _openProjectCommandsPending;
    private CodingCrystalDistillationDraft? _distillDraft;
    private bool _distillBusy;
    private string? _distillError;

    private CodingActionSurfaceContext CurrentActionSurfaceContext => new(
        HasChanges: HasPostWorkChanges,
        HasWorktree: _session?.TaskWorktree is not null,
        AfterFailedBuild: _runner?.ProjectCommandAcceptance?.Status == CodingAcceptanceStatus.Failed
            || _runner?.Acceptance?.Status == CodingAcceptanceStatus.Failed);

    private IEnumerable<CodingActionResolved> AfterResultActions
    {
        get
        {
            var ctx = CurrentActionSurfaceContext;
            return _sessionActions
                .Where(a => a.MatchesSurface(CodingActionPlacementSurface.AfterResult, ctx))
                .Where(a => !IsBuiltInProjectCommands(a) || (CanShowProjectCommands && _commandStrip?.IsProjectOpen != true))
                .OrderBy(a => a.FindPlacement(CodingActionPlacementSurface.AfterResult)?.Order ?? 0)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase);
        }
    }

    private IEnumerable<CodingActionResolved> RailActions
    {
        get
        {
            var ctx = CurrentActionSurfaceContext;
            return _sessionActions
                .Where(a => a.MatchesSurface(CodingActionPlacementSurface.Rail, ctx))
                .Where(a => !IsBuiltInProjectCommands(a) || CanShowProjectCommands)
                .OrderBy(a => a.FindPlacement(CodingActionPlacementSurface.Rail)?.Order ?? 0)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase);
        }
    }

    private static bool IsBuiltInProjectCommands(CodingActionResolved action)
        => action.Kind == CodingActionKind.BuiltIn
           && string.Equals(action.Definition.BuiltInHandler, CodingActionDefinition.ProjectCommandsBuiltInHandler, StringComparison.OrdinalIgnoreCase);

    private void AttachActionsSubscription()
    {
        App.ActionsChanged += OnActionsChanged;
        App.ActionRunProgressChanged += OnActionRunProgressChanged;
    }

    private void DetachActionsSubscription()
    {
        App.ActionsChanged -= OnActionsChanged;
        App.ActionRunProgressChanged -= OnActionRunProgressChanged;
        _sessionActionHostRegistration?.Dispose();
        _sessionActionHostRegistration = null;
    }

    private void RegisterSessionBuiltInActionHost()
    {
        _sessionActionHostRegistration?.Dispose();
        if (string.IsNullOrWhiteSpace(SessionId)) return;
        var targetSessionId = SessionId;
        _sessionActionHostRegistration = App.RegisterSessionActionHost(targetSessionId, async _ =>
        {
            if (_disposed || SessionId != targetSessionId || !CanShowProjectCommands) return false;
            await InvokeAsync(() =>
            {
                OpenProjectCommandsFromHost();
                StateHasChanged();
            });
            return true;
        });
    }

    private int _actionsReloadPending;

    private void OnActionsChanged()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _actionsReloadPending, 1) == 1) return;
        _ = InvokeAsync(async () =>
        {
            try
            {
                if (_disposed) return;
                await LoadSessionActionsAsync(_session?.RepositoryRoot ?? App.RepositoryRoot);
                SyncSessionActionRun();
                RequestRender();
            }
            finally
            {
                Interlocked.Exchange(ref _actionsReloadPending, 0);
            }
        });
    }

    private static bool ShouldDisplayActionRunCard(CodingActionRunProgress? progress)
        => progress is not null
           && !progress.Dismissed
           && !(progress.Kind == CodingActionKind.BuiltIn && progress.Status == CodingActionRunStatus.Succeeded);

    private void OnActionRunProgressChanged(CodingActionRunProgress progress)
    {
        if (_disposed) return;
        if (progress.Dismissed)
        {
            if (string.Equals(_sessionActionRun?.RunId, progress.RunId, StringComparison.Ordinal))
            {
                _sessionActionRun = null;
                RequestRender();
            }
            return;
        }
        if (!ShouldDisplayActionRunCard(progress)) return;
        if (string.Equals(progress.SessionId, SessionId, StringComparison.Ordinal)
            || string.Equals(_sessionActionRun?.RunId, progress.RunId, StringComparison.Ordinal))
        {
            _sessionActionRun = progress;
            RequestRender();
        }
    }

    private async Task LoadSessionActionsAsync(string? repositoryRoot)
    {
        try
        {
            var loaded = await Task.Run(() => App.ListActionsAsync(repositoryRoot));
            if (_disposed) return;
            _sessionActions = loaded;
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            _sessionActions = [];
            DesktopHost.LogToFile($"Could not load Crystals: {ex.Message}");
        }
        RebuildSlashCommandList();
    }

    private void RebuildSlashCommandList()
    {
        var seen = new HashSet<string>(BuiltInSlashCommands.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
        var list = new List<SwarmCore.Chat.Components.SlashCommand>(BuiltInSlashCommands);
        foreach (var action in _sessionActions)
        {
            if (!action.SupportsSlash || !seen.Add(action.Id)) continue;
            var desc = string.IsNullOrWhiteSpace(action.Description) ? action.Name : action.Description;
            list.Add(new SwarmCore.Chat.Components.SlashCommand(action.Id, $"{desc} (Crystal · 0 tokens)"));
        }
        foreach (var cmd in _customCommands)
        {
            if (!seen.Add(cmd.Name)) continue;
            list.Add(new SwarmCore.Chat.Components.SlashCommand(cmd.Name, cmd.Description));
        }
        _slashCommands = list;
    }

    private void SyncSessionActionRun()
    {
        var latest = App.ActionRunner.LatestForSession(SessionId);
        if (ShouldDisplayActionRunCard(latest))
        {
            _sessionActionRun = latest;
            return;
        }
        if (_sessionActionRun is { } cur)
        {
            var updated = App.ActionRunner.RecentRuns.FirstOrDefault(r => r.RunId == cur.RunId);
            _sessionActionRun = ShouldDisplayActionRunCard(updated) ? updated : null;
        }
    }

    private Task InvokeRailActionAsync(CodingActionResolved action)
    {
        if (IsBuiltInProjectCommands(action))
        {
            ToggleProjectCommandsFromHost();
            return Task.CompletedTask;
        }
        return InvokeSessionActionAsync(action);
    }

    private async Task InvokeSessionActionAsync(
        CodingActionResolved action,
        Dictionary<string, string>? arguments = null,
        bool bypassApproval = false,
        bool confirmed = false)
    {
        if (IsBuiltInProjectCommands(action))
        {
            OpenProjectCommandsFromHost();
            return;
        }

        var result = await App.RunActionAsync(
            action,
            sessionId: SessionId,
            workingRoot: _workingRoot,
            sessionLane: _lane,
            sessionModel: _model,
            arguments: arguments,
            bypassApproval: bypassApproval,
            confirmed: confirmed,
            isUserInitiated: true);

        if (_disposed) return;
        var run = App.ActionRunner.RecentRuns.FirstOrDefault(r => r.RunId == result.RunId);

        if (result.Succeeded
            && result.CrystalMode == CrystalMode.EvidencePreparation
            && result.Evidence is not null
            && run is not null
            && _runner is not null
            && CanDeliverTo(_runner)
            && !DestinationDeliveryBlocked
            && !_attachmentsBusy
            && _sideBySide?.IsRunning != true)
        {
            var handoffPrompt = AppState.BuildEvidenceHandoffPrompt(run);
            App.ActionRunner.MarkHandedOffToAgent(run.RunId, SessionId, dismiss: true);
            _sessionActionRun = null;
            StateHasChanged();
            await OnSendAsync(handoffPrompt);
            return;
        }

        if (run is null && !result.Succeeded)
        {
            AddNote("warn", $"Could not run Crystal '{action.Name}'.", result.Error ?? result.Summary);
        }
        _sessionActionRun = ShouldDisplayActionRunCard(run) ? run : null;
        StateHasChanged();
    }

    private async Task<bool> TryRunSlashActionAsync(string text)
    {
        if (!CodingActionSlashParser.TryMatch(text, _sessionActions, out var matched, out var args) || matched is null)
            return false;

        await InvokeSessionActionAsync(matched, args);
        return true;
    }

    private Task StopSessionActionAsync(string runId) => App.ActionRunner.StopAsync(runId);

    private async Task ApproveAndRunSessionActionAsync(CodingActionRunProgress run)
    {
        try
        {
            var pendingArgs = run.PendingArguments is { Count: > 0 }
                ? new Dictionary<string, string>(run.PendingArguments, StringComparer.OrdinalIgnoreCase)
                : null;

            if (run.NeedsConfirmation)
            {
                var confirmAction = await App.GetActionAsync(run.ActionId, run.Scope, run.RepositoryRoot);
                if (!_disposed && confirmAction is not null)
                    await InvokeSessionActionAsync(confirmAction, arguments: pendingArgs, confirmed: true);
                return;
            }

            if (string.IsNullOrEmpty(run.ApprovalSha256)
                || (run.Scope == CodingActionScope.Project && string.IsNullOrEmpty(run.RepositoryRoot)))
                return;
            await App.ApproveProjectActionAsync(run.RepositoryRoot ?? "", run.ActionId, run.ApprovalSha256);
            var action = await App.GetActionAsync(run.ActionId, run.Scope, run.RepositoryRoot);
            if (!_disposed && action is not null)
                await InvokeSessionActionAsync(action, arguments: pendingArgs);
        }
        catch (Exception ex)
        {
            if (!_disposed)
                AddNote("warn", "Could not approve Crystal.", ex.Message);
        }
    }

    private async Task SubmitSessionActionInputsAsync((CodingActionRunProgress Run, Dictionary<string, string> Arguments) submission)
    {
        try
        {
            var action = await App.GetActionAsync(submission.Run.ActionId, submission.Run.Scope, submission.Run.RepositoryRoot);
            if (!_disposed && action is not null)
                await InvokeSessionActionAsync(action, submission.Arguments);
        }
        catch (Exception ex)
        {
            if (!_disposed)
                AddNote("warn", "Could not run Crystal.", ex.Message);
        }
    }

    private async Task ContinueSessionWithEvidenceAsync(CodingActionRunProgress run)
    {
        var prompt = AppState.BuildEvidenceHandoffPrompt(run);
        if (_runner is null || !CanDeliverTo(_runner) || DestinationDeliveryBlocked || _attachmentsBusy || _sideBySide?.IsRunning == true)
            return;
        if (NextMessageContext is not null)
        {
            await OnSendAsync(prompt);
            return;
        }
        App.ActionRunner.MarkHandedOffToAgent(run.RunId, SessionId, dismiss: true);
        if (string.Equals(_sessionActionRun?.RunId, run.RunId, StringComparison.Ordinal))
            _sessionActionRun = null;
        StateHasChanged();
        await OnSendAsync(prompt);
    }

    private async Task FixSessionActionWithAgentAsync(CodingActionRunProgress run)
    {
        var prompt = AppState.BuildFailureHandoffPrompt(run);
        if (_runner is null || !CanDeliverTo(_runner) || DestinationDeliveryBlocked || _attachmentsBusy || _sideBySide?.IsRunning == true)
            return;
        if (NextMessageContext is not null)
        {
            await OnSendAsync(prompt);
            return;
        }

        // Clear the failed banner immediately so it cannot stay stuck or be double-clicked while the agent clarifies/repairs it.
        App.ActionRunner.MarkHandedOffToAgent(run.RunId, SessionId, dismiss: true);
        if (string.Equals(_sessionActionRun?.RunId, run.RunId, StringComparison.Ordinal))
            _sessionActionRun = null;
        StateHasChanged();
        await OnSendAsync(prompt);
    }

    private async Task RunFastActionAuthoringAsync(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            Nav.NavigateTo("/crystals");
            return;
        }
        AddNote("info", "Building Crystal…", prompt);
        StateHasChanged();
        try
        {
            var result = await App.AuthorActionAsync(prompt, sessionId: SessionId, sessionLane: _lane, sessionModel: _model);
            if (result.Success)
                AddNote("info", result.Message, $"Finished in {result.Elapsed.TotalSeconds:0.0}s. UI pins updated live.");
            else
                AddNote("warn", result.Message, result.Error);
        }
        catch (Exception ex)
        {
            AddNote("warn", "Could not build Crystal.", ex.Message);
        }
    }

    private async Task DistillSessionToCrystalAsync(string? userHint = null)
    {
        if (_runner is null || _distillBusy) return;
        var turns = new List<CodingCrystalDistillationTurn>();
        var toolCalls = new List<CodingCrystalDistillationToolCall>();

        foreach (var entry in _runner.Entries)
        {
            switch (entry)
            {
                case UserEntry u when !string.IsNullOrWhiteSpace(u.Text):
                    turns.Add(new CodingCrystalDistillationTurn("user", u.Text));
                    break;
                case AssistantEntry a when !string.IsNullOrWhiteSpace(a.Text):
                    turns.Add(new CodingCrystalDistillationTurn("assistant", a.Text));
                    break;
                case ToolCallEntry t:
                    toolCalls.Add(new CodingCrystalDistillationToolCall(
                        t.ToolName,
                        t.InputJson,
                        t.Result,
                        t.State == ToolCallState.Completed));
                    break;
            }
        }

        if (turns.Count == 0 && toolCalls.Count == 0 && string.IsNullOrWhiteSpace(userHint))
        {
            AddNote("warn", "Nothing in this chat yet to turn into a Crystal.");
            return;
        }

        _distillBusy = true;
        _distillError = null;
        AddNote("info", "Distilling this chat into a Crystal…", userHint);
        StateHasChanged();
        try
        {
            var result = await App.DistillChatToCrystalAsync(
                turns,
                toolCalls,
                userHint,
                sessionId: SessionId,
                sessionLane: _lane,
                sessionModel: _model,
                preferredScope: _session is not null && !App.Paths.IsChatWorkspace(_session.RepositoryRoot)
                    ? CodingActionScope.Project
                    : CodingActionScope.Global);
            if (_disposed) return;

            if (result.Success && result.Draft is not null)
            {
                _distillDraft = result.Draft;
                _distillError = null;
            }
            else
            {
                _distillDraft = null;
                AddNote("warn", result.Message, result.Error);
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
                AddNote("warn", "Could not distill chat into a Crystal.", ex.Message);
        }
        finally
        {
            if (!_disposed)
            {
                _distillBusy = false;
                StateHasChanged();
            }
        }
    }

    private async Task SaveDistilledCrystalAsync((CodingCrystalDistillationDraft Draft, string Name, string Id, CodingActionScope Scope) submission)
    {
        if (_distillBusy) return;
        _distillBusy = true;
        _distillError = null;
        try
        {
            var normalizedId = CodingActionIds.Normalize(submission.Id);
            if (normalizedId is null)
            {
                _distillError = $"Invalid Crystal id '{submission.Id}'. Use lowercase letters, digits, hyphens, or underscores.";
                return;
            }

            var updatedDef = submission.Draft.Definition with
            {
                Id = normalizedId,
                Name = string.IsNullOrWhiteSpace(submission.Name) ? submission.Draft.Definition.Name : submission.Name.Trim(),
                Scope = submission.Scope,
            };

            var saved = await App.SaveDistilledCrystalAsync(updatedDef, _session?.RepositoryRoot ?? App.RepositoryRoot);
            if (_disposed) return;
            _distillDraft = null;
            AddNote("info", $"Saved Crystal '{saved.Name}' (/{saved.Id}).", "UI pins and slash commands updated live.");
        }
        catch (Exception ex)
        {
            if (!_disposed)
                _distillError = ex.Message;
        }
        finally
        {
            if (!_disposed)
            {
                _distillBusy = false;
                StateHasChanged();
            }
        }
    }

    private void DiscardDistilledCrystal()
    {
        _distillDraft = null;
        _distillError = null;
    }

    private void DismissSessionActionRun()
    {
        if (_sessionActionRun is { } cur)
            App.ActionRunner.DismissRun(cur.RunId);
        _sessionActionRun = null;
    }

    private void TakePendingActionPrompt()
    {
        if (App.ConsumePendingOpenProjectCommands() && CanShowProjectCommands)
            _openProjectCommandsPending = true;

        var prompt = App.ConsumePendingActionPrompt();
        if (!string.IsNullOrWhiteSpace(prompt) && _runner is not null && CanDeliverTo(_runner))
        {
            _ = InvokeAsync(() => OnSendAsync(prompt));
        }
    }
}
