using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace SwarmCode.App.Components.Chat;

public partial class TaskTerminalPanel
{
    private static readonly TimeSpan RenderAcknowledgementTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DetachReceiptTimeout = TimeSpan.FromSeconds(2);
    private static readonly ConditionalWeakTable<ITaskCommandControl, TerminalInputReceipts> ReceiptsByOwner = new();
    [Inject] private IJSRuntime JS { get; set; } = null!;
    [Parameter, EditorRequired] public ITaskCommandControl Control { get; set; } = null!;
    [Parameter, EditorRequired] public string PanelId { get; set; } = "";
    [Parameter] public int AttachmentGeneration { get; set; }
    [Parameter] public int CheckoutRevision { get; set; }
    [Parameter] public Func<bool>? IsCurrent { get; set; }

    private Scope? _scope;
    private TerminalView? _view;
    private DotNetObjectReference<TaskTerminalPanel>? _bridge;
    private ElementReference _screen;
    private TaskCommandBinding? _binding;
    private IReadOnlyList<(TaskCommandBinding Binding, BackgroundShellInfo Info)> _sessions = [];
    private bool _checkingBinding;
    private bool _starting;
    private bool _changing;
    private string _search = "";
    private string? _searchStatus;
    private string? _bindingStatus;
    private string? _error;

    private BackgroundShellInfo? SelectedSession => _sessions.FirstOrDefault(entry => entry.Info.Id == _view?.Id).Info;

    protected override void OnParametersSet()
    {
        if (_scope is { } old && ReferenceEquals(old.Control, Control) && old.Generation == AttachmentGeneration)
        {
            if (old.LastCheckoutRevision != CheckoutRevision)
            {
                old.LastCheckoutRevision = CheckoutRevision;
                CheckBinding(old);
            }
            return;
        }

        ReleaseScope();
        _sessions = [];
        _starting = _changing = _checkingBinding = false;
        _error = _bindingStatus = null;
        _binding = null;
        if (Control is not ITaskTerminalControl terminal) return;

        var scope = new Scope(Control, terminal, AttachmentGeneration, CheckoutRevision);
        _scope = scope;
        scope.Control.Changed += scope.OnChanged;
        CheckBinding(scope);
        _ = Task.Run(() => MonitorAsync(scope));
    }

    private bool CanUse(Scope scope) => ReferenceEquals(_scope, scope) && ReferenceEquals(Control, scope.Control)
        && AttachmentGeneration == scope.Generation && !scope.Token.IsCancellationRequested && IsCurrent?.Invoke() != false;

    private bool CanUse(TerminalView view) => ReferenceEquals(_view, view) && CanUse(view.Scope);

    private void CheckBinding(Scope scope)
    {
        if (!CanUse(scope)) return;
        _checkingBinding = true;
        _binding = null;
        _bindingStatus = null;
        scope.CheckoutRevision++;
        scope.Changes.Writer.TryWrite(true);
    }

