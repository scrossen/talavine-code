using Microsoft.AspNetCore.Components;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace SwarmCode.App.Components.Chat;

public partial class BackgroundShellStrip
{
    [Parameter, EditorRequired] public ITaskCommandControl? Control { get; set; }
    [Parameter, EditorRequired] public string SessionId { get; set; } = "";
    [Parameter] public int AttachmentGeneration { get; set; }
    [Parameter] public int CheckoutRevision { get; set; }
    [Parameter] public Func<bool>? IsCurrent { get; set; }
    [Parameter] public bool HideEntryWhenClosed { get; set; }
    [Parameter] public EventCallback StateChanged { get; set; }

    public bool IsCommandOpen => _open;
    public bool IsProjectOpen => _projectOpen;
    public bool IsTerminalOpen => _terminalOpen;
    public int RunCount => _runs.Count;
    public int RunningCount => _runs.Count(run => run.IsRunning);
    private bool HasVisibleContent => _open || _projectOpen || _terminalOpen || _runs.Count > 0;

    public void ToggleCommandFromHost()
    {
        if (_scope is not { } scope) return;
        TogglePanel(scope);
        StateHasChanged();
    }

    public void ToggleProjectCommandsFromHost()
    {
        if (_scope is not { } scope) return;
        ToggleProjectCommands(scope);
        StateHasChanged();
    }

    public void OpenProjectCommandsFromHost()
    {
        if (_scope is not { } scope) return;
        if (!_projectOpen) ToggleProjectCommands(scope);
        StateHasChanged();
    }

    public void ToggleTerminalFromHost()
    {
        if (_scope is not { } scope) return;
        ToggleTerminal(scope);
        StateHasChanged();
    }

    private void NotifyStateChanged()
    {
        if (StateChanged.HasDelegate) _ = StateChanged.InvokeAsync();
    }

    private void CollapsePanes(CommandScope scope)
    {
        if (!CanUse(scope)) return;
        _open = _projectOpen = _terminalOpen = false;
        SetSelected(scope, null);
        NotifyStateChanged();
    }

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(200);
    private CommandScope? _scope;
    private int _checkoutRevision;
    private int _bindingRevision;
    private int _draftRevision;
    private int _outputRevision;
    private int _listRevision;
    private bool _open;
    private bool _terminalOpen;
    private bool _projectOpen;
    private bool _projectVisited;
    private bool _loadingRuns;
    private bool _checkingBinding;
    private bool _starting;
    private bool _changingRun;
    private bool _outputUnavailable;
    private string _command = "";
    private string _search = "";
    private string? _error;
    private string? _bindingMessage;
    private TaskCommandBinding? _binding;
    private IReadOnlyList<BackgroundShellInfo> _runs = [];
    private TaskCommandOutput? _output;

    protected override void OnParametersSet()
    {
        if (_scope is { } current && ReferenceEquals(current.Control, Control)
            && current.TaskId == SessionId && current.Generation == AttachmentGeneration)
        {
            if (_checkoutRevision != CheckoutRevision && _open) CheckBinding(current);
            _checkoutRevision = CheckoutRevision;
            return;
        }

        ReleaseScope();
        _open = _terminalOpen = _checkingBinding = _starting = _changingRun = _outputUnavailable = false;
        _projectOpen = _projectVisited = false;
        _command = _search = "";
        _error = _bindingMessage = null;
        _binding = null;
        _output = null;
        _runs = [];
        _checkoutRevision = CheckoutRevision;
        if (Control is not { } control || control.TaskId != SessionId) return;

        var scope = new CommandScope(control, AttachmentGeneration);
        scope.OnChanged = change =>
        {
            if (change.Owner == scope.TaskId &&
                (change.Kind != BackgroundShellChangeKind.Output || change.ShellId == scope.SelectedId))
                QueueRefresh(scope);
        };
        _scope = scope;
        _loadingRuns = true;
        control.Changed += scope.OnChanged;
        QueueRefresh(scope);
    }

    private bool CanUse(CommandScope scope) => ReferenceEquals(_scope, scope)
        && scope.TaskId == SessionId && scope.Generation == AttachmentGeneration
        && ReferenceEquals(scope.Control, Control) && IsCurrent?.Invoke() != false;

    private void TogglePanel(CommandScope scope)
    {
        if (!CanUse(scope)) return;
        _terminalOpen = false;
        _projectOpen = false;
        _open = !_open;
        SetSelected(scope, _open ? _runs.FirstOrDefault()?.Id : null);
        if (_open) CheckBinding(scope);
        NotifyStateChanged();
    }

    private void SelectRun(CommandScope scope, string id)
    {
        if (!CanUse(scope) || !_runs.Any(run => run.Id == id)) return;
        _terminalOpen = false;
        _projectOpen = false;
        var wasOpen = _open;
        _open = true;
        SetSelected(scope, id);
        if (!wasOpen) CheckBinding(scope);
        QueueRefresh(scope);
        NotifyStateChanged();
    }

