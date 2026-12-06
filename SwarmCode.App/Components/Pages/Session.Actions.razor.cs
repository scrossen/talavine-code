using SwarmCode.App.Services;
using SwarmCore.Coding.Actions;
using SwarmCore.Coding.Routing;

namespace SwarmCode.App.Components.Pages;

public partial class Session
{
    private IReadOnlyList<CodingActionResolved> _sessionActions = [];
    private CodingActionRunProgress? _sessionActionRun;
    private string? _dismissedActionRunId;
    private IDisposable? _sessionActionHostRegistration;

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

    private void OnActionRunProgressChanged(CodingActionRunProgress progress)
    {
        if (_disposed) return;
        if (progress.RunId == _dismissedActionRunId) return;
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
            _sessionActions = await Task.Run(() => App.ListActionsAsync(repositoryRoot));
        }
        catch (Exception ex)
        {
            _sessionActions = [];
            DesktopHost.LogToFile($"Could not load actions: {ex.Message}");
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
            list.Add(new SwarmCore.Chat.Components.SlashCommand(action.Id, $"{desc} (Action · 0 tokens)"));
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
        if (latest is not null && latest.RunId != _dismissedActionRunId)
            _sessionActionRun = latest;
        else if (_sessionActionRun is { } cur)
        {
            var updated = App.ActionRunner.RecentRuns.FirstOrDefault(r => r.RunId == cur.RunId);
            if (updated is not null && updated.RunId != _dismissedActionRunId)
                _sessionActionRun = updated;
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

        _dismissedActionRunId = null;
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
        _sessionActionRun = App.ActionRunner.RecentRuns.FirstOrDefault(r => r.RunId == result.RunId);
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

            if (string.IsNullOrEmpty(run.ApprovalSha256) || string.IsNullOrEmpty(run.RepositoryRoot)) return;
            await App.ApproveProjectActionAsync(run.RepositoryRoot, run.ActionId, run.ApprovalSha256);
            var action = await App.GetActionAsync(run.ActionId, run.Scope, run.RepositoryRoot);
            if (!_disposed && action is not null)
                await InvokeSessionActionAsync(action, arguments: pendingArgs, bypassApproval: true);
        }
        catch (Exception ex)
        {
            if (!_disposed)
                AddNote("warn", "Could not approve action.", ex.Message);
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
                AddNote("warn", "Could not run action.", ex.Message);
        }
    }

    private async Task FixSessionActionWithAgentAsync(CodingActionRunProgress run)
    {
        var prompt = AppState.BuildFailureHandoffPrompt(run);
        await OnSendAsync(prompt);
    }

    private async Task RunFastActionAuthoringAsync(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            Nav.NavigateTo("/actions");
            return;
        }
        AddNote("info", "Building action…", prompt);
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
            AddNote("warn", "Could not build action.", ex.Message);
        }
    }

    private void DismissSessionActionRun()
    {
        _dismissedActionRunId = _sessionActionRun?.RunId;
        _sessionActionRun = null;
    }

    private void TakePendingActionPrompt()
    {
        var prompt = App.ConsumePendingActionPrompt();
        if (!string.IsNullOrWhiteSpace(prompt) && _runner is not null && CanDeliverTo(_runner))
        {
            _ = InvokeAsync(() => OnSendAsync(prompt));
        }
    }
}