    private async Task MonitorAsync(Scope scope)
    {
        try
        {
            await foreach (var _ in scope.Changes.Reader.ReadAllAsync(scope.Token).ConfigureAwait(false))
                await InvokeAsync(() => RefreshAsync(scope)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (scope.Token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (scope.Token.IsCancellationRequested) { }
    }

    private async Task RefreshAsync(Scope scope)
    {
        if (!CanUse(scope)) return;
        var checkout = scope.CheckoutRevision;
        var revision = scope.SessionsRevision;
        var checkBinding = _checkingBinding;
        var snapshot = await Task.Run(async () =>
        {
            TaskCommandBinding? binding = null;
            string? checkoutError = null;
            if (checkBinding)
            {
                try { binding = await scope.Control.ReadBindingAsync(scope.Token).ConfigureAwait(false); }
                catch (Exception ex) { checkoutError = LaunchError(ex, "The task’s working folder could not be checked."); }
            }
            IReadOnlyList<(TaskCommandBinding Binding, BackgroundShellInfo Info)>? sessions;
            try { sessions = scope.Terminal.ListTerminals(); }
            catch (Exception) { sessions = null; }
            return (binding, checkoutError, sessions);
        });
        if (!CanUse(scope)) return;
        if (checkBinding && checkout == scope.CheckoutRevision)
        {
            _checkingBinding = false;
            _binding = snapshot.binding;
            _bindingStatus = snapshot.checkoutError;
        }
        if (revision == scope.SessionsRevision)
        {
            if (snapshot.sessions is { } sessions) _sessions = sessions;
            else _error = "Terminal sessions could not be checked.";
            var current = _view;
            if (current is not null && SelectedSession is null) ReleaseView(retainInputReceipt: false);
            if (_view is null && !_starting && _sessions.Count > 0) Select(scope, _sessions[0], focus: false);
            if (current is not null && CanUse(current) && !IsRunning(SelectedSession) && current.InputEnabled)
                await SetInputAsync(current, allow: false, focus: false);
        }
        if (CanUse(scope)) StateHasChanged();
    }

    private async Task StartAsync(Scope scope, TaskCommandBinding? binding, int revision)
    {
        if (!CanUse(scope) || _starting || binding is null || binding != _binding || revision != scope.CheckoutRevision) return;
        _starting = true;
        _error = null;
        try
        {
            var shell = await Task.Run(() => scope.Terminal.StartTerminalAsync(binding, 80, 24, scope.Token), scope.Token);
            if (!CanUse(scope)) return;
            scope.SessionsRevision++;
            var entry = (binding, shell);
            _sessions = [entry, .. _sessions.Where(item => item.Info.Id != shell.Id)];
            Select(scope, entry, focus: true, fresh: true);
        }
        catch (Exception ex)
        {
            if (CanUse(scope))
            {
                _error = LaunchError(ex, "The start could not be confirmed. Check terminal sessions before trying again.");
                CheckBinding(scope);
            }
        }
        finally
        {
            if (CanUse(scope))
            {
                _starting = false;
                scope.Changes.Writer.TryWrite(true);
            }
        }
    }

    private void Select(Scope scope, (TaskCommandBinding Binding, BackgroundShellInfo Info) entry,
        bool focus, bool fresh = false)
    {
        if (!CanUse(scope) || _view?.Id == entry.Info.Id ||
            !_sessions.Any(item => item.Binding == entry.Binding && item.Info.Id == entry.Info.Id)) return;
        ReleaseView();
        _search = "";
        _searchStatus = null;
        _view = new TerminalView(scope, entry.Binding, entry.Info.Id, focus, fresh);
        Volatile.Write(ref scope.View, _view);
    }

    private void Reattach(TerminalView view)
    {
        if (!CanUse(view) || SelectedSession is not { } session) return;
        var entry = (view.Binding, session);
        ReleaseView();
        Select(view.Scope, entry, focus: true);
    }

    private async Task ChangeAsync(TerminalView view, bool remove)
    {
        if (!CanUse(view) || _changing || SelectedSession is not { } session ||
            (remove ? !CanClose(session) : !IsRunning(session))) return;
        var scope = view.Scope;
        var cancellation = view.DisplayUnavailable ? scope.Token : view.Token;
        _changing = true;
        _error = null;
        try
        {
            var stopped = await Task.Run(async () =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (!remove) return await scope.Terminal.StopTerminalAsync(view.Binding, view.Id, cancellation);
                if (!scope.Terminal.RemoveTerminal(view.Binding, view.Id))
                    throw new InvalidOperationException("The terminal could not be closed. Check its status.");
                return null;
            }, cancellation);
            if (stopped is null) scope.Receipts.Remove(view.Id);
            if (!CanUse(scope)) return;
            scope.SessionsRevision++;
            _sessions = stopped is null
                ? _sessions.Where(entry => entry.Info.Id != view.Id).ToArray()
                : _sessions.Select(entry => entry.Info.Id == view.Id ? (entry.Binding, stopped) : entry).ToArray();
            if (CanUse(view) && stopped is null) ReleaseView(retainInputReceipt: false);
            if (CanUse(view) && !IsRunning(stopped) && view.InputEnabled)
                await SetInputAsync(view, allow: false, focus: false);
        }
        catch (Exception)
        {
            if (CanUse(view)) _error = "The terminal could not be updated. Check its status and try again.";
        }
        finally
        {
            if (CanUse(scope))
            {
                _changing = false;
                scope.Changes.Writer.TryWrite(true);
            }
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_view is not { Started: false } view || !CanUse(view)) return;
        view.Started = true;
        IJSObjectReference? renderer = null;
        try
        {
            await ReadInputReceiptAsync(view);
            if (!CanUse(view)) return;
            await using var module = await JS.InvokeAsync<IJSObjectReference>("import", "./js/task-terminal.js");
            if (!CanUse(view)) return;
            _bridge ??= DotNetObjectReference.Create(this);
            renderer = await module.InvokeAsync<IJSObjectReference>("create", _screen, _bridge, view.Key, Environment.OSVersion.Version.Build);
            if (!CanUse(view)) return;
            view.Renderer = renderer;
            renderer = null;
            view.Output.Writer.TryWrite(true);
            _ = Task.Run(() => PumpOutputAsync(view));
        }
        catch (Exception)
        {
            if (CanUse(view)) DisplayFailed(view);
        }
        finally
        {
            if (renderer is not null) await DisposeRendererAsync(renderer);
        }
    }

    private async Task PumpOutputAsync(TerminalView view)
    {
        var cursor = 0L;
        long? replayEnd = view.Fresh ? 0 : null;
        var ready = false;
        var focus = view.Focus;
        try
        {
            await foreach (var _ in view.Output.Reader.ReadAllAsync(view.Token).ConfigureAwait(false))
            {
                TaskTerminalOutput page;
                do
                {
                    view.Token.ThrowIfCancellationRequested();
                    page = view.Scope.Terminal.ReadTerminal(view.Binding, view.Id, cursor);
                    replayEnd ??= page.EndCursor;
                    var reset = page.OmittedBytes > 0;
                    if (reset)
                    {
                        replayEnd = Math.Max(replayEnd.Value, page.EndCursor);
                        if (ready)
                        {
                            ready = false;
                            await InvokeAsync(async () =>
                            {
                                if (!CanUse(view)) return;
                                view.Ready = false;
                                StateHasChanged();
                                await SetInputAsync(view, allow: false, focus: false);
                            }).ConfigureAwait(false);
                        }
                    }
                    var first = page.NextCursor - page.Data.LongLength;
                    var historyLength = (int)Math.Clamp(replayEnd.Value - first, 0L, page.Data.LongLength);
                    if (historyLength > 0 &&
                        !await WritePageAsync(view, historyLength == page.Data.Length ? page.Data : page.Data[..historyLength],
                            replay: true, reset).ConfigureAwait(false)) return;
                    if (!ready && page.NextCursor >= replayEnd.Value)
                    {
                        await InvokeAsync(async () =>
                        {
                            if (!CanUse(view)) return;
                            view.Ready = true;
                            await SetInputAsync(view, IsRunning(SelectedSession), focus);
                            StateHasChanged();
                        }).ConfigureAwait(false);
                        ready = true;
                        focus = false;
                    }
                    if (historyLength < page.Data.Length &&
                        !await WritePageAsync(view, historyLength == 0 ? page.Data : page.Data[historyLength..],
                            replay: false, reset && historyLength == 0).ConfigureAwait(false)) return;
                    if (reset && page.Data.Length == 0 &&
                        !await WritePageAsync(view, [], replay: false, reset: true).ConfigureAwait(false)) return;
                    cursor = page.NextCursor;
                }
                while (page.HasMore);
            }
        }
        catch (OperationCanceledException) when (view.Token.IsCancellationRequested) { }
        catch (Exception)
        {
            await InvokeAsync(() => { if (CanUse(view)) DisplayFailed(view); }).ConfigureAwait(false);
        }
    }

    private async Task<bool> WritePageAsync(TerminalView view, byte[] bytes, bool replay, bool reset)
    {
        var acknowledged = false;
        await InvokeAsync(async () =>
        {
            if (!CanUse(view) || view.Renderer is not { } renderer) return;
            if (reset && !view.HistoryTrimmed)
            {
                view.HistoryTrimmed = true;
                StateHasChanged();
            }
            try
            {
                using var acknowledgement = CancellationTokenSource.CreateLinkedTokenSource(view.Token);
                acknowledgement.CancelAfter(RenderAcknowledgementTimeout);
                acknowledged = await renderer.InvokeAsync<bool>("write", acknowledgement.Token, view.Key, bytes, replay, reset);
                if (!acknowledged && CanUse(view)) DisplayFailed(view);
            }
            catch (Exception)
            {
                if (CanUse(view)) DisplayFailed(view);
            }
        }).ConfigureAwait(false);
        return acknowledged;
    }

    private async Task SetInputAsync(TerminalView view, bool allow, bool focus)
    {
        if (!CanUse(view) || view.Renderer is not { } renderer) return;
        try
        {
            view.InputEnabled = allow;
            if (!await renderer.InvokeAsync<bool>("setInput", view.Token, view.Key, allow, focus) && CanUse(view))
                DisplayFailed(view);
        }
        catch (Exception)
        {
            if (CanUse(view)) DisplayFailed(view);
        }
    }

    [JSInvokable]
    public Task<bool> WriteTerminal(string key, byte[] data) => data is { Length: > 0 and <= 16 * 1024 }
        ? AdmitInputAsync(key, view => view.Scope.Terminal.WriteTerminalAsync(view.Binding, view.Id, data, view.Token))
        : Task.FromResult(false);

    [JSInvokable]
    public Task<bool> ResizeTerminal(string key, int cols, int rows) => cols is >= 2 and <= 500 && rows is >= 2 and <= 300
        ? AdmitInputAsync(key, view => view.Scope.Terminal.ResizeTerminalAsync(view.Binding, view.Id, cols, rows, view.Token))
        : Task.FromResult(false);

    private async Task<bool> AdmitInputAsync(string key, Func<TerminalView, Task> action)
    {
        if (_view is not { InputEnabled: true } view || view.Key != key || !CanUse(view) || _changing ||
            !IsRunning(SelectedSession) || Interlocked.Exchange(ref view.InputPending, 1) != 0) return false;
        var work = Task.Run(() => action(view), view.Token);
        try
        {
            await work.WaitAsync(view.Token);
            return CanUse(view);
        }
        catch (OperationCanceledException) when (view.Token.IsCancellationRequested)
        {
            // The backend owns an already admitted write. Let the retired view
            // finish its interop call while that operation settles independently.
            _ = ObserveRetiredInputAsync(work);
            return false;
        }
        catch (Exception) { return false; }
        finally { Interlocked.Exchange(ref view.InputPending, 0); }
    }

    private static async Task ObserveRetiredInputAsync(Task work)
    {
        try { await work.ConfigureAwait(false); }
        catch (Exception) { }
    }

    private async Task ReadInputReceiptAsync(TerminalView view)
    {
        var receipt = view.Scope.Receipts.Read(view.Id);
        var flags = receipt is null ? InputReceipt.None : await receipt.WaitAsync(view.Token);
        if (!CanUse(view)) return;
        view.InputReceipt = flags;
        view.ReceiptRevision = receipt;
        if (flags != InputReceipt.None) StateHasChanged();
    }

    private async Task DismissInputReceiptAsync(TerminalView view, Task<InputReceipt>? revision)
    {
        if (!CanUse(view) || revision is null || view.ReceiptRevision != revision) return;
        view.Scope.Receipts.Remove(view.Id, revision);
        await ReadInputReceiptAsync(view);
    }

    private void EditSearch(TerminalView view, ChangeEventArgs args)
    {
        if (!CanUse(view)) return;
        _search = args.Value?.ToString() ?? "";
        _searchStatus = null;
    }

    private Task SearchKeyAsync(TerminalView view, KeyboardEventArgs args) => args.Key == "Enter"
        ? FindAsync(view, args.ShiftKey) : Task.CompletedTask;

    private async Task FindAsync(TerminalView view, bool backwards)
    {
        if (!CanUse(view) || !view.Ready || view.Renderer is not { } renderer || _search.Length is 0 or > 256) return;
        var search = _search;
        try
        {
            var found = await renderer.InvokeAsync<bool>("find", view.Token, view.Key, search, backwards);
            if (CanUse(view) && _search == search) _searchStatus = found ? "Match selected." : "No match in retained scrollback.";
        }
        catch (Exception)
        {
            if (CanUse(view)) DisplayFailed(view);
        }
    }

    private void DisplayFailed(TerminalView view)
    {
        view.DisplayUnavailable = true;
        view.Ready = view.InputEnabled = false;
        DropRenderer(view, retainInputReceipt: true);
        view.Lifetime.Cancel();
        StateHasChanged();
    }

    private static string LaunchError(Exception exception, string fallback) => exception is
        (InvalidOperationException or ArgumentException or PlatformNotSupportedException) and not ObjectDisposedException
        ? exception.Message : fallback;

    private static string StateLabel(BackgroundShellInfo shell) => shell.Status switch
    {
        BackgroundShellStatus.Running => "Running",
        BackgroundShellStatus.CleanupPending => "Stopping. Checking processes.",
        BackgroundShellStatus.Exited => shell.ExitCode is { } code ? $"Exit code {code}" : "Exited",
        _ => "Stopped"
    };

    private static bool IsRunning(BackgroundShellInfo? shell) => shell?.Status == BackgroundShellStatus.Running;

    private static bool CanClose(BackgroundShellInfo shell) => shell.Status is
        BackgroundShellStatus.Exited or BackgroundShellStatus.Stopped;

    private void ReleaseScope()
    {
        ReleaseView();
        if (_scope is not { } scope) return;
        _scope = null;
        scope.Control.Changed -= scope.OnChanged;
        scope.Lifetime.Cancel();
        scope.Lifetime.Dispose();
    }

    private void ReleaseView(bool retainInputReceipt = true)
    {
        if (_view is not { } view) return;
        _view = null;
        Volatile.Write(ref view.Scope.View, null);
        DropRenderer(view, retainInputReceipt);
        view.Lifetime.Cancel();
        view.Lifetime.Dispose();
    }

    private static void DropRenderer(TerminalView view, bool retainInputReceipt)
    {
        if (view.Renderer is not { } renderer) return;
        view.Renderer = null;
        var pending = DisposeRendererAsync(renderer);
        if (retainInputReceipt) view.Scope.Receipts.Record(view.Id, pending);
    }

    private static async Task<InputReceipt> DisposeRendererAsync(IJSObjectReference renderer)
    {
        try
        {
            using var timeout = new CancellationTokenSource(DetachReceiptTimeout);
            var flags = await renderer.InvokeAsync<int>("dispose", timeout.Token);
            return (InputReceipt)flags & (InputReceipt.QueuedDiscarded | InputReceipt.DeliveryUncertain);
        }
        catch (Exception) { return InputReceipt.DeliveryUncertain; }
        finally
        {
            _ = ReleaseRendererReferenceAsync(renderer);
        }
    }

    private static async Task ReleaseRendererReferenceAsync(IJSObjectReference renderer)
    {
        try { await renderer.DisposeAsync(); }
        catch (Exception) { }
    }

    public ValueTask DisposeAsync()
    {
        ReleaseScope();
        _bridge?.Dispose();
        return ValueTask.CompletedTask;
    }

    private static Channel<bool> Signal() => Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite
    });

