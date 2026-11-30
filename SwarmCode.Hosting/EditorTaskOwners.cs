using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Coding;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace SwarmCode.Hosting;

/// <summary>Desktop-owned executors bound to the exact checkout selected in the editor. No global workspace switch.</summary>
public sealed class EditorTaskOwners(SwarmCodeDataPaths paths, Func<string, IConfiguration> configuration, string? discoveryDirectory = null,
    RuntimeWorkAdmission? work = null, Action<IServiceCollection>? configureDesktop = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, (WorkspaceHost Host, ConversationRunner Runner, BackgroundShellManager? Shells)> _owners = new();
    // Retain exact bindings across a failed endpoint publication. A subsequent apply can restore the saved owner.
    private sealed record Requested(IdeCompanionTask Task, ConversationRunner.EditorHookSession? Hooks = null);
    private readonly ConcurrentDictionary<string, Requested> _requested = new();
    private bool _disposed;
    public event Action? OwnerPublished;

    public ConversationRunner? Find(string id) => _owners.TryGetValue(id, out var entry) ? entry.Runner : null;
    public bool HasOwners => !_requested.IsEmpty;
    public bool HasActiveOrQueuedWork => _owners.Values.Any(owner => owner.Runner.HasActiveOrQueuedWork
        || owner.Shells is { RunningCount: > 0 });

    public async Task OpenAsync(IdeCompanionTask task, Func<string, ConversationRunner?> existing, CancellationToken ct)
    {
        using var opening = work is null ? null : await work.EnterAsync(ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_requested.Count >= 16 && !_requested.ContainsKey(task.Id)) throw new InvalidOperationException("Restart Talavine Code to release idle editor task owners.");
            if ((Find(task.Id) ?? existing(task.Id)) is { } live)
            {
                await live.PublishDesktopControlAsync(ct, discoveryDirectory).ConfigureAwait(false);
                if (!live.HasPublishedDesktopControl) throw new InvalidOperationException("The task owner is unavailable.");
                _requested.TryAdd(task.Id, new(task));
                return;
            }
            var requested = _requested.GetValueOrDefault(task.Id) ?? new(task);
            if (requested.Task.BindingId != task.BindingId) throw new InvalidOperationException("The editor task changed checkout.");
            var host = await PrepareAsync(task, ct).ConfigureAwait(false);
            try { await PublishAsync(requested, host, ct).ConfigureAwait(false); }
            catch { await host.DisposeAsync().ConfigureAwait(false); throw; }
            _requested[task.Id] = requested;
        }
        finally { _gate.Release(); }
        OwnerPublished?.Invoke();
    }

    private async Task<WorkspaceHost> PrepareAsync(IdeCompanionTask task, CancellationToken ct)
    {
        var host = await HeadlessTaskHost.PrepareWorkspaceAsync(paths, task, configuration(task.WorkingRoot), ct, services =>
        {
            configureDesktop?.Invoke(services);
            if (work is not null) services.AddSingleton(work);
        }).ConfigureAwait(false);
        try
        {
            await host.StartAsync(ct).ConfigureAwait(false);
            await host.DiscoverLocalModelsAsync(ct).ConfigureAwait(false);
            return host;
        }
        catch { await host.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private async Task PublishAsync(Requested requested, WorkspaceHost host, CancellationToken ct)
    {
        var task = requested.Task;
        var runner = host.OpenControlledSession(task.Id);
        try
        {
            HeadlessTaskHost.SetRunner(host, runner);
            await runner.LoadHistoryAsync(ct).ConfigureAwait(false);
            runner.RestoreEditorHookSession(requested.Hooks);
            var busy = runner.HasActiveOrQueuedWork ? 1 : 0;
            runner.Changed += () =>
            {
                var now = runner.HasActiveOrQueuedWork ? 1 : 0;
                if (Interlocked.Exchange(ref busy, now) != now) work?.NotifyActivity();
            };
            var shells = host.Services.GetService<BackgroundShellManager>();
            await runner.PublishDesktopControlAsync(ct, discoveryDirectory).ConfigureAwait(false);
            if (!runner.HasPublishedDesktopControl) throw new InvalidOperationException("The task owner could not publish its controls.");
            _owners[task.Id] = (host, runner, shells);
        }
        catch
        {
            runner.RetireEditorRuntime();
            await runner.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task ReloadAsync(RuntimeWorkAdmission.ChangeLease change, Func<Action<ConversationRunner>, Task> retireForeground, CancellationToken ct)
    {
        if (work is null || !change.IsCommittedFor(work)) throw new InvalidOperationException("Reload editor owners under the desktop's idle settings change.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var staged = new Dictionary<string, WorkspaceHost>();
        var published = false;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (var requested in _requested.Values)
                staged.Add(requested.Task.Id, await PrepareAsync(requested.Task, ct).ConfigureAwait(false));
            // The foreground may have served a previously created editor task. Release its runner under
            // the same admission before reacquiring that identity and publishing the fresh endpoint.
            await retireForeground(RetireForSettings).ConfigureAwait(false);
            foreach (var requested in _requested.Values)
            {
                var task = requested.Task;
                await CloseUnderGateAsync(task.Id, reloading: true).ConfigureAwait(false);
                await PublishAsync(_requested[task.Id], staged[task.Id], ct).ConfigureAwait(false);
                staged.Remove(task.Id);
                published = true;
            }
        }
        finally
        {
            try { await Task.WhenAll(staged.Values.Select(host => host.DisposeAsync().AsTask())).ConfigureAwait(false); }
            finally
            {
                _gate.Release();
                if (published) OwnerPublished?.Invoke();
            }
        }
    }

    private void RetireForSettings(ConversationRunner runner)
    {
        if (_requested.TryGetValue(runner.ConversationId, out var requested))
            _requested[runner.ConversationId] = requested with { Hooks = runner.RetireEditorRuntime() };
        else runner.Dispose();
    }

    public async Task CloseAsync(string id)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _requested.TryRemove(id, out _); await CloseUnderGateAsync(id).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task CloseUnderGateAsync(string id, bool reloading = false)
    {
        if (!_owners.TryRemove(id, out var owner)) return;
        try
        {
            if (reloading) RetireForSettings(owner.Runner);
            await owner.Runner.DisposeAsync().ConfigureAwait(false);
        }
        finally { await owner.Host.DisposeAsync().ConfigureAwait(false); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            _requested.Clear();
            foreach (var id in _owners.Keys) await CloseUnderGateAsync(id).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