    private static bool TerminalAvailable(CommandScope scope) => scope.Control is ITaskTerminalControl
        && WindowsPseudoConsole.IsSupported;

    private void ToggleTerminal(CommandScope scope)
    {
        if (!CanUse(scope) || !TerminalAvailable(scope)) return;
        _terminalOpen = !_terminalOpen;
        _open = false;
        _projectOpen = false;
        SetSelected(scope, null);
        NotifyStateChanged();
    }

    private void ToggleProjectCommands(CommandScope scope)
    {
        if (!CanUse(scope)) return;
        _projectVisited = true;
        _projectOpen = !_projectOpen;
        _terminalOpen = _open = false;
        SetSelected(scope, null);
        NotifyStateChanged();
    }

    private bool ProjectPaneIsCurrent(CommandScope scope, int checkoutRevision) =>
        _projectOpen && checkoutRevision == CheckoutRevision && CanUse(scope);

    private void ShowProjectRun(CommandScope scope, int checkoutRevision, BackgroundShellInfo run)
    {
        if (!ProjectPaneIsCurrent(scope, checkoutRevision) || run.Owner != scope.TaskId) return;
        _projectOpen = false;
        _open = true;
        SetSelected(scope, run.Id);
        _listRevision++;
        CheckBinding(scope);
    }

    private void SetSelected(CommandScope scope, string? id)
    {
        if (scope.SelectedId == id) return;
        scope.SelectedId = id;
        _outputRevision++;
        _search = "";
        _output = null;
        _outputUnavailable = false;
    }

    private void EditCommand(CommandScope scope, ChangeEventArgs args)
    {
        if (!_open || !CanUse(scope)) return;
        _draftRevision++;
        _command = args.Value?.ToString() ?? "";
    }

    private void SearchOutput(CommandScope scope, string id, ChangeEventArgs args)
    {
        if (!CanUse(scope) || id != scope.SelectedId) return;
        _outputRevision++;
        _search = args.Value?.ToString() ?? "";
        _output = null;
        _outputUnavailable = false;
        QueueRefresh(scope);
    }

    private void CheckBinding(CommandScope scope)
    {
        if (!CanUse(scope)) return;
        _bindingRevision++;
        _binding = null;
        _checkingBinding = true;
        _bindingMessage = "Checking the task’s working folder…";
        QueueRefresh(scope);
    }

    private async Task StartAsync(CommandScope scope, TaskCommandBinding? binding, string command, int draftRevision,
        int bindingRevision)
    {
        if (!CanUse(scope) || !_open || _starting || draftRevision != _draftRevision
            || bindingRevision != _bindingRevision || binding is null || binding != _binding
            || string.IsNullOrWhiteSpace(command)) return;

        var admittedDraft = ++_draftRevision;
        _starting = true;
        _error = null;
        try
        {
            var run = await Task.Run(() => scope.Control.StartAsync(binding, command, scope.Token));
            if (!CanUse(scope)) return;
            _listRevision++;
            if (admittedDraft == _draftRevision) _command = "";
            if (_open) SetSelected(scope, run.Id);
        }
        catch (Exception ex)
        {
            if (!CanUse(scope)) return;
            _error = KnownError(ex, "The start could not be confirmed. Check the runs before trying again.");
            if (_open) CheckBinding(scope);
        }
        finally
        {
            if (CanUse(scope))
            {
                _starting = false;
                QueueRefresh(scope);
            }
        }
    }

    private async Task ChangeRunAsync(CommandScope scope, BackgroundShellInfo run, bool remove)
    {
        if (!CanUse(scope) || scope.SelectedId != run.Id || _changingRun
            || !_runs.Any(current => current.Id == run.Id && current.Status == run.Status)
            || run.Status == BackgroundShellStatus.CleanupPending) return;
        _changingRun = true;
        _error = null;
        try
        {
            if (remove) await Task.Run(() => scope.Control.Remove(run.Id));
            else await Task.Run(() => scope.Control.Stop(run.Id));
        }
        catch (Exception ex)
        {
            if (CanUse(scope)) _error = KnownError(ex, "The run could not be updated. Check its status and try again.");
        }
        finally
        {
            if (CanUse(scope))
            {
                _listRevision++;
                _changingRun = false;
                QueueRefresh(scope);
            }
        }
    }

    // The manager raises events on worker threads. Each task scope has its own queue so an
    // old read cannot block a new task. Read once per burst and read again if more data arrived.
    private void QueueRefresh(CommandScope scope)
    {
        if (scope.Token.IsCancellationRequested) return;
        Interlocked.Exchange(ref scope.Dirty, 1);
        if (Interlocked.Exchange(ref scope.Pending, 1) == 1) return;
        _ = RefreshAfterDelayAsync(scope);
    }