    private sealed class Scope
    {
        public Scope(ITaskCommandControl control, ITaskTerminalControl terminal, int generation, int checkout)
        {
            Control = control;
            Terminal = terminal;
            Generation = generation;
            LastCheckoutRevision = checkout;
            Token = Lifetime.Token;
            Receipts = ReceiptsByOwner.GetValue(control, _ => new TerminalInputReceipts());
        }

        public ITaskCommandControl Control { get; }
        public ITaskTerminalControl Terminal { get; }
        public int Generation { get; }
        public int LastCheckoutRevision { get; set; }
        public int CheckoutRevision { get; set; }
        public int SessionsRevision { get; set; }
        public CancellationTokenSource Lifetime { get; } = new();
        public CancellationToken Token { get; }
        public TerminalInputReceipts Receipts { get; }
        public Channel<bool> Changes { get; } = Signal();
        public TerminalView? View;

        public void OnChanged(BackgroundShellChange change)
        {
            if (change.Owner != Control.TaskId) return;
            var view = Volatile.Read(ref View);
            if (change.ShellId == view?.Id) view.Output.Writer.TryWrite(true);
            if (change.Kind != BackgroundShellChangeKind.Output) Changes.Writer.TryWrite(true);
        }
    }

    private sealed class TerminalView
    {
        public TerminalView(Scope scope, TaskCommandBinding binding, string id, bool focus, bool fresh)
        {
            Scope = scope;
            Binding = binding;
            Id = id;
            Focus = focus;
            Fresh = fresh;
            Token = Lifetime.Token;
        }

