using SwarmCore.Coding.Permissions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Chat;
using SwarmCore.Chat.Components;
using SwarmCore.Coding.Comparison;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Extensions;
using SwarmCore.Coding.Goals;
using SwarmCore.Agent.Runtime;

namespace SwarmCode.App.Components.Pages;

public partial class Session
{

    /// <summary>True while a turn runs but nothing is streaming or executing yet, so the page shows a working hint.</summary>
    private static bool ShowWorkingIndicator(IReadOnlyList<TranscriptEntry> entries)
        => entries.Count == 0 || entries[^1] is not (AssistantEntry { IsStreaming: true }
            or ToolCallEntry { State: ToolCallState.Running }
            or PermissionEntry { IsPending: true });

    internal static readonly IReadOnlyList<SlashCommand> BuiltInSlashCommands =
    [
        new("help", "List the available commands"),
        new(GreetingCommand.Name, GreetingCommand.Description),
        new("bug", "Record a Talavine Code defect without sending a model prompt: /bug <description>"),
        new("lane", "Switch lane: /lane <name>"),
        new("lanes", "List configured lanes"),
        new("auto", "Reassess model selection for the next message"),
        new("new", "Start a new session"),
        new("fork", "Start an independent conversation with this chat's saved history"),
        new("clear", "Clear the visible transcript"),
        new("plan", "Toggle plan first: investigate read-only and propose a plan"),
        new(CodingGoalCommand.Name, CodingGoalCommand.Description),
        new("compare", "Send one prompt to two or more models you pick; they review each other and a judge settles disagreements: /compare [prompt]"),
        new("versus", "Compare two models side by side with identical settings: /versus gemini-cli vs codex: <prompt>"),
        new(SideBySideComparisonParser.CrystalCommandName, "Compare full Markdown and crystal answers: /crystal-test docs/guide.md: your question"),
        new(SideBySideComparisonParser.ContextEngineCommandName, "Compare Context Engine ON vs. OFF on the same model and prompt"),
        new(SwarmCore.Coding.Procedures.CodingProcedureSlashParser.CommandName, "Save, replay (0 tokens), roll back, verify, or import/export learned procedures: /procedure [list | save <name> | run <slug> [k=v ...] | rollback <slug> <rev> | unlock <slug> | verify <slug> | export <slug> <path> | import <path>]"),
        new("review", "Same as /compare"),
        new("diff", "Open the Changes panel"),
        new("status", "Refresh git status"),
        new("undo", "Undo the file changes of the last turn that changed files"),
        new("rewind", "Same as /undo"),
        new("compact", "Compact the conversation context at the start of the next message"),
        new("cost", "Tokens and cost reported for this session, plus tracked API usage"),
        new("export", "Save this session's transcript as Markdown: /export [file]"),
        new("init", "Write or improve the repository's AGENTS.md"),
        new("agents", "Open the agents this session started"),
        new("crystals", "Open Crystals (portable crystal/0.1 workflows, commands, and scripts)"),
        new("crystal", "Fast-create, edit, or pin a Crystal in plain English: /crystal <request>"),
        new("crystallize", "Turn this chat into a reusable Crystal: /crystallize [optional hint]"),
        new("schedules", "Open scheduled runs"),
        new("self-improvement", "Open Talavine Code's own defect and feature backlog"),
        new("mcp", "Open the connected data (MCP servers) settings"),
        new("hooks", "Open the extensions (commands, skills, hooks) settings"),
        new("memory", "Open memory settings"),
        new("settings", "Open settings"),
        new("history", "Search every session across your repositories: /history <words>"),
        new("summary", "Summarize the work done in your sessions: /summary <period, e.g. past week>"),
        new("secret", "Save a key or password to the vault: /secret [--site <host>] <name> <value>"),
        new("secrets", "List stored secret names (never values)"),
        new("forget", "Delete a stored secret: /forget <name>"),
        new("import-passwords", "Import a browser or password-manager CSV export"),
    ];

    // Custom commands (.swarmcode/commands, .claude/commands, <data>/commands); built-in names always win.
    private IReadOnlyList<SwarmCore.Coding.Extensions.CustomCommand> _customCommands = [];
    private IReadOnlyList<SlashCommand> _slashCommands = BuiltInSlashCommands;
    private IReadOnlyList<SlashCommand> SlashCommands => _slashCommands;

    private async Task LoadCustomCommandsAsync(string? repositoryRoot)
    {
        var dataRoot = App.Paths.RootDirectory;
        var names = BuiltInSlashCommands.Select(c => c.Name).ToArray();
        try
        {
            _customCommands = await Task.Run(() => SwarmCore.Coding.Extensions.CustomCommandCatalog.Discover(repositoryRoot, dataRoot, names));
        }
        catch (Exception ex)
        {
            _customCommands = [];
            DesktopHost.LogToFile($"Could not read custom commands: {ex.Message}");
        }
        RebuildSlashCommandList();
    }

    /// <summary>The message a custom <c>/name args</c> expands to, or null when the text names no custom command.</summary>
    private string? ExpandCustomCommand(string text)
    {
        if (!SwarmCore.Coding.Extensions.CustomCommandCatalog.TryParseInvocation(text, out var name, out var arguments)) return null;
        return SwarmCore.Coding.Extensions.CustomCommandCatalog.Find(_customCommands, name) is { } command
            ? SwarmCore.Coding.Extensions.CustomCommandExpander.Expand(command, arguments)
            : null;
    }

