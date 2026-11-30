using System.Security.Cryptography;
using System.Text.Json;
using SwarmCore.Coding.Computer;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Projects;

namespace SwarmCode.Hosting.Projects;

public interface ITaskPreviewService : IAsyncDisposable
{
    Task<TaskPreviewPlan> ReviewAsync(string taskId, string workingRoot, CancellationToken ct);
    Task<TaskPreviewRun> OpenAsync(TaskPreviewPlan plan, Func<CancellationToken, Task> authorize, CancellationToken ct);
    Task<TaskPreviewRun?> CurrentAsync(TaskPreviewBinding binding, CancellationToken ct);
    Task<TaskPreviewFrame> CaptureAsync(TaskPreviewRun run, TaskPreviewViewport viewport, TaskPreviewPoint? point, CancellationToken ct);
    Task ValidateAsync(TaskPreviewFrame frame, CancellationToken ct);
    Task<TaskPreviewDiagnosticsSnapshot> ReadDiagnosticsAsync(TaskPreviewRun run, CancellationToken ct)
        => throw new NotSupportedException("Preview diagnostics are unavailable.");
    Task ClearDiagnosticsAsync(TaskPreviewRun run, CancellationToken ct)
        => throw new NotSupportedException("Preview diagnostics are unavailable.");
    Task<TaskPreviewDiagnostic> SelectDiagnosticAsync(TaskPreviewRun run, long sequence, CancellationToken ct)
        => throw new NotSupportedException("Preview diagnostics are unavailable.");
    Task StopAsync(TaskPreviewRun run, CancellationToken ct);
}

/// <summary>One desktop profile's task previews. Only explicit open dispatches a launch. Every read resolves the saved task again.</summary>
public sealed partial class TaskPreviewService : ITaskPreviewService
{
    private sealed class Entry(TaskPreviewRun run, string approvedPlan, CodingAppRuntime.PreviewProcess process, ITaskPreviewBrowser browser)
    {
        public TaskPreviewRun Run { get; } = run;
        public string ApprovedPlan { get; } = approvedPlan;
        public CodingAppRuntime.PreviewProcess Process { get; } = process;
        public ITaskPreviewBrowser Browser { get; } = browser;
        public TaskPreviewInputOwnership Control { get; } = new(run);
        public CancellationTokenSource Lifetime { get; } = new();
        public TaskPreviewViewport InputViewport { get; set; } = TaskPreviewViewport.Desktop;
        public TaskPreviewFrame? Frame;
        public byte[]? Digest;
    }

    private readonly IdeCompanionTasks _tasks;
    private readonly Func<CodingAppProject, string, Func<CancellationToken, Task>, CancellationToken, Task<CodingAppRuntime.PreviewProcess>> _launch;
    private readonly Func<ITaskPreviewBrowser> _browser;
    private readonly Func<bool> _computerEnabled;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Entry> _active = new();
    private bool _closed;

    public TaskPreviewService(CodingAppRuntime runtime, WorkspaceSessionCatalog sessions, SwarmCodeDataPaths paths, Func<bool> computerEnabled)
        : this(sessions, paths, computerEnabled, runtime.OpenPreviewAsync,
            () => ChromeComputerSession.CreateTaskPreview(Path.Combine(paths.RootDirectory, "task-preview-browser"))) { }

    internal TaskPreviewService(WorkspaceSessionCatalog sessions, SwarmCodeDataPaths paths, Func<bool> computerEnabled,
        Func<CodingAppProject, string, Func<CancellationToken, Task>, CancellationToken, Task<CodingAppRuntime.PreviewProcess>> launch,
        Func<ITaskPreviewBrowser> browser)
    {
        _tasks = new(sessions, paths, _ => null);
        _checks = new(new FileAppProcedureStore(paths));
        _computerEnabled = computerEnabled;
        _launch = launch;
        _browser = browser;
    }