        public Scope Scope { get; }
        public TaskCommandBinding Binding { get; }
        public string Id { get; }
        public bool Focus { get; }
        public bool Fresh { get; }
        public string Key { get; } = Guid.NewGuid().ToString("N");
        public CancellationTokenSource Lifetime { get; } = new();
        public CancellationToken Token { get; }
        public Channel<bool> Output { get; } = Signal();
        public IJSObjectReference? Renderer { get; set; }
        public bool Started { get; set; }
        public bool Ready { get; set; }
        public bool Attaching => !Ready && !DisplayUnavailable;
        public bool InputEnabled { get; set; }
        public bool HistoryTrimmed { get; set; }
        public bool DisplayUnavailable { get; set; }
        public InputReceipt InputReceipt { get; set; }
        public Task<InputReceipt>? ReceiptRevision { get; set; }
        public int InputPending;
    }

    [Flags]
    private enum InputReceipt { None = 0, QueuedDiscarded = 1, DeliveryUncertain = 2 }

    // Metadata only. The weak owner key limits the lifetime to the owning runner.
    // A pending receipt is installed before a successor view attempts to read it.
    private sealed class TerminalInputReceipts
    {
        private const int Capacity = 64;
        private readonly Lock _gate = new();
        private readonly Dictionary<string, (long Sequence, Task<InputReceipt> Receipt)> _entries = new();
        private long _sequence;

        public Task<InputReceipt>? Read(string id)
        {
            lock (_gate) return _entries.TryGetValue(id, out var entry) ? entry.Receipt : null;
        }

        public void Record(string id, Task<InputReceipt> receipt)
        {
            lock (_gate)
            {
                if (_entries.TryGetValue(id, out var old)) receipt = MergeAsync(old.Receipt, receipt);
                else if (_entries.Count == Capacity) _entries.Remove(_entries.MinBy(pair => pair.Value.Sequence).Key);
                _entries[id] = (++_sequence, receipt);
            }
        }

        public void Remove(string id, Task<InputReceipt>? expected = null)
        {
            lock (_gate)
                if (_entries.TryGetValue(id, out var entry) && (expected is null || entry.Receipt == expected))
                    _entries.Remove(id);
        }

        private static async Task<InputReceipt> MergeAsync(Task<InputReceipt> older, Task<InputReceipt> newer)
            => await older.ConfigureAwait(false) | await newer.ConfigureAwait(false);
    }
}