    private sealed record Note(string Kind, string Text, string? Details)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
    }

    private readonly List<Note> _notes = [];
    private readonly HashSet<string> _expanded = [];
    private readonly object _renderGate = new();
    private readonly Dictionary<string, bool> _destinationDeliveryBlocks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _activeComparisons = new(StringComparer.Ordinal);
    private readonly HashSet<string> _routePreferenceSaves = new(StringComparer.Ordinal);
    private readonly HashSet<string> _routeSwitchSubmissions = new(StringComparer.Ordinal);
    private (ConversationRunner Runner, RouteSwitchReceipt Receipt)? _routeSwitchFeedback;

    private ConversationRunner? _runner;
    private WorkspaceSessionInfo? _session;
    private string? _parentTitle;
    private string? _attachedSessionId;
    private string? _attachedRoot;
    private Guid? _attachedRuntimeScope;
    private int _composerGeneration;
    private long _draftRevision;
    private string _lane = "";
    private string _draft = "";
    private IReadOnlyList<SwarmCore.Coding.Files.CodingAttachment> _attachments = [];
    private bool _attachmentsBusy;
    private string _model = "", _sendMode = "queue";
    private IReadOnlyList<string> _models = [];
    private readonly Dictionary<string, SwarmCore.Abstractions.LlmRouting.LlmModelCatalog> _laneCatalogs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _laneCatalogErrors = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, IReadOnlyList<string>> _catalogEfforts = new Dictionary<string, IReadOnlyList<string>>();
    private bool _modelsLoading, _showArtifacts;
    private string? _modelError, _artifactPath;
    private string? _workingRoot;
    private WorkspaceChangesSource? _changesSource;
    private Func<CancellationToken, Task>? _validateWorkingRoot;
    private int _modelGeneration;
    private string? _openError;
    private TaskObservation? _observation;
    private string? _observationReason;
    private string? _attachFailure;
    private bool _loading = true;
    private bool _attaching;
    private bool _appChangedDuringAttach;
    private bool _showChanges;
    private bool _forceScroll;
    private bool _disposed;
    private int _changeCount;
    private int _refreshToken;
    private int _changesReviewRefresh, _reviewBudgetRefresh;
    private int _renderScheduled;
    private long _lastRender;
    private int _attachGeneration;

    private ChatScrollRegion? _scroll;
    private ChatComposer? _composer;
    private Components.Shared.ComposerModelPicker? _runtimeModelPicker;
    private Components.Chat.TaskPreviewPanel? _previewPanel;
    private Components.Chat.BackgroundShellStrip? _commandStrip;
    private string? _localRuntimeStatus;
    private bool _railHidden;
    private bool _focusComposerPending;
    private Task OpenRuntimeModelChoicesAsync() => _runtimeModelPicker?.OpenAsync() ?? Task.CompletedTask;
    private Components.Chat.AttachmentIntake? _attachmentIntake;

    private bool CanShowPreview => DisplayedTaskSession is { } s && !App.Paths.IsChatWorkspace(s.RepositoryRoot)
        && _workingRoot is not null && TaskPreviewService is not null;
    private bool CanShowCommands => DisplayedTaskSession is not null && _runner?.CommandControl is not null;
    private bool CanShowProjectCommands => DisplayedTaskSession is not null && _runner?.CommandControl is SwarmCore.Coding.Commands.ITaskProjectCommandControl;
    private bool CanShowTerminal => DisplayedTaskSession is not null && _runner?.CommandControl is SwarmCore.Coding.Tools.BackgroundShell.ITaskTerminalControl
        && SwarmCore.Abstractions.Processes.WindowsPseudoConsole.IsSupported;
    private bool HasPostWorkChanges => _runner is { IsRunning: false } runner
        && (_changeCount > 0 || runner.LiveFiles.Count > 0 || runner.Entries.Any(entry => entry is TurnChangesEntry { Undone: false }));
    private bool ShowWorkspaceRail => !_showArtifacts && !_showChanges && !_railHidden;
    private bool MemoryGloballyOff => !App.Preferences.Current.PersonalMemoryEnabled || !App.MemoryOptions.Enabled;

    private void ToggleWorkspaceRail()
    {
        if (_showArtifacts || _showChanges)
        {
            _showArtifacts = false;
            _showChanges = false;
            _railHidden = false;
        }
        else
        {
            _railHidden = !_railHidden;
        }
    }

    private void HideWorkspaceRail() => _railHidden = true;

    private async Task TogglePreviewFromHostAsync()
    {
        if (_previewPanel is not null) await _previewPanel.ToggleOpenAsync();
    }

    private void OnPreviewOpenChanged(bool _) { }
    private void ToggleProjectCommandsFromHost() => _commandStrip?.ToggleProjectCommandsFromHost();
    private void OpenProjectCommandsFromHost() => _commandStrip?.OpenProjectCommandsFromHost();
    private void ToggleCommandsFromHost() => _commandStrip?.ToggleCommandFromHost();
    private void ToggleTerminalFromHost() => _commandStrip?.ToggleTerminalFromHost();
    private void OnCommandStripStateChanged() { }

    private void OnAttachmentsBusyChanged(bool busy)
    {
        var finished = _attachmentsBusy && !busy;
        _attachmentsBusy = busy;
        if (finished) _focusComposerPending = true;
    }

    private static string ShortFileName(string path)
    {
        var normalized = path.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        return slash >= 0 && slash < normalized.Length - 1 ? normalized[(slash + 1)..] : normalized;
    }

    [Parameter] public string SessionId { get; set; } = "";

    private bool DestinationDeliveryBlocked => _destinationDeliveryBlocks.ContainsKey(SessionId);
    private bool ComparisonInProgress => _activeComparisons.Contains(SessionId) || _sideBySide?.IsRunning == true;
    private WorkspaceSessionInfo? DisplayedTaskSession => _runner?.ConversationId == SessionId && _session?.Id == SessionId
        ? _session : null;

    private Action<bool>? BeginDestinationSave(string sessionId)
    {
        if (_disposed || DisplayedTaskSession?.Id != sessionId || _runner is not { IsRunning: false }
            || ComparisonInProgress
            || !_destinationDeliveryBlocks.TryAdd(sessionId, true)) return null;
        StateHasChanged();
        return confirmed =>
        {
            if (confirmed) _destinationDeliveryBlocks.Remove(sessionId);
            else _destinationDeliveryBlocks[sessionId] = false;
            if (!_disposed && SessionId == sessionId) StateHasChanged();
        };
    }

    private bool CanDeliverTo(ConversationRunner? runner) => !_disposed && !DestinationDeliveryBlocked && !_routePreferenceSaves.Contains(SessionId)
        && runner is not null && ReferenceEquals(runner, _runner) && runner.ConversationId == SessionId;

    private bool CanUseRoutePicker(ConversationRunner runner, int generation)
        => generation == _attachGeneration && CanDeliverTo(runner);

    private async Task ChangeStartingRouteAsync(ConversationRunner runner, int generation, Func<Task> change)
    {
        if (!CanUseRoutePicker(runner, generation) || !_routePreferenceSaves.Add(runner.ConversationId)) return;
        try { await change(); }
        finally { _routePreferenceSaves.Remove(runner.ConversationId); }
    }

    private IReadOnlyList<RouteSwitchReceipt> ReadRouteSwitches(ConversationRunner runner)
    {
        var receipts = runner.RouteSwitches;
        return _routeSwitchFeedback is { } feedback && ReferenceEquals(feedback.Runner, runner)
            && feedback.Receipt.TurnId == runner.LastRouteSwitchTurnId
            && !receipts.Any(receipt => receipt.RequestId == feedback.Receipt.RequestId)
            ? [.. receipts, feedback.Receipt] : receipts;
    }

    private bool CanRequestRouteSwitch(ConversationRunner runner, int generation, string turnId, CodingLane lane, string model)
        => CanUseRoutePicker(runner, generation) && runner.ActiveRouteSwitchTurnId == turnId
        && !_routePreferenceSaves.Contains(runner.ConversationId) && !_modelsLoading && !_favoriteBusy
        && lane.Name == _lane && !string.IsNullOrWhiteSpace(model) && model == _model
        && !_routeSwitchSubmissions.Contains(turnId)
        && !runner.RouteSwitches.Any(receipt => receipt.TurnId == turnId && receipt.LaneName == lane.Name
            && receipt.Provider == lane.Provider && receipt.Model == model && receipt.Status is RouteSwitchStatus.Queued or RouteSwitchStatus.Applying);

    private async Task SwitchCurrentRouteAsync(ConversationRunner runner, int generation, string turnId, CodingLane lane, string model)
    {
        if (!CanRequestRouteSwitch(runner, generation, turnId, lane, model)) return;
        _routeSwitchSubmissions.Add(turnId);
        _routeSwitchFeedback = null;
        var requestId = Guid.NewGuid().ToString("N");
        RouteSwitchReceipt receipt;
        try { receipt = await Task.Run(() => runner.RequestRouteSwitchAsync(turnId, requestId, lane.Name, lane.Provider, model)); }
        catch (Exception)
        {
            receipt = new(turnId, requestId, lane.Name, lane.Provider, model, RouteSwitchStatus.Held, "The switch could not be saved.");
        }
        finally { _routeSwitchSubmissions.Remove(turnId); }

        RecordTransientRouteSwitchFeedback(runner, generation, receipt);
    }

    private void RecordTransientRouteSwitchFeedback(ConversationRunner runner, int generation, RouteSwitchReceipt receipt)
    {
        if (!CanUseRoutePicker(runner, generation) || runner.LastRouteSwitchTurnId != receipt.TurnId) return;
        if (!runner.RouteSwitches.Any(saved => saved.RequestId == receipt.RequestId))
            _routeSwitchFeedback = (runner, receipt);
    }

    private IReadOnlyList<CodingLane> Lanes => App.Workspace?.Lanes ?? [];

    private IEnumerable<string> ModelChoices => _models.Prepend(_model).Where(m => m.Length > 0).Distinct(StringComparer.Ordinal);
    private IReadOnlyList<SwarmCore.Abstractions.LlmRouting.LlmCatalogModel> _modelDetails = [];

    protected override void OnInitialized()
    {
        App.Changed += OnAppChanged;
        App.ComposerDrafts.Store.Changed += OnComposerDraftChanged;
        AttachActionsSubscription();
        AttachIde();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (!string.Equals(_attachedSessionId, SessionId, StringComparison.Ordinal))
            await AttachAsync();
    }

    // ---- runner attachment -------------------------------------------------

    private async Task AttachAsync(bool preserveComposer = false)
    {
        var generation = ++_attachGeneration;
        var sessionId = SessionId;
        var attachedRunner = false;
        _attaching = true;
        // Keep the existing composer mounted while only the runtime is replaced.
        _loading = !preserveComposer;
        try
        {
            Detach(preserveComposer);
            if (_attachedSessionId != sessionId)
            {
                CloseSideBySide();
                _sideBySideResults = null;
                _showChanges = false;
                _showArtifacts = false;
                _artifactPath = null;
                _editorTargets.Clear();
                _undoPrompt = null;
            }
            _attachedSessionId = sessionId;
            _notes.Clear();
            _routeSwitchFeedback = null;
            _localRuntimeStatus = null;
            _expanded.Clear();
            _openError = null;
            _observation = null;
            _observationReason = null;
            _attachFailure = null;
            _changeCount = 0;

            var session = await App.Sessions.ObserveAsync(sessionId);
            var parentTitle = session?.ParentSessionId is { } parentId ? (await App.Sessions.ObserveAsync(parentId))?.Title : null;
            if (generation != _attachGeneration) return;
            _session = session;
            if (session is not null && _destinationDeliveryBlocks.TryGetValue(sessionId, out var saving) && !saving)
                _destinationDeliveryBlocks.Remove(sessionId);
            _parentTitle = parentTitle;
            if (_session is not null && App.Paths.IsChatWorkspace(_session.RepositoryRoot) && !App.HasProject && App.Workspace is null)
                await App.OpenWorkspaceAsync(_session.RepositoryRoot);
            if (generation != _attachGeneration) return;
            var workspace = App.Workspace;
            _attachedRoot = workspace?.RepositoryRoot;
            _attachedRuntimeScope = workspace?.RuntimeReloadScope;

            // An editor or scheduled run can own the selected session in a different repository.
            var externalOwner = App.EditorOwners.Find(sessionId) ?? App.ScheduledRuns.TryGetRunner(sessionId);
            if (externalOwner is not null || (workspace is not null && _session is not null && SameRepository(_session.RepositoryRoot, workspace.RepositoryRoot)))
            {
                var runner = externalOwner ?? await App.GetRunnerAsync(sessionId);
                // Opening the runner can recover a legacy conversation's model from its saved job.
                session = await App.Sessions.GetAsync(sessionId);
                if (generation != _attachGeneration) return;
                _session = session;
                if (runner is not null && session is not null)
                {
                    var (workingWorkspace, changesReader) = await Task.Run(() => runner.ResolveWorkspaceFilesAsync());
                    if (generation != _attachGeneration || _disposed) return;
                    _workingRoot = workingWorkspace?.FullRoot;
                    _validateWorkingRoot = workingWorkspace?.TaskWorktree is { } boundWorktree
                        ? ct => runner.ValidateTaskWorkspaceAsync(boundWorktree, ct) : null;
                    _changesSource = new WorkspaceChangesSource(changesReader, _workingRoot, _validateWorkingRoot);
                    _runner = runner;
                    attachedRunner = true;
                    if (!preserveComposer || _draftEditor is null) BindComposerDraft();
                    if (workspace is not null) AttachCards(workspace);
                    runner.Changed += OnRunnerChanged;
                    runner.TurnFinished += OnTurnFinished;
                    _lane = ResolveLane(_session.LaneName);
                    RegisterSessionBuiltInActionHost();
                    await LoadCustomCommandsAsync(_session.RepositoryRoot);
                    await LoadSessionActionsAsync(_session.RepositoryRoot);
                    await RefreshProceduresAndCandidateAsync();
                    SyncSessionActionRun();
                    await LoadModelsAsync();
                    _forceScroll = true;
                    TakeIdeSelection(); // a selection the VS Code extension routed here before the page attached
                    TakePendingActionPrompt();
                }
            }
        }
        catch (Exception ex) when (ex is TaskOwnedElsewhereException or TaskRecoveryRequiredException)
        {
            try
            {
                var view = await Task.Run(() => TaskObservation.Read(App.Paths, sessionId));
                if (generation == _attachGeneration && !_disposed)
                {
                    _observation = view;
                    _observationReason = ex.Message;
                }
            }
            catch (Exception readFailure) when (readFailure is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
            { if (generation == _attachGeneration && !_disposed) _attachFailure = "The saved task could not be read."; }
        }
        catch (Exception ex)
        {
            if (generation == _attachGeneration && !_disposed)
                _attachFailure = ex.Message;
        }
        finally
        {
            if (generation == _attachGeneration)
            {
                if (!attachedRunner) _runner = null;
                _loading = false;
                _attaching = false;
                if (_appChangedDuringAttach)
                {
                    _appChangedDuringAttach = false;
                    OnAppChanged();
                }
            }
        }
    }

    private void Detach(bool preserveComposer = false)
    {
        ++_modelGeneration;
        if (!preserveComposer)
        {
            _draftEditor?.Dispose();
            _draftEditor = null;
            ++_composerGeneration;
            _draft = "";
            _attachments = [];
            _attachmentsBusy = false;
            ResetProceduresState();
        }
        if (_runner is { } runner)
        {
            runner.Changed -= OnRunnerChanged;
            runner.TurnFinished -= OnTurnFinished;
        }
        DetachCards();
        _changesSource = null;
        _workingRoot = null;
        _validateWorkingRoot = null;
        if (!preserveComposer) _runner = null;
    }

    private static bool SameRepository(string a, string b)
        => string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private string ResolveLane(string? preferred)
    {
        var lanes = Lanes;
        foreach (var candidate in new[] { preferred, App.Preferences.Current.DefaultLane, App.Workspace?.LaneOptions.DefaultLane })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && lanes.FirstOrDefault(l => string.Equals(l.Name, candidate, StringComparison.OrdinalIgnoreCase)) is { } match)
                return match.Name;
        }
        return lanes.FirstOrDefault()?.Name ?? "";
    }

    private async Task OpenSessionRepositoryAsync()
    {
        if (_session is null) return;
        _openError = null;
        _loading = true;
        StateHasChanged();
        var ok = await App.OpenWorkspaceAsync(_session.RepositoryRoot);
        if (!ok) _openError = App.LastError ?? "Could not open the repository.";
        _attachedSessionId = null;
        await AttachAsync();
    }

    // ---- change notifications / throttled rendering ------------------------

    private void OnAppChanged()
    {
        if (_disposed) return;
        _ = InvokeAsync(async () =>
        {
            if (_disposed) return;
            if (_attaching)
            {
                // A scheduled runner can appear or disappear while the selected runner resolves its folder.
                _appChangedDuringAttach = true;
                return;
            }
            if (_openingProject || App.IsOpeningWorkspace) { RequestRender(); return; }
            var root = App.Workspace?.RepositoryRoot;
            // Stale when the open repository changed, the session's runner was swapped, or a background run's runner
            // appeared for a session this page could not attach yet (its workspace was still being created).
            var stale = !string.Equals(root, _attachedRoot, StringComparison.OrdinalIgnoreCase)
                || (_runner is not null && !ReferenceEquals(App.TryGetRunner(SessionId), _runner))
                || (_runner is null && (App.EditorOwners.Find(SessionId) is not null || App.ScheduledRuns.TryGetRunner(SessionId) is not null));
            if (stale && _attachedSessionId == SessionId)
            {
                var preserveComposer = App.Workspace is { } workspace
                    && workspace.RuntimeReloadScope == _attachedRuntimeScope;
                await AttachAsync(preserveComposer);
                StateHasChanged();
                return;
            }
            RequestRender();
        });
    }

    private void OnRunnerChanged() => RequestRender();

    /// <summary>Coalesces re-renders to at most one per 100 ms; always trailing so the last update lands.</summary>
    private void RequestRender()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _renderScheduled, 1) == 1) return;
        var wait = (int)Math.Max(0, 100 - (Environment.TickCount64 - Interlocked.Read(ref _lastRender)));
        _ = Task.Run(async () =>
        {
            if (wait > 0) await Task.Delay(wait);
            Interlocked.Exchange(ref _renderScheduled, 0);
            Interlocked.Exchange(ref _lastRender, Environment.TickCount64);
            if (_disposed) return;
            try
            {
                await InvokeAsync(async () =>
                {
                    if (_disposed) return;
                    try { await RefreshSessionRecordAsync(SessionId); } catch { }
                    StateHasChanged();
                });
            }
            catch (ObjectDisposedException) { }
        });
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_runner is null || _scroll is null) return;
        if (_runner.IsRunning || _forceScroll)
        {
            var force = _forceScroll;
            _forceScroll = false;
            try { await _scroll.ScrollToBottomAsync(force); } catch { }
        }
        if (_focusComposerPending && !_attachmentsBusy && !DestinationDeliveryBlocked && _composer is not null)
        {
            _focusComposerPending = false;
            await FocusComposerAsync();
        }
        if (_openProjectCommandsPending && _commandStrip is not null)
        {
            _openProjectCommandsPending = false;
            _commandStrip.OpenProjectCommandsFromHost();
        }
    }

    private void OnTurnFinished(TurnResult result)
    {
        if (_disposed) return;
        _ = InvokeAsync(async () =>
        {
            if (_disposed || _runner?.ConversationId != SessionId) return;
            if (result.WorkspaceChanged) _refreshToken++;
            App.ActionRunner.ResolveAgentHandoffsForSession(SessionId);
            if (_sessionActionRun is { Dismissed: true } or { HandedOffToAgent: true })
                _sessionActionRun = null;
            if (!await RefreshSessionRecordAsync(SessionId)) return;
            _lane = ResolveLane(_session?.LaneName);
            await LoadSessionActionsAsync(_session?.RepositoryRoot ?? App.RepositoryRoot);
            await RefreshProceduresAndCandidateAsync();
            App.NotifyActionsMayHaveChangedOnDisk();
            await LoadModelsAsync();
            StateHasChanged();
        });
    }

    private async Task<bool> RefreshSessionRecordAsync(string sessionId)
    {
        var generation = _attachGeneration;
        var session = await Task.Run(() => App.Sessions.GetAsync(sessionId));
        if (_disposed || SessionId != sessionId || generation != _attachGeneration) return false;
        if (session is null) return false;
        if (_session is { } shown && shown.Id == sessionId && (session.DestinationRevision < shown.DestinationRevision
            || (session.Selection?.Revision ?? 0) < (shown.Selection?.Revision ?? 0))) return false;
        var externalChoice = session.LastStartingCommand is { } operation && _session?.LastStartingCommand != operation;
        _session = session;
        if (externalChoice)
        {
            _lane = ResolveLane(session.Selection?.Route ?? session.LaneName);
            _model = session.Selection?.Model ?? Lanes.FirstOrDefault(l => l.Name == _lane)?.Model ?? "";
            _models = [_model];
            ++_modelGeneration; _modelsLoading = false;
        }
        return true;
    }

    // ---- sending -----------------------------------------------------------

    private Task OnDraftChanged(string value)
    {
        if (_disposed || (_draftEditor is not null && _draftEditor.Read() is null)) return Task.CompletedTask;
        SetComposerText(value);
        if (GoalDraft.Pending is not null) GoalDraft.SourceText = value;
        return Task.CompletedTask;
    }

    private async Task OnSendAsync(string raw)
    {
        var runner = _runner;
        var text = (raw ?? "").Trim();
        if (DestinationDeliveryBlocked || _attachmentsBusy || (text.Length == 0 && _attachments.Count == 0)) return;
        if (NextMessageContext is { } choice)
        {
            if (_draft.Length == 0 && raw == choice.Text.Trim()) SetComposerText(choice.Text, userEdit: false);
            AddNote("warn", "Open Context and review the source choices before sending.");
            return;
        }
        var attachments = _attachments.ToArray();
        var composerGeneration = _composerGeneration;
        var draftRevision = _draftRevision;
        using var draftSend = _draftEditor?.CaptureSend(raw ?? text, attachments);

        // /bug is explicit local intake, not a coding turn. It therefore works before a session runner is available.
        if (UserBugIntake.IsCommand(text))
        {
            if (attachments.Length > 0)
            {
                draftSend?.Complete(false);
                AddNote("warn", "Remove attachments before filing a bug report. Your draft was kept.");
                return;
            }

            var draftAtAdmission = _draft;
            var result = await App.UserBugIntake.SubmitAsync(App.SelfImprovementReporter, text, SessionId);
            if (result.Outcome == UserBugIntakeOutcome.Saved)
            {
                // A user may have started a newer draft while the durable save was in flight.
                // Keep that newer text, but always acknowledge the report that was successfully saved.
                draftSend?.Complete(true);
                if (_disposed || composerGeneration != _composerGeneration) return;
                if (draftSend is not null) ReadComposerDraft();
                else if (draftRevision == _draftRevision && UserBugIntake.ShouldClearDraft(draftAtAdmission, _draft)) SetComposerText("");

                AddNote("info", "Bug report saved: " + result.Item!.Id,
                    "Current stage: " + result.Item.Stage + ". It was saved locally without starting a model turn.");
            }
            else if (result.Outcome != UserBugIntakeOutcome.NotHandled)
            {
                draftSend?.Complete(false);
                if (_disposed || composerGeneration != _composerGeneration) return;
                AddNote("warn", result.Message ?? "Bug report was not saved. Your draft was kept.");
            }
            return;
        }

        if (runner is null || !CanDeliverTo(runner) || _sideBySide?.IsRunning == true) { draftSend?.Complete(false); return; }
        CloseSideBySide();
        if (text.Length == 0) text = "Inspect the attached files.";
        var leadingFile = false;
        if (!text.StartsWith('/') && await TrySendGoalMessageAsync(text, attachments, draftSend, async () =>
            leadingFile = HasContextCheckout && await IsLeadingFileMentionAsync(runner, text))) return;
        if (!CanDeliverTo(runner) || composerGeneration != _composerGeneration || leadingFile && !HasContextCheckout)
        { draftSend?.Complete(false); return; }
        if (draftSend is not null) { draftSend.TryClearText(); ReadComposerDraft(); }
        else if (draftRevision == _draftRevision) SetComposerText("", userEdit: false);

        if (text.StartsWith('/') && attachments.Length == 0 && await TryRunSlashActionAsync(text))
        {
            draftSend?.Complete(true, retireFiles: false);
            return;
        }
        if (text.StartsWith('/') && ExpandCustomCommand(text) is { Length: > 0 } expanded) text = expanded;
        // Vault commands always run here, attachments or not: sent as prose, "/secret name value" would carry the
        // typed credential to the lane, the journal and the transcript.
        else if (text.StartsWith('/') && (attachments.Length == 0 || CodingGoalCommand.IsInvocation(text) || IsVaultCommand(text))
            && await TryRunCommandAsync(text, attachments, draftSend))
        {
            draftSend?.Complete(true, retireFiles: false); // local commands do not consume attached files
            if (attachments.Length > 0 && IsVaultCommand(text)) AddNote("info", "The attached files were not sent with the command; they stay attached for your next message.");
            return;
        }

        var lane = string.IsNullOrEmpty(_lane) ? null : _lane;
        if (!leadingFile && !text.StartsWith('@') && !runner.IsRunning
            && SwarmCore.Coding.Comparison.SideBySideComparisonParser.TryParseNaturalLanguage(text, Lanes, _lane, _model, out var sbsRequest, out var sbsError))
        {
            draftSend?.Complete(true, retireFiles: false);
            if (sbsError is not null)
            {
                AddNote("warn", sbsError);
                StateHasChanged();
                return;
            }
            StartSideBySide(sbsRequest!);
            return;
        }
        string? crystalEvidence = null;
        if (!leadingFile && !text.StartsWith('@') && !runner.IsRunning && attachments.Length == 0 && !runner.PlanMode)
        {
            var crystal = await TryRunExplicitCrystalCommandAsync(text);
            if (crystal.Handled)
            {
                draftSend?.Complete(true, retireFiles: false);
                return;
            }
            crystalEvidence = crystal.Evidence;
        }
        if (!leadingFile && text.StartsWith('@'))
        {
            var split = text.IndexOfAny([' ', '\t', '\n']);
            if (split > 1)
            {
                var name = text[1..split];
                var rest = text[(split + 1)..].Trim();
                var match = Lanes.FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));
                if (match is not null && rest.Length > 0)
                {
                    lane = match.Name;
                    if (!await SaveStartingChoiceAsync(SessionId, match.Name, match.Model)) return;
                    text = rest;
                }
                else if (match is null)
                {
                    AddNote("warn", $"No lane named '{name}'. Use /lanes to list them.");
                    return;
                }
            }
        }

        if (!CanDeliverTo(runner))
        {
            CompleteComposerSend(false, raw ?? text, attachments, composerGeneration, draftRevision, draftSend);
            return;
        }
        if (runner.IsRunning)
        {
            var prefs = App.Preferences.Current;
            var model = string.Equals(lane, _lane, StringComparison.OrdinalIgnoreCase) ? _model : Lanes.FirstOrDefault(l => l.Name == lane)?.Model;
            var accepted = _sendMode == "steer"
                ? await runner.SteerAsync(text, lane, prefs.Mode, prefs.HandOffOnRefusal, model, attachments)
                : await runner.EnqueueAsync(text, lane, prefs.Mode, prefs.HandOffOnRefusal, model, attachments);
            CompleteComposerSend(accepted, raw ?? text, attachments, composerGeneration, draftRevision, draftSend);
            return;
        }
        await StartTurnAsync(runner, text, lane, attachments, composerGeneration, draftRevision, raw ?? text, draftSend, crystalEvidence);
    }

    private async Task TogglePlanMode()
    {
        if (_runner is not { } runner) return;
        try { await runner.SetPlanModeAsync(!runner.PlanMode); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        { if (ReferenceEquals(_runner, runner)) AddNote("warn", "The plan setting could not be saved. Refresh the task and try again."); }
    }

    private async Task ApprovePlanAsync(string? proposalId)
    {
        if (proposalId is null || _runner is not { } runner || !CanDeliverTo(runner)) return;
        var prefs = App.Preferences.Current;
        var lane = string.IsNullOrEmpty(_lane) ? null : _lane;
        if (!await runner.ApprovePlanAsync(lane, prefs.Mode, prefs.HandOffOnRefusal, _model.Length > 0 ? _model : null, proposalId))
            AddNote("warn", "The plan changed or the task is busy. Review the current proposal before approving.");
        _forceScroll = true;
    }

    private async Task StartTurnAsync(string text, string? lane, IReadOnlyList<SwarmCore.Coding.Files.CodingAttachment> attachments)
    {
        using var draftSend = _draftEditor?.CaptureSend(text, attachments);
        await StartTurnAsync(_runner, text, lane, attachments, _composerGeneration, _draftRevision, text, draftSend);
    }

    private async Task StartTurnAsync(ConversationRunner? runner, string text, string? lane,
        IReadOnlyList<SwarmCore.Coding.Files.CodingAttachment> attachments, int composerGeneration, long draftRevision, string restoreText, SwarmCore.Coding.Files.SessionComposerDraftStore.Send? draftSend = null, string? crystalEvidence = null)
    {
        if (runner is null || !CanDeliverTo(runner)) return;
        var prefs = App.Preferences.Current;
        var model = string.Equals(lane, _lane, StringComparison.OrdinalIgnoreCase) ? _model : Lanes.FirstOrDefault(l => l.Name == lane)?.Model;
        if (!runner.TrySend(text, lane, prefs.Mode, prefs.HandOffOnRefusal, model, attachments: attachments, crystalEvidence: crystalEvidence))
        {
            var accepted = await runner.EnqueueAsync(text, lane, prefs.Mode, prefs.HandOffOnRefusal, model, attachments);
            CompleteComposerSend(accepted, restoreText, attachments, composerGeneration, draftRevision, draftSend);
            return;
        }
        CompleteComposerSend(true, restoreText, attachments, composerGeneration, draftRevision, draftSend);
        if (_disposed || composerGeneration != _composerGeneration) return;
        _notes.Clear();
        _forceScroll = true;
        StateHasChanged();
    }

    private void CompleteComposerSend(bool accepted, string restoreText,
        IReadOnlyList<SwarmCore.Coding.Files.CodingAttachment> submitted, int generation, long draftRevision, SwarmCore.Coding.Files.SessionComposerDraftStore.Send? draftSend = null)
    {
        draftSend?.Complete(accepted);
        // Runtime-only rebinds keep this generation. Navigation/disposal invalidate an
        // in-flight completion, so it cannot restore old text into another conversation.
        if (_disposed || generation != _composerGeneration) return;
        if (draftSend is not null)
        {
            ReadComposerDraft();
            if (!accepted) AddNote("warn", "The message was not submitted. Your composer was kept; try again after the current turn settles.");
            return;
        }
        if (accepted)
        {
            var ids = submitted.Select(file => file.Id).ToHashSet(StringComparer.Ordinal);
            SetComposerFiles(_attachments.Where(file => !ids.Contains(file.Id)).ToArray());
        }
        else
        {
            if (_draftRevision == draftRevision && _draft.Length == 0) SetComposerText(restoreText);
            AddNote("warn", "The message was not submitted. Your composer was kept; try again after the current turn settles.");
        }
    }

    private async Task RemoveQueued(string id)
    {
        if (_runner is not null && !await _runner.RemoveQueuedAsync(id)) AddNote("warn", "This prompt is no longer queued. It may have started already.");
    }
    private async Task<bool> EditQueuedAsync(string id, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) { AddNote("warn", "Enter a prompt before saving the edit."); return false; }
        var saved = _runner is not null && await _runner.UpdateQueuedAsync(id, text);
        if (!saved) AddNote("warn", "The queued prompt could not be changed. It may already have started; your edit remains visible.");
        return saved;
    }
    private async Task SteerQueuedAsync(string id)
    {
        if (_runner is { } runner && CanDeliverTo(runner) && !await runner.SteerQueuedAsync(id)) AddNote("warn", "The current turn ended or a correction is already pending. The prompt remains queued.");
    }

    private Task ResumeQueueAsync() => _runner is { } runner && CanDeliverTo(runner) ? runner.ResumeQueueAsync() : Task.CompletedTask;

    private void ContinueInterruptedWork()
    {
        if (_runner is not { } runner || !CanDeliverTo(runner)) return;
        var prefs = App.Preferences.Current;
        runner.ContinueInterruptedWork(string.IsNullOrEmpty(_lane) ? null : _lane, prefs.Mode, prefs.HandOffOnRefusal, _model);
    }

    /// <summary>The composer chip: Auto, then Ask risky, then Ask, then Auto again. Applies to the next message (and its agents).</summary>
    private void CyclePermissionMode()
    {
        var next = App.Preferences.Current.Mode switch
        {
            CodingPermissionMode.Auto => CodingPermissionMode.AskRisky,
            CodingPermissionMode.AskRisky => CodingPermissionMode.Ask,
            _ => CodingPermissionMode.Auto,
        };
        App.Preferences.Update(p => p.SetMode(next));
    }
    private Task StopAsync()
    {
        _runner?.Cancel();
        return Task.CompletedTask;
    }

    private void OnPageKeyDown(KeyboardEventArgs e)
    {
        if (e.Key == "Escape" && _runner is { IsRunning: true }) _runner.Cancel();
    }

    private async Task UseExampleAsync(string text)
    {
        SetComposerText(text);
        if (_composer is not null)
        {
            try { await _composer.FocusAsync(); } catch { }
        }
    }

    // ---- slash commands ----------------------------------------------------

    private static readonly HashSet<string> VaultCommands = new(StringComparer.OrdinalIgnoreCase) { "secret", "secrets", "forget", "import-passwords" };

    private static bool IsVaultCommand(string text)
    {
        var space = text.IndexOfAny([' ', '\t', '\n']);
        return VaultCommands.Contains(space < 0 ? text[1..] : text[1..space]);
    }

    private async Task<bool> TryRunCommandAsync(string text, IReadOnlyList<SwarmCore.Coding.Files.CodingAttachment> attachments, SwarmCore.Coding.Files.SessionComposerDraftStore.Send? draftSend)
    {
        var space = text.IndexOfAny([' ', '\t', '\n']);
        var command = (space < 0 ? text[1..] : text[1..space]).ToLowerInvariant();
        var arg = space < 0 ? "" : text[(space + 1)..].Trim();
        if (!BuiltInSlashCommands.Any(c => c.Name == command))
        {
            // A path such as /usr/bin/env is a message, not a command.
            if (space < 0 && !command.Contains('/'))
            {
                SetComposerText(text);
                AddNote("warn", $"Unknown command /{command}. Type /help for the list.");
                // A command that does not exist (and is not a typo of one) is something the person wanted SwarmCode to have.
                SwarmCode.Hosting.Improvement.SelfImprovementCapture.UnknownCommand(App.SelfImprovementReporter, text,
                    _slashCommands.Select(c => c.Name), SessionId);
                return true;
            }
            return false;
        }

        switch (command)
        {
            case GreetingCommand.Name:
                AddNote("info", GreetingCommand.Message);
                break;
            case "help":
                await LoadCustomCommandsAsync(App.Workspace?.RepositoryRoot);
                AddNote("info", "Commands", string.Join("\n", BuiltInSlashCommands.Select(c => $"/{c.Name} - {c.Description}"))
                    + "\n@<lane> <message> - run one message on a specific lane"
                    + (_customCommands.Count == 0
                        ? "\nCustom commands: add markdown files to .swarmcode/commands/ or the Talavine Code data folder's commands/."
                        : "\n\nCustom commands\n" + string.Join("\n", _customCommands.Select(c => $"/{c.Name} - {c.Description} ({SwarmCore.Coding.Extensions.ExtensionFiles.Label(c.Source)})"))));
                break;
            case "lanes":
                AddNote("info", "Lanes", Lanes.Count == 0
                    ? "No lanes are configured. Add one in Settings."
                    : string.Join("\n", Lanes.Select(l => $"{(l.Name == _lane ? "* " : "  ")}{l.Name} ({l.Route})")));
                break;
            case "auto":
                var reassessedSession = SessionId;
                await App.Sessions.RequestReassessmentAsync(reassessedSession);
                if (!await RefreshSessionRecordAsync(reassessedSession)) return true;
                AddNote("info", "Automatic selection will reassess your next message when enabled in Settings.");
                break;
            case "lane":
                if (arg.Length == 0) { AddNote("info", $"Current lane: {(_lane.Length == 0 ? "none" : _lane)}. Usage: /lane <name>"); break; }
                var match = Lanes.FirstOrDefault(l => string.Equals(l.Name, arg, StringComparison.OrdinalIgnoreCase));
                if (match is null) AddNote("warn", $"No lane named '{arg}'. Use /lanes to list them.");
                else { await SetLaneAsync(match.Name); AddNote("info", $"Lane set to {match.Name}."); }
                break;
            case "new":
                await NewSessionAsync();
                break;
            case "fork":
                await ForkSessionAsync();
                break;
            case "clear":
                _runner?.ClearTranscript();
                _notes.Clear();
                break;
            case "plan":
                await TogglePlanMode();
                AddNote("info", _runner?.PlanMode == true
                    ? "Plan first is on: the next turns investigate read-only and end with a plan to approve."
                    : "Plan first is off.");
                break;
            case CodingGoalCommand.Name:
                await RunGoalCommandAsync(arg, attachments, draftSend);
                break;
            case "compare":
            case "review":
                if (ComparisonReplay.TryGetKey(arg, out var replayKey))
                {
                    try { AddNote("info", "Saved comparison", await Task.Run(() => ComparisonReplay.ReadAsync(App.Paths, replayKey))); }
                    catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
                    { AddNote("warn", "Could not open comparison replay.", ex.Message); }
                    break;
                }
                if (Lanes.Count(l => !l.IsNative) < 2) { AddNote("warn", "Comparing models needs at least two API model lanes (native CLI lanes cannot answer a plain prompt). Add provider keys in Settings."); break; }
                if (_compare is not null) await _compare.OpenAsync(arg);
                break;
            case "versus":
            case SideBySideComparisonParser.CrystalCommandName:
            case SideBySideComparisonParser.ContextEngineCommandName:
                if (string.IsNullOrWhiteSpace(arg))
                {
                    _sideBySideDialog?.Open(mode: command == "versus"
                        ? SideBySideComparisonMode.ModelVersus
                        : command == SideBySideComparisonParser.CrystalCommandName ? SideBySideComparisonMode.MarkdownCrystal : SideBySideComparisonMode.ContextEngineAb);
                }
                else if (SideBySideComparisonParser.TryParseSlashCommand(command, arg, Lanes, _lane, _model, out var slashSbs, out var slashSbsErr))
                {
                    if (slashSbsErr is not null) AddNote("warn", slashSbsErr);
                    else StartSideBySide(slashSbs!);
                }
                break;
            case SwarmCore.Coding.Procedures.CodingProcedureSlashParser.CommandName:
                await HandleProcedureSlashCommandAsync(arg);
                break;
            case "diff":
                _showChanges = true;
                _refreshToken++;
                break;
            case "status":
                _showChanges = true;
                _refreshToken++;
                break;
            case "undo":
            case "rewind":
                await UndoLastTurnAsync();
                break;
            case "secret":
            case "secrets":
            case "forget":
                await HandleSecretCommandAsync(text);
                break;
            case "import-passwords":
                await ImportPasswordsAsync(arg);
                break;
            case "settings":
                Nav.NavigateTo("/settings");
                break;
            case "agents":
                Nav.NavigateTo("/agents");
                break;
            case "crystals":
                Nav.NavigateTo("/crystals");
                break;
            case "crystal":
                await RunFastActionAuthoringAsync(arg);
                break;
            case "crystallize":
                await DistillSessionToCrystalAsync(string.IsNullOrWhiteSpace(arg) ? null : arg);
                break;
            case "schedules":
                Nav.NavigateTo("/schedules");
                break;
            case "self-improvement":
                Nav.NavigateTo("/self-improvement");
                break;
            case "mcp":
            case "hooks":
                Nav.NavigateTo("/settings");
                break;
            case "memory":
                Nav.NavigateTo("/settings/memory");
                break;
            case "compact":
                if (_runner is null) break;
                AddNote("info", _runner.RequestCompaction()
                    ? "The next message compacts the conversation context first (API lanes; native CLIs manage their own context)."
                    : "A turn is running. Ask again when it has finished.");
                break;
            case "cost":
                await ShowCostAsync();
                break;
            case "export":
                await ExportTranscriptAsync(arg);
                break;
            case "init":
                await StartTurnAsync(SwarmCore.Coding.Prompting.CodingInitPrompt.Text, string.IsNullOrEmpty(_lane) ? null : _lane, []);
                break;
            case "history":
                Nav.NavigateTo(AppNavigation.HistoryUrl(query: arg));
                break;
            case "summary":
                Nav.NavigateTo(AppNavigation.HistoryUrl(summary: arg.Length == 0 ? "past week" : arg));
                break;
        }
        StateHasChanged();
        _forceScroll = true;
        return true;
    }

    private void AddNote(string kind, string text, string? details = null) => _notes.Add(new Note(kind, text, details));

    private async Task RunGoalCommandAsync(string arguments, IReadOnlyList<SwarmCore.Coding.Files.CodingAttachment> attachments, SwarmCore.Coding.Files.SessionComposerDraftStore.Send? draftSend)
    {
        var command = CodingGoalCommand.Parse(arguments);
        if (command.Kind == CodingGoalCommandKind.Invalid)
        {
            AddNote("warn", command.Error!, CodingGoalCommand.Usage);
            SetComposerText("/goal " + arguments);
            return;
        }
        if (_runner is not { } runner) return;
        if ((command.Kind is CodingGoalCommandKind.Start or CodingGoalCommandKind.Resume) && !CanDeliverTo(runner))
        {
            draftSend?.Complete(false);
            return;
        }
        if (attachments.Count > 0 && command.Kind != CodingGoalCommandKind.Start)
        {
            AddNote("warn", "Remove the attachments before sending a goal control command.");
            SetComposerText("/goal " + arguments);
            return;
        }
        if (runner.PlanMode && command.Kind is CodingGoalCommandKind.Start or CodingGoalCommandKind.Resume)
        {
            AddNote("warn", "Turn off Plan first with /plan before starting or resuming a goal.");
            SetComposerText("/goal " + arguments);
            return;
        }
        var prefs = App.Preferences.Current;
        var lane = string.IsNullOrEmpty(_lane) ? null : _lane;
        var model = _model.Length > 0 ? _model : null;
        switch (command.Kind)
        {
            case CodingGoalCommandKind.Start:
                {
                    var generation = _composerGeneration;
                    var accepted = await runner.StartGoalAsync(command.Objective!, lane, prefs.Mode, prefs.HandOffOnRefusal, model, attachments);
                    draftSend?.Complete(accepted);
                    if (_disposed || generation != _composerGeneration) return;
                    if (!accepted)
                    {
                        // A later editor or edit owns any changed draft. The captured receipt
                        // already restored the original only when its provisional clear remained.
                        if (draftSend is null) SetComposerText("/goal " + arguments);
                        AddNote("warn", "The goal was not started. Your draft was kept.", runner.GoalStatusText);
                        return;
                    }
                    if (!_disposed) { _notes.Clear(); ReadComposerDraft(); }
                    return;
                }
            case CodingGoalCommandKind.Resume:
                if (!runner.ResumeGoal(lane, prefs.Mode, prefs.HandOffOnRefusal, model))
                {
                    AddNote("warn", "The goal could not resume.", runner.GoalStatusText);
                    return;
                }
                return;
            case CodingGoalCommandKind.Pause:
                await runner.PauseGoalAsync();
                break;
            case CodingGoalCommandKind.Cancel:
                await runner.CancelGoalAsync();
                break;
        }
        AddNote("info", runner.GoalStatusText, command.Kind == CodingGoalCommandKind.Status
            ? string.Join("\n\n", new[] { runner.Goal?.LastFailure, CodingGoalCommand.Usage }.Where(value => !string.IsNullOrWhiteSpace(value))) : runner.Goal?.LastFailure);
    }

    /// <summary>/cost: this session's reported usage, then the tracked API usage for today and overall (read off the renderer).</summary>
    private async Task ShowCostAsync()
    {
        var runner = _runner;
        var session = runner?.ReportedTokens is { } tokens
            ? $"This session: {tokens:N0} reported tokens{(runner!.ReportedCostUsd is { } cost ? $", ${cost:0.0000} reported cost" : ", no cost reported")}."
            : "This session: no provider usage reported yet (subscription CLIs do not always report).";
        var tracker = App.Workspace?.Services.GetService<SwarmCore.Abstractions.LlmRouting.ILlmUsageTracker>();
        if (tracker is null) { AddNote("info", "Usage", session); return; }
        try
        {
            var (today, all) = await Task.Run(async () => (
                await tracker.GetCostSummaryAsync(null, DateTime.UtcNow.Date, null),
                await tracker.GetCostSummaryAsync()));
            var top = string.Join("\n", all.CostByModel.OrderByDescending(kv => kv.Value).Take(5).Select(kv => $"{kv.Key}: ${kv.Value:0.0000}"));
            AddNote("info", "Usage", session
                + $"\nTracked API usage today: {today.TotalRequests:N0} requests, {today.TotalTokens:N0} tokens, ${today.TotalCost:0.0000}."
                + $"\nTracked API usage overall: {all.TotalRequests:N0} requests, {all.TotalTokens:N0} tokens, ${all.TotalCost:0.0000}."
                + (top.Length == 0 ? "" : "\nBy model:\n" + top));
        }
        catch (Exception ex) { AddNote("warn", "Usage", session + $"\nUsage history is unavailable: {ex.Message}"); }
    }

    /// <summary>/export [file]: the selected session's durable transcript as Markdown.</summary>
    private async Task ExportTranscriptAsync(string path)
    {
        if (_runner is not { } runner) { AddNote("warn", "Open the session to export its transcript."); return; }
        var generation = _attachGeneration;
        bool IsCurrent() => !_disposed && generation == _attachGeneration && SessionId == runner.ConversationId && ReferenceEquals(runner, _runner);
        try
        {
            var target = await runner.ExportTranscriptAsync(path);
            if (IsCurrent()) AddNote("info", target is null ? "Nothing to export yet." : $"Transcript exported to {target}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            if (IsCurrent()) AddNote("warn", $"Could not write the export: {ex.Message}");
        }
    }

    private SwarmCode.App.Components.Shared.ModelCompareDialog? _compare;
    private SwarmCode.App.Components.Shared.SideBySideDialog? _sideBySideDialog;
    private SwarmCore.Coding.Comparison.SideBySideComparisonSession? _sideBySide;
    private ConversationRunner? _sideBySideRunner;
    private SwarmCore.Coding.Comparison.SideBySideComparisonRecord? _sideBySideResults;
    private SwarmCore.Coding.Comparison.SideBySideWinSummary? _sideBySideWinSummary;

    private bool EffectiveContextEngineEnabled
        => App.Preferences.Current.ContextEngineEnabled
           && (App.Workspace?.CodingOptions.ContextEngine.Enabled ?? true);

    private void OpenSideBySide()
    {
        if (CanDeliverTo(_runner) && !ComparisonInProgress && _runner?.IsRunning == false)
        {
            RefreshSideBySideWinSummary();
            _sideBySideDialog?.Open(_draft, SwarmCore.Coding.Comparison.SideBySideComparisonMode.ModelVersus);
        }
    }

    private void RefreshSideBySideWinSummary()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var summary = await App.ComparisonWins.ReadSummaryAsync().ConfigureAwait(false);
                if (_disposed) return;
                await InvokeAsync(() =>
                {
                    if (_disposed) return;
                    _sideBySideWinSummary = summary;
                    StateHasChanged();
                });
            }
            catch { }
        });
    }

    private void OpenSideBySideResults(SwarmCore.Coding.Comparison.SideBySideComparisonRecord record)
        => _sideBySideResults = record;

    private void CloseSideBySideResults()
        => _sideBySideResults = null;

    private void RevealSavedSideBySideLabels(SwarmCore.Coding.Comparison.SideBySideComparisonRecord record)
    {
        var revealed = record.WithLabelsRevealed();
        _sideBySideResults = revealed;
        _runner?.RecordSideBySideComparison(revealed);
    }

    private Task ContinueFromActiveSideBySideAsync(SwarmCore.Coding.Comparison.SideBySideContinueChoice choice)
    {
        if (_sideBySide is not { } split || split.IsRunning) return Task.CompletedTask;
        return ContinueFromSideBySideAsync(split.ToRecord(), choice, SwarmCore.Coding.Comparison.SideBySideContinueAction.Continue);
    }

    private Task ImplementFromActiveSideBySideAsync(SwarmCore.Coding.Comparison.SideBySideContinueChoice choice)
    {
        if (_sideBySide is not { } split || split.IsRunning) return Task.CompletedTask;
        return ContinueFromSideBySideAsync(split.ToRecord(), choice, SwarmCore.Coding.Comparison.SideBySideContinueAction.Implement);
    }

    private Task ContinueFromSavedSideBySideAsync(
        (SwarmCore.Coding.Comparison.SideBySideComparisonRecord Record, SwarmCore.Coding.Comparison.SideBySideContinueChoice Choice) args)
        => ContinueFromSideBySideAsync(args.Record, args.Choice, SwarmCore.Coding.Comparison.SideBySideContinueAction.Continue);

    private Task ImplementFromSavedSideBySideAsync(
        (SwarmCore.Coding.Comparison.SideBySideComparisonRecord Record, SwarmCore.Coding.Comparison.SideBySideContinueChoice Choice) args)
        => ContinueFromSideBySideAsync(args.Record, args.Choice, SwarmCore.Coding.Comparison.SideBySideContinueAction.Implement);

    private async Task ContinueFromSideBySideAsync(
        SwarmCore.Coding.Comparison.SideBySideComparisonRecord record,
        SwarmCore.Coding.Comparison.SideBySideContinueChoice choice,
        SwarmCore.Coding.Comparison.SideBySideContinueAction action)
    {
        var runner = _runner;
        if (runner is null || !CanDeliverTo(runner) || runner.IsRunning || ComparisonInProgress)
        {
            AddNote("warn", "Wait for the current run or settings change to finish before continuing from this comparison.");
            return;
        }
        if (!record.CanContinue(choice))
        {
            AddNote("warn", "That comparison pane does not have an answer to continue from.");
            return;
        }

        var winEntry = SwarmCore.Coding.Comparison.SideBySideWinEntry.FromRecord(record, choice, action);
        var decided = record.WithWinner(choice, action);
        var plan = decided.BuildContinuation(choice, action);
        var sessionId = SessionId;
        var generation = _composerGeneration;
        var temporary = _session?.Temporary == true;

        CloseSideBySide();
        _sideBySideResults = null;

        // Persist the chosen winner (and revealed labels) onto the transcript card after closing the live split.
        runner.RecordSideBySideComparison(decided);

        if (!temporary)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await App.ComparisonWins.RecordAsync(winEntry).ConfigureAwait(false);
                    var summary = await App.ComparisonWins.ReadSummaryAsync().ConfigureAwait(false);
                    if (_disposed) return;
                    await InvokeAsync(() =>
                    {
                        if (_disposed) return;
                        _sideBySideWinSummary = summary;
                    });
                }
                catch { }
            });
        }

        var sendLane = string.IsNullOrEmpty(_lane) ? null : _lane;
        var sendModel = _model.Length > 0 ? _model : null;

        if (plan.TargetLaneName is { } targetLaneName
            && Lanes.FirstOrDefault(l => string.Equals(l.Name, targetLaneName, StringComparison.OrdinalIgnoreCase)) is { } matchedLane)
        {
            var targetModel = string.IsNullOrWhiteSpace(plan.TargetModelOverride)
                ? matchedLane.Model
                : plan.TargetModelOverride;
            if (!await SaveStartingChoiceAsync(sessionId, matchedLane.Name, targetModel))
                return;
            if (_disposed || generation != _composerGeneration || !ReferenceEquals(_runner, runner))
                return;
            _lane = matchedLane.Name;
            _model = targetModel;
            sendLane = matchedLane.Name;
            sendModel = targetModel;
        }

        if (!CanDeliverTo(runner) || runner.IsRunning)
        {
            AddNote("warn", "The session became busy before the continuation could start. Reopen the saved comparison card to try again.");
            return;
        }

        var prefs = App.Preferences.Current;
        if (!runner.TrySend(plan.Prompt, sendLane, prefs.Mode, prefs.HandOffOnRefusal, sendModel))
        {
            AddNote("warn", "Could not start the continuation turn. Reopen the saved comparison card to try again.");
            return;
        }

        _notes.Clear();
        if (action == SwarmCore.Coding.Comparison.SideBySideContinueAction.Implement && runner.PlanMode)
            AddNote("info", "Plan first is on, so this run stays read-only. Turn off Plan first if you want edits applied directly.");
        _forceScroll = true;
        StateHasChanged();
    }

    private void StartSideBySide(SwarmCore.Coding.Comparison.SideBySideComparisonRequest request)
    {
        if (!CanDeliverTo(_runner) || ComparisonInProgress || _runner?.IsRunning != false)
        {
            AddNote("warn", "Wait for the current run or settings change to finish before comparing models.");
            return;
        }
        if (App.Workspace is not { } host || DisplayedTaskSession is not { } owner || _workingRoot is not { } root
            || host.Services.GetService<ICodingTurnOrchestrator>() is not { } orchestrator)
        {
            AddNote("warn", "The coding orchestrator is unavailable in this workspace.");
            return;
        }

        // Model comparisons must always run with identical Context Engine settings on both sides
        // and carry the resolved ON/OFF state explicitly so the panel displays it clearly.
        if (request.Mode == SwarmCore.Coding.Comparison.SideBySideComparisonMode.ModelVersus)
        {
            var sharedContextEngine = EffectiveContextEngineEnabled;
            request = request with
            {
                Left = request.Left with { ContextEngineEnabled = sharedContextEngine },
                Right = request.Right with { ContextEngineEnabled = sharedContextEngine }
            };
        }

        CloseSideBySide();
        var session = new SwarmCore.Coding.Comparison.SideBySideComparisonSession(request);
        _sideBySide = session;
        _sideBySideRunner = _runner;
        session.Changed += OnSplitChanged;
        var mode = App.Preferences.Current.Mode;
        var workspace = new SwarmCore.Coding.CodingWorkspace { RepositoryRoot = root, TaskWorktree = owner.TaskWorktree };
        session.Start(orchestrator, workspace, permissions: null, localInferenceOnly: owner.LocalInferenceOnly || owner.InheritedLocalInferenceOnly,
            ownerSessionId: owner.Id, suppressSavedChats: owner.Temporary,
            bindTurn: (turn, ct) => SwarmCodePermissions.BindComparisonTurnAsync(turn, mode, host.Services, owner, ct),
            crystalBenchmark: host.Services.GetService<MarkdownCrystalBenchmark>(),
            releasePane: async id =>
            {
                await using var scope = host.Services.CreateAsyncScope();
                var services = scope.ServiceProvider;
                await services.GetRequiredService<IConversationStore>().DeleteAsync(id).ConfigureAwait(false);
                await services.GetRequiredService<FileAgentSessionStore>().ClearAsync(id).ConfigureAwait(false);
                await services.GetRequiredService<SwarmCore.Agent.ToolUseEngine.IPendingToolCallJournal>().ClearAsync(id).ConfigureAwait(false);
                services.GetService<SwarmCore.Coding.Context.CodingWorkingSetStore>()?.Clear(id);
                services.GetService<SwarmCore.Coding.Context.CodingContextTelemetryStore>()?.Clear(id);
            });
    }

    private void OnSplitChanged()
    {
        var split = _sideBySide;
        if (split is null || split.IsRunning || _disposed) return;
        PersistSideBySide(split, _sideBySideRunner);
        _ = InvokeAsync(() => { if (!_disposed) StateHasChanged(); });
    }

    private void CloseSideBySide()
    {
        if (_sideBySide is { } split)
        {
            split.Changed -= OnSplitChanged;
            PersistSideBySide(split, _sideBySideRunner);
            split.Dispose();
        }
        _sideBySide = null;
        _sideBySideRunner = null;
    }

    private static void PersistSideBySide(SwarmCore.Coding.Comparison.SideBySideComparisonSession split, ConversationRunner? runner)
    {
        if (runner is null) return;
        var record = split.ToRecord();
        if (record.Left.Status == SwarmCore.Coding.Comparison.SideBySidePaneStatus.Pending
            && record.Right.Status == SwarmCore.Coding.Comparison.SideBySidePaneStatus.Pending)
            return;
        runner.RecordSideBySideComparison(record);
    }

    private static string FormatSideBySideCardSummary(SwarmCore.Coding.Comparison.SideBySideComparisonRecord rec)
    {
        var hidden = rec.LabelsHidden;
        static string SideBrief(string side, bool hideLabel, SwarmCore.Coding.Comparison.SideBySidePaneSnapshot p)
        {
            var elapsed = p.Elapsed.TotalSeconds < 60
                ? $"{p.Elapsed.TotalSeconds:0.0}s"
                : $"{(int)p.Elapsed.TotalMinutes}m {p.Elapsed.Seconds:00}s";
            var tok = p.TotalTokens > 0 ? $" · {p.TotalTokens:N0} tok" : "";
            var label = hideLabel ? side : $"{side}: {p.Label}";
            return $"{label} ({elapsed} · {p.CompletedToolCalls} tool{(p.CompletedToolCalls == 1 ? "" : "s")}{tok})";
        }

        var summary = $"{SideBrief(hidden ? "Option A" : "Left", hidden, rec.Left)}  vs.  {SideBrief(hidden ? "Option B" : "Right", hidden, rec.Right)}";
        if (rec.Left.TotalTokens > 0 && rec.Right.TotalTokens > 0)
        {
            var pct = (rec.Left.TotalTokens - rec.Right.TotalTokens) / (double)rec.Right.TotalTokens;
            summary += $" ({pct:+0.0%;-0.0%;0.0%} tokens)";
        }
        return summary;
    }

    /// <summary>/compare: the picked models answer and debate off the renderer; the notice is replaced when the verdict arrives.</summary>
    private async Task RunComparisonAsync(ConversationRunner runner, ModelCompareStart start)
    {
        if (!CanDeliverTo(runner) || ComparisonInProgress) return;
        var sessionId = runner.ConversationId;
        var service = App.Workspace?.Services.GetService(typeof(SwarmCore.Coding.Review.ModelPanelReviewService)) as SwarmCore.Coding.Review.ModelPanelReviewService;
        if (service is null) { AddNote("warn", "Comparing models is unavailable in this workspace."); return; }
        var generation = _attachGeneration;
        bool IsCurrent() => !_disposed && generation == _attachGeneration && SessionId == sessionId && ReferenceEquals(runner, _runner);
        var lanes = Lanes;
        var models = start.Models.Select(p => ModelCompareChoices.ForRequest(p, lanes)).ToList();
        var judge = ModelCompareChoices.ForRequest(start.Judge, lanes);
        var pending = new Note("info", $"Comparing {models.Count} models: each answers, then they review each other's answers and may concede. "
            + $"{judge} judges only if they still disagree. This can take a few minutes.", "Prompt:\n" + start.Question);
        _activeComparisons.Add(sessionId);
        _notes.Add(pending);
        _forceScroll = true;
        try
        {
            StateHasChanged();
            await Task.Run(() => runner.CompareAsync(new SwarmCore.Coding.Review.ModelPanelReviewRequest(start.Question, ConversationId: sessionId,
                Models: models, Judge: judge)));
        }
        catch (Exception ex)
        {
            if (IsCurrent()) AddNote("error", "The model comparison failed.", ex.Message);
        }
        finally
        {
            _activeComparisons.Remove(sessionId);
            if (IsCurrent())
            {
                _notes.Remove(pending);
                _forceScroll = true;
            }
            if (!_disposed && SessionId == sessionId) StateHasChanged();
        }
    }

    // ---- header / lane / panel handlers ------------------------------------

    private async Task OnLaneChanged(ChangeEventArgs e, long revision)
    {
        if (e.Value?.ToString() is { Length: > 0 } name) await SetLaneAsync(name, revision);
    }

    private async Task<bool> SaveStartingChoiceAsync(string sessionId, string lane, string model, long? observedRevision = null)
    {
        if (_session?.Id != sessionId) return false;
        var revision = observedRevision ?? _session.StartingPreferenceRevision;
        try
        {
            await Task.Run(() => App.Sessions.SetStartingChoiceAsync(sessionId, revision, lane, model));
            return await RefreshSessionRecordAsync(sessionId);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            if (await RefreshSessionRecordAsync(sessionId))
            {
                _lane = ResolveLane(_session?.LaneName);
                _model = _session?.Selection?.Model ?? Lanes.FirstOrDefault(l => l.Name == _lane)?.Model ?? "";
                AddNote("warn","The starting route could not be saved. Review the current choice and try again.");
            }
            return false;
        }
    }

    private async Task SetLaneAsync(string name, long? revision = null)
    {
        var sessionId = SessionId;
        var model = _session?.ModelChoices.GetValueOrDefault(name) ?? Lanes.First(l => l.Name == name).Model;
        _lane = name;
        // Replace the old provider's choices before the first persistence await renders.
        var loadModels = LoadModelsAsync();
        await SaveStartingChoiceAsync(sessionId, name, model, revision);
        await loadModels;
    }

    private string? _modelSource;
    private IReadOnlyList<ChatModelPickerItem> SessionModelPickerItems
    {
        get
        {
            var pinned = SessionPinnedKeys;
            var items = new List<ChatModelPickerItem>();
            foreach (var lane in Lanes)
            {
                _laneCatalogs.TryGetValue(lane.Name, out var catalog);
                var currentBaseModel = lane.Name == _lane
                    ? ModelReasoningSelection.Split(_model).Model
                    : _session?.ModelChoices.GetValueOrDefault(lane.Name);
                var rawModels = catalog?.Models ?? (lane.Name == _lane ? _models : [lane.Model]);
                var detailById = catalog?.Details.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);

                foreach (var model in rawModels.Prepend(lane.Model).Prepend(currentBaseModel)
                    .Where(m => ChatModelPickerModel.IsChatSelectableModel(m))
                    .Distinct(StringComparer.Ordinal))
                {
                    SwarmCore.Abstractions.LlmRouting.LlmCatalogModel? detail = null;
                    detailById?.TryGetValue(model!, out detail);
                    SwarmCore.LlmRouting.ProviderPacks.ProviderModelFacts? packFacts = null;
                    SwarmCore.LlmRouting.ProviderPacks.ProviderPackCatalog.TryGet(lane.Provider, out var pack);
                    pack?.DirectApi?.ModelFacts.TryGetValue(model!, out packFacts);

                    var vision = detail?.InputModalities?.Any(m => string.Equals(m, "image", StringComparison.OrdinalIgnoreCase)) == true;
                    var isLocal = lane.ModelLocation == CodingModelLocation.ThisDevice
                        || lane.LocalInferenceRoute is not null
                        || ChatModelPickerModel.IsLocalProvider(lane.Provider);

                    items.Add(new ChatModelPickerItem(
                        Key: $"{lane.Name}|{model}",
                        Label: $"{lane.SelectionLabel} / {model}",
                        Provider: lane.SelectionLabel,
                        Model: model!,
                        Vision: vision,
                        Availability: ChatModelAvailability.Ready,
                        StatusLabel: "Ready",
                        StatusDetail: catalog?.UnavailableReason,
                        IsSubscription: ChatModelPickerModel.IsSubscriptionProvider(lane.Provider),
                        IsLocal: isLocal,
                        IsFrontier: ChatModelPickerModel.IsFrontierModel(lane.Provider, model!),
                        IsVerified: string.Equals(model, lane.Model, StringComparison.OrdinalIgnoreCase),
                        QualityScore: null,
                        ContextTokens: detail?.ContextTokens ?? packFacts?.MaxContextTokens,
                        RouteName: lane.Name,
                        DisplayName: packFacts?.DisplayName,
                        InputCostPerMTok: detail?.InputPricePerMillionUsd ?? (packFacts?.InputCostPer1K is { } in1k ? in1k * 1000m : null),
                        OutputCostPerMTok: detail?.OutputPricePerMillionUsd ?? (packFacts?.OutputCostPer1K is { } out1k ? out1k * 1000m : null),
                        ProviderKey: lane.Provider));
                }
            }

            return ChatModelPickerModel.Rank(items, pinned);
        }
    }

    private IReadOnlyList<ChatModelPickerUnavailableProvider> SessionUnavailableProviders
    {
        get
        {
            var unavailable = new List<ChatModelPickerUnavailableProvider>();
            foreach (var lane in Lanes)
            {
                string? reason = null;
                if (_laneCatalogErrors.TryGetValue(lane.Name, out var errorReason) && !string.IsNullOrWhiteSpace(errorReason))
                {
                    reason = errorReason;
                }
                else if (_laneCatalogs.TryGetValue(lane.Name, out var cat) && !string.IsNullOrWhiteSpace(cat.UnavailableReason))
                {
                    reason = cat.UnavailableReason;
                }

                if (!string.IsNullOrWhiteSpace(reason))
                {
                    unavailable.Add(new ChatModelPickerUnavailableProvider(
                        lane.Provider,
                        lane.SelectionLabel,
                        reason,
                        null));
                }
            }

            return unavailable;
        }
    }

    private async Task OnModelControlOpeningAsync()
    {
        await LoadModelFavoritesAsync();
        await LoadAllLaneCatalogsAsync();
    }

    private async Task RefreshAllSessionModelsAsync()
    {
        if (App.Workspace is { } host)
            await Task.Run(() => host.DiscoverLocalModelsAsync());
        await LoadAllLaneCatalogsAsync();
    }

    private async Task LoadAllLaneCatalogsAsync()
    {
        var host = App.Workspace;
        if (host is null) return;

        var activeLoad = LoadModelsAsync();
        var lanes = Lanes.ToArray();
        await Task.WhenAll(lanes.Select(async lane =>
        {
            try
            {
                var catalog = await Task.Run(async () =>
                {
                    using var scope = host.Services.CreateScope();
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    return await scope.ServiceProvider.GetRequiredService<CodingModelCatalog>().GetCatalogAsync(lane, timeout.Token);
                });
                if (_disposed) return;
                _laneCatalogs[lane.Name] = catalog;
                if (string.IsNullOrWhiteSpace(catalog.UnavailableReason))
                    _laneCatalogErrors.Remove(lane.Name);
                else
                    _laneCatalogErrors[lane.Name] = catalog.UnavailableReason;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (!_disposed) _laneCatalogErrors[lane.Name] = ex.Message;
            }
        }));
        await activeLoad;
    }

    private async Task SelectSessionPickerModelAsync(string key, long observedRevision)
    {
        var sep = key.IndexOf('|');
        if (sep <= 0 || sep >= key.Length - 1) return;
        var laneName = key[..sep];
        var model = key[(sep + 1)..];
        if (!Lanes.Any(l => l.Name == laneName)) return;

        var sessionId = SessionId;
        var previousLane = _lane;
        _lane = laneName;
        if (!await SaveStartingChoiceAsync(sessionId, laneName, model, observedRevision)) return;
        if (_disposed || SessionId != sessionId) return;
        _lane = laneName;
        _model = model;
        if (!string.Equals(previousLane, laneName, StringComparison.Ordinal) || !_laneCatalogs.ContainsKey(laneName))
        {
            await LoadModelsAsync();
        }
    }

    private Task SelectSessionCustomModelAsync(string customModel, long observedRevision)
        => SaveModelAsync(_lane, customModel, observedRevision);

    private async Task RefreshModelsAsync()
    {
        if (App.Workspace is { } host)
            await Task.Run(() => host.DiscoverLocalModelsAsync());
        await LoadModelsAsync();
    }
    private async Task LoadModelsAsync()
    {
        var lane = Lanes.FirstOrDefault(l => l.Name == _lane);
        var host = App.Workspace;
        if (lane is null || host is null) return;
        var generation = ++_modelGeneration;
        _model = _session?.ModelChoices.GetValueOrDefault(lane.Name) ?? lane.Model;
        _models = [lane.Model]; _modelDetails = []; _catalogEfforts = new Dictionary<string, IReadOnlyList<string>>(); _modelError = null; _modelSource = null; _modelsLoading = true;
        StateHasChanged();
        try
        {
            var models = await Task.Run(async () =>
            {
                using var scope = host.Services.CreateScope();
                return await scope.ServiceProvider.GetRequiredService<CodingModelCatalog>().GetCatalogAsync(lane);
            });
            if (!_disposed && generation == _modelGeneration)
            {
                _laneCatalogs[lane.Name] = models;
                _models = models.Models;
                _catalogEfforts = models.ReasoningEfforts;
                _modelDetails = models.Details;
                _modelSource = models.Source;
                _modelError = models.UnavailableReason;
            }
        }
        catch (Exception ex) { if (!_disposed && generation == _modelGeneration) _modelError = ex is OperationCanceledException ? "Model lookup timed out. Refresh to retry or enter a custom model ID." : ex.Message; }
        finally { if (!_disposed && generation == _modelGeneration) _modelsLoading = false; }
    }
    private async Task SaveModelAsync(string laneName, string model, long observedRevision)
    {
        if (laneName != _lane) return;
        _model = model;
        var sessionId = SessionId;
        await SaveStartingChoiceAsync(sessionId, laneName, model, observedRevision);
    }
    private void ToggleArtifacts() { _showArtifacts = !_showArtifacts; if (_showArtifacts) _showChanges = false; }
    private void OpenArtifact(string path) { _artifactPath = path; _showArtifacts = true; _showChanges = false; }

    private async Task RenameAsync(string title)
    {
        var sessionId = SessionId;
        try { await Task.Run(() => App.Sessions.RenameAsync(sessionId, title)); }
        catch (Exception ex)
        {
            DesktopHost.LogToFile($"Could not rename the session: {ex.Message}");
            AddNote("warn", "The session could not be renamed; it keeps its previous title. Try again.");
        }
        try { await RefreshSessionRecordAsync(sessionId); } catch { /* keep the shown title */ }
    }

    private async Task NewSessionAsync()
    {
        if (App.HasProject)
        {
            Nav.NavigateTo("/new-task");
            return;
        }
        try
        {
            var created = await App.NewSessionAsync();
            Nav.NavigateTo(AppNavigation.SessionUrl(created.Id));
        }
        catch (Exception ex)
        {
            AddNote("error", "Could not create a session.", ex.Message);
        }
    }

    private bool _openingProject;
    private RepositoryOpener? ProjectOpener => PreviewServices.GetService<RepositoryOpener>();
    private bool CanOpenProjectFromSession => ProjectOpener is not null && _session?.ParentSessionId is null;

    private async Task OpenProjectFromSessionAsync()
    {
        if (_openingProject || App.IsOpeningWorkspace || ProjectOpener is not { } opener) return;
        if (_runner?.IsRunning == true || App.AnyTurnRunning || App.Agents.RunningCount > 0)
        {
            AddNote("warn", "Finish or stop the current run before opening another project.");
            return;
        }

        string? chosen;
        try { chosen = await opener.PickFolderAsync("Open project folder"); }
        catch (Exception ex)
        {
            DesktopHost.LogToFile($"Open project picker failed: {ex.Message}");
            AddNote("error", "Could not open the folder picker.", ex.Message);
            return;
        }
        if (string.IsNullOrWhiteSpace(chosen)) return;
        if (App.HasProject && App.RepositoryRoot is { } current && SameRepository(chosen, current)) return;
        if (App.Paths.IsChatWorkspace(chosen))
        {
            AddNote("warn", "Choose a project folder outside Talavine Code's internal chat workspace.");
            return;
        }

        var previousSessionId = _session?.Id;
        var previousWasUntouchedChat = _session is not null
            && App.Paths.IsChatWorkspace(_session.RepositoryRoot)
            && _session.ParentSessionId is null
            && _runner is { Entries.Count: 0, HasActiveOrQueuedWork: false, Goal: null }
            && _attachments.Count == 0;
        var pendingDraft = previousWasUntouchedChat ? _draft : null;

        var navigated = false;
        _openingProject = true;
        StateHasChanged();
        try
        {
            if (!await opener.OpenAsync(chosen)) return;
            var created = await App.NewSessionAsync();
            if (!string.IsNullOrWhiteSpace(pendingDraft) && App.Workspace is { } workspace)
            {
                using var draftEditor = App.ComposerDrafts.Store.Open(new(created.RepositoryRoot, workspace.RuntimeReloadScope, created.Id));
                draftEditor.SetText(pendingDraft);
            }
            if (previousWasUntouchedChat && previousSessionId is not null)
            {
                try { await App.DeleteSessionAsync(previousSessionId); }
                catch (Exception ex) { DesktopHost.LogToFile($"Could not clean up empty chat session {previousSessionId}: {ex.Message}"); }
            }
            navigated = true;
            Nav.NavigateTo(AppNavigation.SessionUrl(created.Id));
        }
        catch (Exception ex)
        {
            DesktopHost.LogToFile($"Open project from session failed: {ex.Message}");
            AddNote("error", "Could not open the project.", ex.Message);
        }
        finally
        {
            _openingProject = false;
            if (!navigated && !_disposed
                && _attachedSessionId == SessionId && (_runner is null || !ReferenceEquals(App.TryGetRunner(SessionId), _runner)))
            {
                await AttachAsync(preserveComposer: true);
            }
        }
    }

    private bool _forking;
    private async Task ForkSessionAsync()
    {
        if (_runner is null || _forking) return;
        _forking = true;
        try
        {
            var fork = await _runner.ForkAsync();
            App.Preferences.Update(p => p.LastSessionId = fork.Id);
            Nav.NavigateTo(AppNavigation.SessionUrl(fork.Id));
        }
        catch (Exception ex) { AddNote("error", "Could not fork the conversation.", ex.Message); }
        finally { _forking = false; }
    }

    private void ToggleChanges()
    {
        _showChanges = !_showChanges;
        if (_showChanges) _showArtifacts = false;
        if (_showChanges) _refreshToken++;
    }

    private void OnChangeCount(int count)
    {
        _changeCount = count;
        _changesReviewRefresh++;
        RequestRender();
    }

    private void ChangeReviewers(ConversationRunner runner, string taskId, ReviewReviewerChoices expected, ReviewReviewerChoices choices)
    {
        if (!_disposed && ReferenceEquals(_runner, runner) && SessionId == taskId)
            App.Reviewers.Change(taskId, expected, choices);
    }

    private void ToggleExpanded(string id)
    {
        if (!_expanded.Remove(id)) _expanded.Add(id);
    }

    // ---- mapping helpers ---------------------------------------------------

    private static ToolCallCardState MapState(ToolCallState state) => state switch
    {
        ToolCallState.Completed => ToolCallCardState.Completed,
        ToolCallState.Failed => ToolCallCardState.Failed,
        ToolCallState.Unknown => ToolCallCardState.Unknown,
        _ => ToolCallCardState.Running,
    };

    private static string NoticeKindName(NoticeKind kind) => kind switch
    {
        NoticeKind.LaneSelected => "lane",
        NoticeKind.HandOff => "handoff",
        NoticeKind.LanesExhausted => "exhausted",
        NoticeKind.Error => "error",
        NoticeKind.Cancelled => "cancelled",
        NoticeKind.Compaction => "compaction",
        NoticeKind.Secret => "secret",
        _ => "info",
    };

    /// <summary>Time the message was sent; the day is the divider above it, the full date is the bubble's tooltip.</summary>
    private static string UserMeta(UserEntry entry) => AppNavigation.ClockTime(entry.AtUtc);

    /// <summary>Time the answer started, then the lane and how long it took.</summary>
    private static string AssistantMeta(AssistantEntry entry)
    {
        var parts = new List<string> { AppNavigation.ClockTime(entry.AtUtc) };
        if (!string.IsNullOrEmpty(entry.LaneName)) parts.Add(entry.LaneName);
        if (entry.Duration is { } d) parts.Add(d.TotalSeconds < 60 ? $"{d.TotalSeconds:0.#}s" : $"{(int)d.TotalMinutes}m {d.Seconds}s");
        return string.Join(" · ", parts);
    }

    public void Dispose()
    {
        _disposed = true;
        CloseSideBySide();
        App.Changed -= OnAppChanged;
        App.ComposerDrafts.Store.Changed -= OnComposerDraftChanged;
        DetachActionsSubscription();
        DetachIde();
        Detach();
    }

    /// <summary>Temporary session: personal memory is neither read nor written for its next turns.</summary>
    private Task ToggleTemporaryAsync(ChangeEventArgs e)
    {
        var temporary = e.Value is true || string.Equals(e.Value?.ToString(), "true", StringComparison.OrdinalIgnoreCase);
        return SetTemporaryAsync(temporary);
    }

    private async Task SetTemporaryAsync(bool temporary)
    {
        var sessionId = SessionId;
        try
        {
            await Task.Run(() => App.Sessions.SetTemporaryAsync(sessionId, temporary));
            await RefreshSessionRecordAsync(sessionId);
        }
        catch (Exception ex)
        {
            DesktopHost.LogToFile($"Could not change the temporary flag: {ex.Message}");
            AddNote("warn", temporary
                ? "This session could not be made temporary; memory is still on for it. Try again."
                : "Memory could not be turned back on for this session; it is still temporary. Try again.");
        }
    }
}