    private async Task<TaskPreviewBinding> BindAsync(string taskId, string root, CancellationToken ct)
    {
        var identity = TaskCreationIdentity.Capture(root);
        var task = await _tasks.FindAsync(root, taskId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The saved task does not match this checkout.");
        if (TaskCreationIdentity.Capture(task.WorkingRoot) != identity)
            throw new InvalidOperationException("The task checkout changed.");
        return new(_tasks.ProfileId, task.Id, task.BindingId, task.WorkingRoot, identity);
    }

    public async Task<TaskPreviewPlan> ReviewAsync(string taskId, string workingRoot, CancellationToken ct)
    {
        var binding = await BindAsync(taskId, workingRoot, ct).ConfigureAwait(false);
        var plan = CodingAppLaunchFile.Read(binding.WorkingRoot);
        if (plan is not null && plan.ReadyWhen != "http") throw new InvalidOperationException("The task launch plan needs an HTTP preview address.");
        return new(binding, plan is null ? null : JsonSerializer.Serialize(plan, CodingAppLaunchFile.Json));
    }

    public async Task<TaskPreviewRun> OpenAsync(TaskPreviewPlan plan, Func<CancellationToken, Task> authorize, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            var binding = plan.Binding;
            async Task Authorize(CancellationToken token)
            {
                if (!_computerEnabled()) throw new InvalidOperationException("Enable browser access to open a preview.");
                if (await ReviewAsync(binding.TaskId, binding.WorkingRoot, token).ConfigureAwait(false) != plan)
                    throw new InvalidOperationException("The task or launch plan changed. Review it again.");
                await authorize(token).ConfigureAwait(false);
            }
            if (plan.ApprovedPlan is null) throw new InvalidOperationException("Set up an HTTP launch plan in this task first.");
            await Authorize(ct).ConfigureAwait(false);
            if (_active.TryGetValue(binding.TaskId, out var running))
            {
                if (binding != running.Run.Binding) throw new InvalidOperationException("A different checkout owns this task preview.");
                if (plan.ApprovedPlan != running.ApprovedPlan)
                    throw new InvalidOperationException("The launch command changed. Stop the running preview before launching the reviewed command.");
                await CheckLiveAsync(running, ct).ConfigureAwait(false);
                return running.Run;
            }
            if (_active.Count >= 8) throw new InvalidOperationException("Stop an open preview before opening another.");
            // FileAppProcedureStore leases GUID-form keys across processes. Derive a separate stable key per checked binding.
            var identity = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(binding));
            var project = new CodingAppProject(new Guid(identity.AsSpan(0,16)).ToString("N"), "Task preview", "", binding.WorkingRoot, DateTime.UnixEpoch);
            var process = await _launch(project, plan.ApprovedPlan, Authorize, ct).ConfigureAwait(false);
            ITaskPreviewBrowser? browser = null;
            try
            {
                process.Check();
                browser = _browser();
                var target = await browser.OpenAsync(process.Url, ct).ConfigureAwait(false);
                var run = new TaskPreviewRun(binding, process.Invocation, process.ProcessId, process.ProcessStartedUtc,
                    process.Url.GetLeftPart(UriPartial.Authority), target)
                { ListenerId = process.ListenerId, ListenerStartedUtc = process.ListenerStartedUtc };
                var entry = new Entry(run, plan.ApprovedPlan, process, browser);
                await CheckLiveAsync(entry, ct).ConfigureAwait(false);
                if (!_active.TryAdd(binding.TaskId, entry)) throw new InvalidOperationException("A task preview is already open.");
                _ = WatchAsync(entry);
                return run;
            }
            catch
            {
                try { if (browser is not null) await browser.DisposeAsync().ConfigureAwait(false); }
                finally { await process.StopAsync().ConfigureAwait(false); }
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    private async Task CheckLiveAsync(Entry entry, CancellationToken ct)
    {
        var run = entry.Run;
        if (!_computerEnabled() || await BindAsync(run.Binding.TaskId, run.Binding.WorkingRoot, ct).ConfigureAwait(false) != run.Binding)
            throw new InvalidOperationException("The preview no longer has access to this task checkout.");
        entry.Process.Check();
        await entry.Browser.CheckAsync(run, ct).ConfigureAwait(false);
        entry.Process.Check();
    }

    private Entry Require(TaskPreviewRun run) => _active.TryGetValue(run.Binding.TaskId, out var entry) && entry.Run == run
        ? entry : throw new InvalidOperationException("This preview run is no longer active.");

    public async Task<TaskPreviewRun?> CurrentAsync(TaskPreviewBinding binding, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_active.TryGetValue(binding.TaskId, out var entry) || entry.Run.Binding != binding) return null;
            await CheckLiveAsync(entry, ct).ConfigureAwait(false);
            return entry.Run;
        }
        finally { _gate.Release(); }
    }

