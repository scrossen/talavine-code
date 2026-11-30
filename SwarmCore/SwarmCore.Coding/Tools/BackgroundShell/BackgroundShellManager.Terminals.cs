using System.Diagnostics;
using Microsoft.Extensions.Logging;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Missions;
using SwarmCore.Coding.Native;

namespace SwarmCore.Coding.Tools.BackgroundShell;

public sealed partial class BackgroundShellManager
{
    public async Task<BackgroundShellInfo> StartTerminalAsync(TaskCommandBinding binding, int columns, int rows,
        Func<CancellationToken, Task> validateSuspended, Action<Action> resumeWhileOwned, CancellationToken ct)
    {
        RequireOwner(binding.TaskId);
        if (MissionPrimitiveFence.IsMission) throw new InvalidOperationException("Mission work cannot open a user terminal.");
        WindowsPseudoConsole.CheckSize(columns, rows);
        using var admission = _work is null ? null : await _work.EnterAsync(ct).ConfigureAwait(false);
        var options = Options;
        var shell = new Shell(this, NewId(16), binding.TaskId, BackgroundShellKind.UserTerminal, "Command Prompt", "cmd.exe /d",
            binding.WorkingDirectory, options) { Binding = binding };
        Reserve(shell, options);
        try
        {
            try
            {
                var start = new ProcessStartInfo("cmd.exe", "/d") { WorkingDirectory = binding.WorkingDirectory };
                PlatformShell.RemoveParentSdkOverrides(start);
                start.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                start.Environment.Remove("SWARMCODE_SUPERVISOR_TOKEN");
                start.Environment.Remove("SWARMCODE_SUPERVISOR_RESTART");
                start.Environment.Remove(HostToolBridgeBroker.AttemptEnvironmentVariable);
                start.Environment.Remove(HostToolBridgeBroker.PipeEnvironmentVariable);
                start.Environment.Remove(NativeLaneSupport.ConversationEnvironmentVariable);
                shell.Terminal = await Task.Run(() => WindowsPseudoConsole.CreateSuspended(start,
                    _ownership?.Key(binding.TaskId) ?? "coding-background-shell", columns, rows, shell.AppendTerminal, _logger), ct)
                    .ConfigureAwait(false);
            }
            finally { shell.TerminalRegistered!.TrySetResult(); }
            await validateSuspended(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            resumeWhileOwned(shell.ResumeTerminal);
            Raise(new(binding.TaskId, shell.Id, BackgroundShellChangeKind.Started));
            Prune(binding.TaskId, options.RetainFinishedPerConversation);
            return shell.Info();
        }
        catch
        {
            // Rollback remains owned even when verification takes longer than a caller can wait.
            var rollback = RemoveAfterRollbackAsync();
            await Task.WhenAny(rollback, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
            throw;
        }

        async Task RemoveAfterRollbackAsync()
        {
            await shell.EndTerminal(BackgroundShellStatus.Stopped, out _).ConfigureAwait(false);
            bool removed;
            lock (_gate) removed = _shells.Remove(shell.Id);
            if (removed) Raise(new(binding.TaskId, shell.Id, BackgroundShellChangeKind.Removed));
        }
    }

    public IReadOnlyList<BackgroundShellInfo> ListTerminals(TaskCommandBinding binding)
    {
        lock (_gate) return _shells.Values.Where(s => s.Binding == binding).Select(s => s.Info())
            .OrderByDescending(s => s.IsRunning).ThenByDescending(s => s.StartedUtc).ToList();
    }

    public IReadOnlyList<(TaskCommandBinding Binding, BackgroundShellInfo Info)> ListTerminals(string owner, Guid generation)
    {
        lock (_gate) return _shells.Values.Where(s => s.Owner == owner && s.Binding?.OwnerGeneration == generation)
            .Select(s => (s.Binding!, Info: s.Info())).OrderByDescending(s => s.Info.IsRunning)
            .ThenByDescending(s => s.Info.StartedUtc).ToList();
    }

    private Shell FindTerminal(TaskCommandBinding binding, string id)
    {
        lock (_gate)
        {
            if (_shells.TryGetValue(id, out var shell) && shell.Kind == BackgroundShellKind.UserTerminal && shell.Binding == binding)
                return shell;
        }
        throw new InvalidOperationException("This terminal does not belong to the current task checkout and owner.");
    }

    public TaskTerminalOutput ReadTerminal(TaskCommandBinding binding, string id, long cursor)
        => FindTerminal(binding, id).ReadTerminal(cursor);

    public Task WriteTerminalAsync(TaskCommandBinding binding, string id, byte[] data, CancellationToken ct)
        => FindTerminal(binding, id).ActiveTerminal().WriteAsync(data, ct);

    public Task ResizeTerminalAsync(TaskCommandBinding binding, string id, int columns, int rows, CancellationToken ct)
        => Task.Run(() => FindTerminal(binding, id).ActiveTerminal().Resize(columns, rows), ct);

    public async Task<BackgroundShellInfo> StopTerminalAsync(TaskCommandBinding binding, string id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var shell = FindTerminal(binding, id);
        var completion = shell.EndTerminal(BackgroundShellStatus.Stopped, out _);
        // Timing out the view's wait never cancels containment. The same completion serves
        // repeated Stop and the task owner's mandatory shutdown join.
        try { await completion.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false); }
        catch (TimeoutException) { }
        return shell.Info();
    }

    public bool RemoveTerminal(TaskCommandBinding binding, string id) => Forget(FindTerminal(binding, id));

    private sealed partial class Shell
    {
        public TaskCommandBinding? Binding { get; init; }
        public WindowsPseudoConsole? Terminal { get; set; }
        public TaskCompletionSource? TerminalRegistered { get; } = kind == BackgroundShellKind.UserTerminal
            ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        private readonly byte[]? _history = kind == BackgroundShellKind.UserTerminal ? new byte[256 * 1024] : null;
        private long _bytes;
        private bool _resumed;

        public void ResumeTerminal()
        {
            lock (Gate)
            {
                if (_ending is not null || Terminal is null) throw new InvalidOperationException("The terminal closed during startup.");
                var process = Terminal.Process;
                process.EnableRaisingEvents = true;
                process.Exited += (_, _) => Task.Run(() =>
                {
                    lock (Gate)
                    {
                        if (_ending is not null) return;
                        _exitCode = process.ExitCode;
                    }
                    EndTerminal(BackgroundShellStatus.Exited, out _);
                });
                Terminal.Resume();
                _resumed = true;
            }
        }

        public Task EndTerminal(BackgroundShellStatus reason, out bool started)
        {
            TaskCompletionSource completion;
            lock (Gate)
            {
                started = _ending is null;
                if (!started) return _ending!.Task;
                completion = _ending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _status = BackgroundShellStatus.CleanupPending;
            }
            _ = Task.Run(async () =>
            {
                await TerminalRegistered!.Task.ConfigureAwait(false);
                var retry = TimeSpan.FromMilliseconds(100);
                var logged = false;
                while (true)
                {
                    try { Terminal?.Dispose(); break; }
                    catch (Exception)
                    {
                        if (!logged) manager._logger.LogWarning("Still verifying process cleanup for terminal {ShellId}", Id);
                        logged = true;
                        await Task.Delay(retry).ConfigureAwait(false);
                        retry = TimeSpan.FromMilliseconds(Math.Min(2000, retry.TotalMilliseconds * 2));
                    }
                }
                lock (Gate)
                {
                    _status = reason;
                    _ended = DateTime.UtcNow;
                    Pulse();
                }
                completion.TrySetResult();
                manager.Raise(new(Owner, Id, reason == BackgroundShellStatus.Exited ? BackgroundShellChangeKind.Exited : BackgroundShellChangeKind.Stopped));
            });
            manager.Raise(new(Owner, Id, BackgroundShellChangeKind.CleanupPending));
            return completion.Task;
        }

        public WindowsPseudoConsole ActiveTerminal()
        {
            lock (Gate) return _ending is null && _resumed ? Terminal! : throw new InvalidOperationException("This terminal is not running.");
        }

        public void AppendTerminal(byte[] bytes, int count)
        {
            lock (Gate)
            {
                var ring = _history!;
                var pos = (int)(_bytes % ring.Length);
                var first = Math.Min(count, ring.Length - pos);
                bytes.AsSpan(0, first).CopyTo(ring.AsSpan(pos));
                bytes.AsSpan(first, count - first).CopyTo(ring);
                _bytes += count;
            }
            NotifyOutput();
        }

        public TaskTerminalOutput ReadTerminal(long cursor)
        {
            lock (Gate)
            {
                if (cursor < 0 || cursor > _bytes) throw new ArgumentOutOfRangeException(nameof(cursor));
                var ring = _history!;
                var from = Math.Max(cursor, _bytes - ring.Length);
                var bytes = new byte[(int)Math.Min(_bytes - from, 32768)];
                var pos = (int)(from % ring.Length);
                var first = Math.Min(bytes.Length, ring.Length - pos);
                ring.AsSpan(pos, first).CopyTo(bytes);
                ring.AsSpan(0, bytes.Length - first).CopyTo(bytes.AsSpan(first));
                var next = from + bytes.Length;
                return new(bytes, next, from - cursor, next < _bytes, _bytes);
            }
        }
    }
}