    private async Task RefreshAfterDelayAsync(CommandScope scope)
    {
        try
        {
            await Task.Delay(RefreshInterval, scope.Token).ConfigureAwait(false);
            Interlocked.Exchange(ref scope.Dirty, 0);
            await InvokeAsync(() => RefreshAsync(scope)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (scope.Token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (scope.Token.IsCancellationRequested) { }
        finally
        {
            Interlocked.Exchange(ref scope.Pending, 0);
            if (Volatile.Read(ref scope.Dirty) == 1) QueueRefresh(scope);
        }
    }

    private async Task RefreshAsync(CommandScope scope)
    {
        if (!CanUse(scope)) return;
        var selected = scope.SelectedId;
        var search = _search;
        var outputRevision = _outputRevision;
        var bindingRevision = _bindingRevision;
        var listRevision = _listRevision;
        var checkBinding = _open && _checkingBinding;

        var snapshot = await Task.Run(async () =>
        {
            IReadOnlyList<BackgroundShellInfo>? runs = null;
            TaskCommandOutput? output = null;
            TaskCommandBinding? binding = null;
            var outputUnavailable = false;
            string? bindingFailure = null;
            try
            {
                runs = scope.Control.List();
                if (selected is not null && runs.Any(run => run.Id == selected))
                    output = await scope.Control.ReadOutputAsync(selected, search, scope.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                outputUnavailable = true;
            }
            if (checkBinding && !scope.Token.IsCancellationRequested)
            {
                try { binding = await scope.Control.ReadBindingAsync(scope.Token).ConfigureAwait(false); }
                catch (Exception ex) { bindingFailure = KnownError(ex, "The working folder could not be verified."); }
            }
            return (runs, output, binding, outputUnavailable, bindingFailure);
        });

        if (!CanUse(scope)) return;
        if (checkBinding && bindingRevision == _bindingRevision && _open)
        {
            _checkingBinding = false;
            _binding = snapshot.binding;
            _bindingMessage = snapshot.bindingFailure;
        }
        if (listRevision == _listRevision)
        {
            var previousRunCount = _runs.Count;
            _loadingRuns = false;
            if (snapshot.runs is { } runs) _runs = runs;
            if (_open && (scope.SelectedId is null || !_runs.Any(run => run.Id == scope.SelectedId)))
            {
                SetSelected(scope, _runs.FirstOrDefault()?.Id);
                if (scope.SelectedId is not null) QueueRefresh(scope);
            }
            if (scope.SelectedId == selected && outputRevision == _outputRevision)
            {
                _output = snapshot.output;
                _outputUnavailable = snapshot.outputUnavailable;
            }
            if (_runs.Count != previousRunCount) NotifyStateChanged();
        }
        StateHasChanged();
    }

    private string OutputText => _outputUnavailable ? "Command output is temporarily unavailable." : _output switch
    {
        null when _search.Length > 0 => "Searching output…",
        null => "Loading output…",
        { Output.Length: > 0 } output => output.Output,
        _ when _search.Length > 0 => "No matching output.",
        _ => "No output yet."
    };

    private static string KnownError(Exception exception, string fallback) => exception is
        (InvalidOperationException or ArgumentException) and not ObjectDisposedException ? exception.Message : fallback;

    private static string OwnerLabel(BackgroundShellInfo run) =>
        run.Kind is BackgroundShellKind.User or BackgroundShellKind.ProjectCommand ? "User" : "Agent";

    private static string StateLabel(BackgroundShellInfo run) => run.Status switch
    {
        BackgroundShellStatus.Running => "Running",
        BackgroundShellStatus.Exited => run.ExitCode is { } code ? $"Exit code {code}" : "Exited",
        BackgroundShellStatus.CleanupPending => "Cleanup pending",
        _ => "Stopped"
    };

    public void Dispose() => ReleaseScope();

    private void ReleaseScope()
    {
        if (_scope is not { } scope) return;
        _scope = null;
        scope.Control.Changed -= scope.OnChanged;
        scope.Lifetime.Cancel();
        scope.Lifetime.Dispose();
    }

    private sealed class CommandScope
    {
        public CommandScope(ITaskCommandControl control, int generation)
        {
            Control = control;
            TaskId = control.TaskId;
            Generation = generation;
            Token = Lifetime.Token;
        }

        public ITaskCommandControl Control { get; }
        public string TaskId { get; }
        public int Generation { get; }
        public string PanelId { get; } = $"task-commands-{Guid.NewGuid():N}";
        public string TerminalPanelId => $"{PanelId}-terminal";
        public string ProjectPanelId => $"{PanelId}-project";
        public CancellationTokenSource Lifetime { get; } = new();
        public CancellationToken Token { get; }
        public Action<BackgroundShellChange>? OnChanged { get; set; }
        public volatile string? SelectedId;
        public int Dirty;
        public int Pending;
    }
}