    public async Task<TaskPreviewFrame> CaptureAsync(TaskPreviewRun run, TaskPreviewViewport viewport, TaskPreviewPoint? point, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var entry = Require(run);
            await CheckLiveAsync(entry, ct).ConfigureAwait(false);
            if (point is not null && (entry.Frame?.ObservationId != point.ObservationId || entry.Frame.Viewport != viewport))
                throw new InvalidOperationException("Refresh the preview and select the element again.");
            var frame = await entry.Browser.CaptureAsync(run, viewport, point, entry.Frame, ct).ConfigureAwait(false);
            await CheckLiveAsync(entry, ct).ConfigureAwait(false);
            entry.Frame = frame;
            entry.InputViewport = viewport;
            entry.Digest = SHA256.HashData(frame.Png);
            return frame;
        }
        finally { _gate.Release(); }
    }

    public async Task ValidateAsync(TaskPreviewFrame frame, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var entry = Require(frame.Run);
            if (entry.Frame != frame || entry.Digest is null || !SHA256.HashData(frame.Png).AsSpan().SequenceEqual(entry.Digest))
                throw new InvalidOperationException("The preview capture changed. Refresh before attaching it.");
            await CheckLiveAsync(entry, ct).ConfigureAwait(false);
            await entry.Browser.CheckObservationAsync(frame, ct).ConfigureAwait(false);
            if (await BindAsync(frame.Run.Binding.TaskId, frame.Run.Binding.WorkingRoot, ct).ConfigureAwait(false) != frame.Run.Binding)
                throw new InvalidOperationException("The preview task checkout changed.");
            entry.Process.Check();
        }
        finally { _gate.Release(); }
    }

    private async Task WatchAsync(Entry entry)
    {
        while (true)
        {
            await Task.WhenAny(entry.Process.Completion, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_active.GetValueOrDefault(entry.Run.Binding.TaskId) != entry) return;
                if (!entry.Process.Completion.IsCompleted)
                {
                    try { await CheckLiveAsync(entry, CancellationToken.None).ConfigureAwait(false); continue; }
                    catch { /* Lost target, listener or checkout: retire exactly this run. */ }
                }
                await CloseAsync(entry).ConfigureAwait(false);
                return;
            }
            finally { _gate.Release(); }
        }
    }

    private async Task CloseAsync(Entry entry)
    {
        _active.TryRemove(entry.Run.Binding.TaskId, out _);
        var drained = entry.Control.Close();
        try
        {
            await entry.Lifetime.CancelAsync().ConfigureAwait(false);
            await drained.ConfigureAwait(false);
        }
        finally
        {
            try { await entry.Browser.DisposeAsync().ConfigureAwait(false); }
            finally { entry.Lifetime.Dispose(); await entry.Process.StopAsync().ConfigureAwait(false); }
        }
    }

    public async Task StopAsync(TaskPreviewRun run, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { if (_active.ContainsKey(run.Binding.TaskId)) await CloseAsync(Require(run)).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _closed = true;
            await Task.WhenAll(_active.Values.ToArray().Select(CloseAsync)).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
