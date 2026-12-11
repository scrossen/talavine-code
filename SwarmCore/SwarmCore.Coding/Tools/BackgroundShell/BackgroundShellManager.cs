using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Missions;
using SwarmCore.Services.Abstractions;

namespace SwarmCore.Coding.Tools.BackgroundShell;

public enum BackgroundShellStatus
{
    Running,
    /// <summary>The process ended on its own; <see cref="BackgroundShellInfo.ExitCode"/> is set.</summary>
    Exited,
    /// <summary>Stopped by the conversation, the person, session deletion, or host shutdown (process tree killed).</summary>
    Stopped,
    /// <summary>Input is closed. The owner is still verifying terminal cleanup.</summary>
    CleanupPending,
}

/// <summary>A background shell as callers see it. <see cref="Command"/> keeps <c>{{secret:name}}</c> references unexpanded.</summary>
public sealed record BackgroundShellInfo(
    string Id, string Owner, string Name, string Command, string WorkingDirectory, BackgroundShellStatus Status,
    int? ExitCode, DateTime StartedUtc, DateTime? EndedUtc, long OutputCharacters)
{
    public BackgroundShellKind Kind { get; init; } = BackgroundShellKind.Agent;
    public bool OutputIncomplete { get; init; }
    public string? ProjectCommandResult { get; init; }
    public Guid? ProjectInvocation { get; init; }
    public SwarmCore.Coding.Routing.CodingTestEvidence? TestEvidence { get; init; }
    public bool IsRunning => Status == BackgroundShellStatus.Running;
}

/// <summary>One output read: new output since the conversation's last read (bounded), and why the read returned.</summary>
public sealed record BackgroundShellRead(BackgroundShellInfo Shell, string Output, long OmittedCharacters, bool PatternMatched, bool TimedOut);

public enum BackgroundShellChangeKind { Started, Output, Exited, Stopped, Removed, CleanupPending }

/// <summary>Raised on a background thread. <see cref="BackgroundShellChangeKind.Output"/> is coalesced (at most a few per second per shell).</summary>
public sealed record BackgroundShellChange(string Owner, string ShellId, BackgroundShellChangeKind Kind);

/// <summary>
/// Long-running shell commands a conversation starts and keeps working beside (dev servers, watchers, long builds).
/// Host-neutral: the owner is the trusted conversation id the caller supplies (never model input), and a conversation
/// sees and stops only its own shells. Output from stdout and stderr is merged into a bounded head+tail buffer with
/// resolved <c>{{secret:name}}</c> values scrubbed before buffering, so neither the model nor a host UI sees them.
/// <para>
/// Not durable: shells live only as long as this manager. Disposing it (the workspace container) kills every process
/// tree, and a host restart never resumes or reruns a command; the conversation starts it again if it still needs it.
/// </para>
/// </summary>
public sealed partial class BackgroundShellManager : IDisposable, IAsyncDisposable
{
    private static readonly TimeSpan OutputNotifyDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan ExitDrainWait = TimeSpan.FromSeconds(1);
    private const int MaxCommandLength = 32 * 1024;
    private const int MaxNameLength = 80;

    private readonly Func<BackgroundShellOptions> _options;
    private readonly Func<ICredentialStore?> _credentials;
    private readonly ILogger _logger;
    private readonly RuntimeWorkAdmission? _work;
    private readonly BackgroundShellOwnership? _ownership;
    private readonly object _gate = new();
    private readonly Dictionary<string, Shell> _shells = new(StringComparer.Ordinal);
    private bool _disposed;

    public BackgroundShellManager(Func<BackgroundShellOptions> options, Func<ICredentialStore?>? credentials = null, ILogger<BackgroundShellManager>? logger = null,
        RuntimeWorkAdmission? work = null, BackgroundShellOwnership? ownership = null)
    {
        _options = options;
        _credentials = credentials ?? (() => null);
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _work = work;
        _ownership = ownership;
    }

    /// <summary>Started, exited, stopped, removed, and (coalesced) new output. Raised on a background thread.</summary>
    public event Action<BackgroundShellChange>? Changed;

    private BackgroundShellOptions Options => _options().Normalized();

    /// <summary>
    /// Starts <paramref name="command"/> through the platform shell in <paramref name="workingDirectory"/> (already resolved
    /// and fenced by the caller) and returns at once. Stdin is closed.
    /// </summary>
    public Task<BackgroundShellInfo> StartAsync(string owner, string command, string workingDirectory, string? name = null, CancellationToken ct = default)
        => StartCoreAsync(owner, command, workingDirectory, name, BackgroundShellKind.Agent, null, ct);

    public Task<BackgroundShellInfo> StartProcessAsync(
        string owner,
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        string? name = null,
        IReadOnlySet<string>? allowedSecrets = null,
        CancellationToken ct = default)
        => StartProcessCoreAsync(owner, executable, arguments, workingDirectory, name, allowedSecrets, ct);

    public Task<BackgroundShellInfo> StartUserAsync(string owner, string command, string workingDirectory,
        Func<CancellationToken, Task> validateBeforeLaunch, CancellationToken ct = default)
        => StartCoreAsync(owner, command, workingDirectory, null, BackgroundShellKind.User, validateBeforeLaunch, ct);

    public void CheckContainment()
    {
        if (_ownership is not null) BackgroundShellOwnership.RequireProcessTreeContainment(BackgroundShellOwnership.IsProcessTreeContainmentSupported);
    }

    private async Task<BackgroundShellInfo> StartCoreAsync(string owner, string command, string workingDirectory, string? name,
        BackgroundShellKind kind, Func<CancellationToken, Task>? validateBeforeLaunch, CancellationToken ct)
    {
        using var admission = _work is null ? null : await _work.EnterAsync(ct).ConfigureAwait(false);
        RequireOwner(owner);
        CheckContainment();
        if (string.IsNullOrWhiteSpace(command)) throw new ArgumentException("command is required.");
        if (command.Length > MaxCommandLength || command.Contains('\0')) throw new ArgumentException("command is too long or contains a NUL character.");
        if (!Directory.Exists(workingDirectory)) throw new ArgumentException($"Working directory does not exist: {workingDirectory}");
        if (MissionPrimitiveFence.IsMission)
            throw new InvalidOperationException("Background shells are not available to mission work; use shell.exec with a timeout.");

        var options = Options;
        var shell = new Shell(this, NewId(), owner, kind, Label(name, command), command.Trim(), workingDirectory, options);
        Reserve(shell, options);

        try
        {
            var secrets = new ShellSecretReferences(_credentials());
            var expanded = await secrets.ExpandAsync(command, ct).ConfigureAwait(false) ?? command;
            await secrets.ThrowIfMissingAsync(ct).ConfigureAwait(false);
            var start = new ProcessStartInfo
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true, // a child that prompts must not block on the host terminal
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            // Hold the child at stdin until its process-tree containment (Windows kill-on-close job
            // or Darwin isolated process group + exact marker) is attached and re-validated.
            var isWindows = OperatingSystem.IsWindows();
            var isApple = OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst();
            var gated = isWindows || isApple;
            var guardedCommand = isWindows
                ? "set /p SWARMCODE_BACKGROUND_START= >nul || exit /b 125 & " + expanded
                : isApple
                    ? "IFS= read -r _swarmcode_start || exit 125; " + expanded
                    : expanded;
            PlatformShell.SetCommand(start, guardedCommand);
            PlatformShell.UseVerbatimCommandLine(start); // missions are refused above
            if (isWindows) start.Arguments = "/d " + start.Arguments; // no AutoRun command before containment
            PlatformShell.RemoveParentSdkOverrides(start);
            if (validateBeforeLaunch is not null) await validateBeforeLaunch(ct).ConfigureAwait(false);
            var process = await Task.Run(async () =>
            {
                var child = ChildProcessLauncher.Start(start, isolateProcessGroup: isApple);
                ChildProcessLifetimeContainment? containment = null;
                Process? diagnostics = null;
                try
                {
                    if (gated)
                    {
                        diagnostics = child.AttachDiagnosticsProcess()
                            ?? throw new InvalidOperationException("Could not inspect the background shell for containment.");
                        containment = ChildProcessLifetimeContainment.Attach(
                            diagnostics,
                            _ownership?.Key(owner) ?? "coding-background-shell",
                            _logger,
                            unixProcessGroupId: isApple ? child.Id : null);
                        // The shell has now acquired its actual working directory while still
                        // blocked on stdin. A replacement queued after preflight must never execute.
                        if (validateBeforeLaunch is not null) await validateBeforeLaunch(ct).ConfigureAwait(false);
                    }
                    shell.OwnContainment(containment, diagnostics);
                    containment = null;
                    diagnostics = null;
                    if (gated)
                    {
                        child.StandardInput.WriteLine("start");
                        child.StandardInput.Flush();
                    }
                    return child;
                }
                catch
                {
                    shell.Stop();
                    containment?.Dispose();
                    diagnostics?.Dispose();
                    try { child.Kill(entireProcessTree: true); } catch { }
                    child.Dispose();
                    throw;
                }
            }, ct).ConfigureAwait(false);
            shell.Attach(process, secrets);
        }
        catch
        {
            lock (_gate) _shells.Remove(shell.Id);
            Raise(new(owner, shell.Id, BackgroundShellChangeKind.Removed));
            throw;
        }

        bool killNow;
        lock (_gate) killNow = _disposed;
        if (killNow) { shell.Stop(); throw new ObjectDisposedException(nameof(BackgroundShellManager)); }
        _logger.LogInformation("Background shell {ShellId} started for {Owner} in {Directory}", shell.Id, owner, workingDirectory);
        Raise(new(owner, shell.Id, BackgroundShellChangeKind.Started));
        Prune(owner, options.RetainFinishedPerConversation);
        return shell.Info();
    }

    private async Task<BackgroundShellInfo> StartProcessCoreAsync(
        string owner,
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        string? name,
        IReadOnlySet<string>? allowedSecrets,
        CancellationToken ct)
    {
        using var admission = _work is null ? null : await _work.EnterAsync(ct).ConfigureAwait(false);
        RequireOwner(owner);
        CheckContainment();
        if (string.IsNullOrWhiteSpace(executable)) throw new ArgumentException("executable is required.");
        if (executable.Length > MaxCommandLength || executable.Contains('\0')) throw new ArgumentException("executable is too long or contains a NUL character.");
        ArgumentNullException.ThrowIfNull(arguments);
        var displayCommand = SwarmCore.Coding.Actions.CodingActionShell.QuoteCommandLine(executable, arguments);
        if (displayCommand.Length > MaxCommandLength) throw new ArgumentException("command is too long.");
        foreach (var arg in arguments)
        {
            if (arg is null || arg.Contains('\0'))
                throw new ArgumentException("argument cannot be null or contain a NUL character.");
        }
        if (!Directory.Exists(workingDirectory)) throw new ArgumentException($"Working directory does not exist: {workingDirectory}");
        if (MissionPrimitiveFence.IsMission)
            throw new InvalidOperationException("Background shells are not available to mission work; use shell.exec with a timeout.");

        var options = Options;
        var shell = new Shell(this, NewId(), owner, BackgroundShellKind.Agent, Label(name, displayCommand), displayCommand, workingDirectory, options);
        Reserve(shell, options);

        try
        {
            var rawStore = _credentials();
            var filteredStore = rawStore is not null && allowedSecrets is not null
                ? new FilteredCredentialStore(rawStore, allowedSecrets)
                : rawStore;
            var secrets = new ShellSecretReferences(filteredStore);
            var expandedArgs = new string[arguments.Count];
            for (var i = 0; i < arguments.Count; i++)
                expandedArgs[i] = await secrets.ExpandAsync(arguments[i], ct).ConfigureAwait(false) ?? arguments[i];
            await secrets.ThrowIfMissingAsync(ct).ConfigureAwait(false);

            var start = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in expandedArgs)
                start.ArgumentList.Add(arg);
            PlatformShell.RemoveParentSdkOverrides(start);

            var process = await Task.Run(() =>
            {
                var child = ChildProcessLauncher.Start(start);
                ChildProcessLifetimeContainment? containment = null;
                Process? diagnostics = null;
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        diagnostics = child.AttachDiagnosticsProcess()
                            ?? throw new InvalidOperationException("Could not inspect the background process for containment.");
                        containment = ChildProcessLifetimeContainment.Attach(diagnostics, _ownership?.Key(owner) ?? "coding-background-shell", _logger);
                    }
                    shell.OwnContainment(containment, diagnostics);
                    containment = null;
                    diagnostics = null;
                    return child;
                }
                catch
                {
                    shell.Stop();
                    containment?.Dispose();
                    diagnostics?.Dispose();
                    try { child.Kill(entireProcessTree: true); } catch { }
                    child.Dispose();
                    throw;
                }
            }, ct).ConfigureAwait(false);
            shell.Attach(process, secrets);
        }
        catch
        {
            lock (_gate) _shells.Remove(shell.Id);
            Raise(new(owner, shell.Id, BackgroundShellChangeKind.Removed));
            throw;
        }

        bool killNow;
        lock (_gate) killNow = _disposed;
        if (killNow) { shell.Stop(); throw new ObjectDisposedException(nameof(BackgroundShellManager)); }
        _logger.LogInformation("Background process {ShellId} started for {Owner} in {Directory}", shell.Id, owner, workingDirectory);
        Raise(new(owner, shell.Id, BackgroundShellChangeKind.Started));
        Prune(owner, options.RetainFinishedPerConversation);
        return shell.Info();
    }

    private sealed class FilteredCredentialStore(ICredentialStore inner, IReadOnlySet<string> allowed) : ICredentialStore
    {
        private bool IsAllowed(string name) => allowed.Contains(name);
        public Task SetAsync(string name, string secret, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<string?> GetAsync(string name, CancellationToken ct = default)
            => IsAllowed(name) ? inner.GetAsync(name, ct) : Task.FromResult<string?>(null);
        public Task<bool> HasAsync(string name, CancellationToken ct = default)
            => IsAllowed(name) ? inner.HasAsync(name, ct) : Task.FromResult(false);
        public Task DeleteAsync(string name, CancellationToken ct = default)
            => throw new NotSupportedException();
        public async Task<IReadOnlyList<string>> ListNamesAsync(CancellationToken ct = default)
        {
            var all = await inner.ListNamesAsync(ct).ConfigureAwait(false);
            return all.Where(IsAllowed).ToArray();
        }
    }

    /// <summary>
    /// Reads output the conversation has not read yet (bounded; long output keeps head and tail). With
    /// <paramref name="waitForPattern"/> (a regular expression) it waits until new output matches, the process ends, or the
    /// wait runs out; with only <paramref name="waitSeconds"/> it waits until the process ends or the wait runs out.
    /// Waits are capped by <see cref="BackgroundShellOptions.MaxWaitSeconds"/>.
    /// </summary>
    public async Task<BackgroundShellRead> ReadAsync(string owner, string id, string? waitForPattern = null, int? waitSeconds = null, CancellationToken ct = default)
    {
        var shell = Find(owner, id);
        var options = Options;
        Regex? pattern = null;
        if (!string.IsNullOrEmpty(waitForPattern))
        {
            try { pattern = new Regex(waitForPattern, RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)); }
            catch (ArgumentException ex) { throw new ArgumentException($"waitForPattern is not a valid regular expression: {ex.Message}"); }
        }
        var seconds = waitSeconds is { } requested ? Math.Max(0, requested) : pattern is not null ? options.DefaultPatternWaitSeconds : 0;
        var wait = TimeSpan.FromSeconds(Math.Min(seconds, options.MaxWaitSeconds));
        var deadline = DateTime.UtcNow + wait;

        var matched = false;
        while (true)
        {
            Task signal;
            lock (shell.Gate)
            {
                if (pattern is not null && shell.ScanForPattern(pattern)) matched = true;
                signal = shell.Signal;
            }
            if (matched || wait <= TimeSpan.Zero) break;
            if (!shell.IsRunning)
            {
                // Output can still be in flight when the exit is observed; give the pipes a moment to drain once.
                await shell.WaitForDrainAsync(ExitDrainWait, ct).ConfigureAwait(false);
                lock (shell.Gate) { if (pattern is not null && shell.ScanForPattern(pattern)) matched = true; }
                break;
            }
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) break;
            await Task.WhenAny(signal, Task.Delay(remaining, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }

        lock (shell.Gate)
        {
            var output = shell.TakeUnread(options.MaxReadCharacters, out var omitted);
            var timedOut = !matched && wait > TimeSpan.Zero && shell.IsRunning;
            return new BackgroundShellRead(shell.Info(), output, omitted, matched, timedOut);
        }
    }

    /// <summary>Recent output for a host UI (head and tail when long). Does not move the conversation's read position.</summary>
    public string Peek(string owner, string id, int maxCharacters = 8 * 1024)
    {
        var shell = Find(owner, id);
        lock (shell.Gate) return shell.Buffer.Read(0, Math.Max(256, maxCharacters), out _);
    }

    public Task<TaskCommandOutput> InspectForTaskAsync(string owner, string id, string? search, CancellationToken ct = default)
        => Task.Run(() =>
        {
            if (search?.Length > 256) throw new ArgumentException("Search for up to 256 characters.");
            var shell = Find(owner, id, allKinds: true);
            (string Head, string Tail, long Gap) retained;
            lock (shell.Gate) retained = shell.Buffer.Capture();
            return ShellOutputBuffer.Inspect(retained, Math.Min(32 * 1024, Options.MaxReadCharacters), search);
        }, ct);

    /// <summary>Kills the shell's process tree. Stopping a finished shell returns it unchanged.</summary>
    public BackgroundShellInfo Stop(string owner, string id)
        => Stop(owner, id, allKinds: false);

    public BackgroundShellInfo StopForTask(string owner, string id)
        => Stop(owner, id, allKinds: true);

    private BackgroundShellInfo Stop(string owner, string id, bool allKinds)
    {
        var shell = Find(owner, id, allKinds);
        if (shell.Kind == BackgroundShellKind.ProjectCommand)
        {
            shell.StopProject(waitForCleanup: false);
            return shell.Info();
        }
        if (shell.Stop()) Raise(new(owner, id, BackgroundShellChangeKind.Stopped));
        return shell.Info();
    }

    /// <summary>Stops every shell the conversation owns and forgets them (session deleted).</summary>
    public int StopAll(string owner)
        => StopAll(owner, allKinds: false);

    public int StopAllForTask(string owner)
        => StopAll(owner, allKinds: true);

    private int StopAll(string owner, bool allKinds)
    {
        List<Shell> owned;
        lock (_gate)
        {
            owned = _shells.Values.Where(s => s.Owner == owner && (allKinds || s.Kind == BackgroundShellKind.Agent)).ToList();
        }
        return StopAndForget(owned);
    }

    private int StopAndForget(List<Shell> owned)
    {
        // Kick off every termination before joining the group. An unverified process retains its
        // registry entry and owner while healthy peers stop and release their own resources.
        var cleanups = owned.Select(shell => Task.Run(() =>
        {
            var stopped = shell.Stop();
            shell.DisposeProcess();
            bool removed;
            lock (_gate) removed = _shells.Remove(shell.Id);
            if (removed) Raise(new(shell.Owner, shell.Id, BackgroundShellChangeKind.Removed));
            return stopped;
        })).ToArray();
        return Task.WhenAll(cleanups).GetAwaiter().GetResult().Count(stopped => stopped);
    }

    /// <summary>Forgets a finished shell (a running one must be stopped first).</summary>
    public bool Forget(string owner, string id)
        => Forget(owner, id, allKinds: false);

    public bool ForgetForTask(string owner, string id)
        => Forget(owner, id, allKinds: true);

    private bool Forget(string owner, string id, bool allKinds)
    {
        var shell = Find(owner, id, allKinds);
        return Forget(shell);
    }

    private bool Forget(Shell shell)
    {
        shell.RequireFinished();
        lock (_gate) if (!_shells.Remove(shell.Id)) return false;
        shell.DisposeProcess();
        Raise(new(shell.Owner, shell.Id, BackgroundShellChangeKind.Removed));
        return true;
    }

    /// <summary>The conversation's shells, running first, newest first.</summary>
    public IReadOnlyList<BackgroundShellInfo> List(string owner)
        => List(owner, allKinds: false);

    public IReadOnlyList<BackgroundShellInfo> ListForTask(string owner)
        => List(owner, allKinds: true);

    private IReadOnlyList<BackgroundShellInfo> List(string owner, bool allKinds)
    {
        RequireOwner(owner);
        List<Shell> owned;
        lock (_gate) owned = _shells.Values.Where(s => s.Owner == owner && s.Kind != BackgroundShellKind.UserTerminal
            && (allKinds || s.Kind == BackgroundShellKind.Agent)).ToList();
        return owned.Select(s => s.Info()).OrderByDescending(s => s.IsRunning).ThenByDescending(s => s.StartedUtc).ToList();
    }

    /// <summary>Running shells across every conversation.</summary>
    public int RunningCount
    {
        get { lock (_gate) return _shells.Values.Count(s => s.IsRunning); }
    }

    private Shell Find(string owner, string id, bool allKinds = false)
    {
        RequireOwner(owner);
        Shell? shell;
        lock (_gate) _shells.TryGetValue(id ?? "", out shell);
        // Another conversation's shell is reported exactly like a missing one.
        if (shell is null || shell.Kind == BackgroundShellKind.UserTerminal || !string.Equals(shell.Owner, owner, StringComparison.Ordinal)
            || (!allKinds && shell.Kind != BackgroundShellKind.Agent))
            throw new InvalidOperationException($"No background shell '{id}' in this conversation. Use shell.background.list.");
        return shell;
    }

    private void Prune(string owner, int keep)
    {
        List<Shell> removed;
        lock (_gate)
        {
            removed = _shells.Values.Where(s => s.Owner == owner && !s.IsRunning)
                .OrderByDescending(s => s.StartedUtc).Skip(keep).ToList();
            foreach (var shell in removed) _shells.Remove(shell.Id);
        }
        foreach (var shell in removed)
        {
            shell.DisposeProcess();
            Raise(new(owner, shell.Id, BackgroundShellChangeKind.Removed));
        }
    }

    private void Raise(BackgroundShellChange change)
    {
        try { Changed?.Invoke(change); }
        catch (Exception ex) { _logger.LogWarning(ex, "Background shell change handler failed"); }
        if (change.Kind != BackgroundShellChangeKind.Output) _work?.NotifyActivity();
    }

    private static void RequireOwner(string owner)
    {
        if (string.IsNullOrWhiteSpace(owner)) throw new InvalidOperationException("Background shells can be used only inside a conversation turn.");
    }

    private static string NewId(int bytes = 4) => "bg-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(bytes));

    private void Reserve(Shell shell, BackgroundShellOptions options)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var running = _shells.Values.Where(s => s.IsRunning).ToList();
            var stopHint = shell.Kind == BackgroundShellKind.Agent
                ? "Use shell.background.stop for an agent command or ask the user to stop a task shell."
                : "Stop a running command or terminal first.";
            if (running.Count(s => s.Owner == shell.Owner) >= options.MaxRunningPerConversation)
                throw new InvalidOperationException($"This conversation already has {options.MaxRunningPerConversation} background shells running. {stopHint}");
            if (running.Count >= options.MaxRunningTotal)
                throw new InvalidOperationException($"Talavine Code is already running {options.MaxRunningTotal} background shells. {stopHint}");
            _shells.Add(shell.Id, shell);
        }
    }

    private static string Label(string? name, string command)
    {
        var label = string.IsNullOrWhiteSpace(name) ? command.Trim() : name.Trim();
        label = new string(label.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        return label.Length <= MaxNameLength ? label : label[..(MaxNameLength - 1)] + "…";
    }

    /// <summary>Kills every process tree. Shells never outlive the host that started them.</summary>
    public void Dispose()
    {
        List<Shell> all;
        lock (_gate)
        {
            _disposed = true;
            all = _shells.Values.ToList();
        }
        StopAndForget(all);
        if (all.Count > 0) _logger.LogInformation("Stopped {Count} background shells at shutdown", all.Count);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed partial class Shell(BackgroundShellManager manager, string id, string owner, BackgroundShellKind kind, string name, string command, string workingDirectory, BackgroundShellOptions options)
    {
        public readonly object Gate = new();
        public string Id { get; } = id;
        public string Owner { get; } = owner;
        public BackgroundShellKind Kind { get; } = kind;
        public ShellOutputBuffer Buffer { get; } = new(options.HeadCharacters, options.TailCharacters);
        public DateTime StartedUtc { get; } = DateTime.UtcNow;
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Serializes the entire job release, including the time after its handle is detached.
        // Final state and notifications become visible only after descendant cleanup.
        private TaskCompletionSource? _ending;
        private IChildProcess? _process;
        private ChildProcessLifetimeContainment? _containment;
        private Process? _diagnostics;
        private ShellSecretReferences? _secrets;
        private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private BackgroundShellStatus _status = BackgroundShellStatus.Running;
        private int? _exitCode;
        private DateTime? _ended;
        private long _readPosition;
        private long _scanPosition;
        private int _openStreams = 2;
        private int _notifyPending;

        public bool IsRunning { get { lock (Gate) return _status is BackgroundShellStatus.Running or BackgroundShellStatus.CleanupPending; } }

        /// <summary>Completes on the next output or state change. Read under <see cref="Gate"/>.</summary>
        public Task Signal => _signal.Task;

        public void OwnContainment(ChildProcessLifetimeContainment? containment, Process? diagnostics)
        {
            lock (Gate)
            {
                if (_ending is not null) throw new ObjectDisposedException(nameof(BackgroundShellManager));
                _containment = containment;
                _diagnostics = diagnostics;
            }
        }

        public void Attach(IChildProcess process, ShellSecretReferences secrets)
        {
            bool alreadyStopped;
            lock (Gate) { _process = process; _secrets = secrets; alreadyStopped = _ending is not null; }
            if (alreadyStopped)
            {
                Stop();
                try { process.Kill(entireProcessTree: true); } catch { }
                DisposeProcess();
                throw new ObjectDisposedException(nameof(BackgroundShellManager));
            }
            try { process.StandardInput.Close(); } catch { /* no stdin for the child */ }
            process.OutputLineReceived += OnLine;
            process.ErrorLineReceived += OnLine;
            process.Exited += (_, _) => OnExited();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        private void OnLine(string? line)
        {
            if (line is null)
            {
                if (Interlocked.Decrement(ref _openStreams) == 0) _drained.TrySetResult();
                return;
            }
            lock (Gate)
            {
                Buffer.Append((_secrets?.Scrub(line) ?? line) + "\n");
                Pulse();
            }
            NotifyOutput();
        }

        private void NotifyOutput()
        {
            if (Interlocked.Exchange(ref _notifyPending, 1) == 0)
                _ = Task.Delay(OutputNotifyDelay).ContinueWith(_ =>
                {
                    Interlocked.Exchange(ref _notifyPending, 0);
                    manager.Raise(new(Owner, Id, BackgroundShellChangeKind.Output));
                }, TaskScheduler.Default);
        }

        private void OnExited()
        {
            lock (Gate)
            {
                try { _exitCode = _process?.ExitCode; } catch { /* exit code unavailable */ }
            }
            if (Finish(BackgroundShellStatus.Exited)) manager.Raise(new(Owner, Id, BackgroundShellChangeKind.Exited));
        }

        /// <summary>Kills the process tree; true when this call stopped a running shell.</summary>
        public bool Stop() => Finish(BackgroundShellStatus.Stopped);

        private bool Finish(BackgroundShellStatus status)
        {
            if (Kind == BackgroundShellKind.ProjectCommand) return StopProject();
            if (Kind == BackgroundShellKind.UserTerminal)
            {
                var completion = EndTerminal(status, out var started);
                completion.GetAwaiter().GetResult();
                return started;
            }
            bool ownsRelease;
            TaskCompletionSource settled;
            IChildProcess? process;
            lock (Gate)
            {
                ownsRelease = _ending is null || _ending.Task.IsFaulted;
                if (ownsRelease) _ending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                settled = _ending!;
                process = _process;
            }
            if (!ownsRelease)
            {
                // Kill can synchronously notify Exited. That callback never joins its own killer.
                if (status == BackgroundShellStatus.Stopped) settled.Task.GetAwaiter().GetResult();
                return false;
            }
            try
            {
                ReleaseContainment();
                if (status == BackgroundShellStatus.Stopped)
                    try { process?.Kill(entireProcessTree: true); } catch { /* already gone */ }
                lock (Gate)
                {
                    _status = status;
                    _ended = DateTime.UtcNow;
                    Pulse();
                }
                settled.TrySetResult();
                return true;
            }
            catch (Exception ex) { settled.TrySetException(ex); throw; }
        }

        public void RequireFinished()
        {
            if (Kind == BackgroundShellKind.ProjectCommand)
            {
                if (!ProjectFinished!.Task.IsCompleted) throw new InvalidOperationException("Stop the running command first.");
                return;
            }
            Task ending;
            lock (Gate)
            {
                if (_status == BackgroundShellStatus.CleanupPending) throw new InvalidOperationException("Terminal cleanup is still pending.");
                ending = _ending?.Task ?? throw new InvalidOperationException("Stop the shell before removing it.");
            }
            ending.GetAwaiter().GetResult();
        }

        public void DisposeProcess()
        {
            IChildProcess? process;
            Stop();
            lock (Gate) { process = _process; _process = null; }
            try { process?.Dispose(); } catch { /* best effort */ }
        }

        private void ReleaseContainment()
        {
            ChildProcessLifetimeContainment? containment;
            Process? diagnostics;
            lock (Gate)
            {
                containment = _containment;
                diagnostics = _diagnostics;
            }
            if (containment is not null)
            {
                try { manager._logger.LogDebug("Releasing background shell containment for {ShellId}", Id); }
                finally { containment.Dispose(); }
            }
            lock (Gate)
            {
                _containment = null;
                _diagnostics = null;
            }
            diagnostics?.Dispose();
        }

        public Task WaitForDrainAsync(TimeSpan max, CancellationToken ct)
            => Task.WhenAny(_drained.Task, Task.Delay(max, ct));

        /// <summary>Matches against unread output, including patterns spanning output events. Call under <see cref="Gate"/>.</summary>
        public bool ScanForPattern(Regex pattern)
        {
            if (_scanPosition >= Buffer.Written) return false;
            var text = Buffer.Read(_readPosition, int.MaxValue, out _);
            _scanPosition = Buffer.Written;
            try { return pattern.IsMatch(text); }
            catch (RegexMatchTimeoutException) { return false; }
        }

        /// <summary>Unread output, moving the read position to the end. Call under <see cref="Gate"/>.</summary>
        public string TakeUnread(int max, out long omitted)
        {
            var text = Buffer.Read(_readPosition, max, out omitted);
            _readPosition = Buffer.Written;
            _scanPosition = Math.Max(_scanPosition, _readPosition);
            return text;
        }

        public BackgroundShellInfo Info()
        {
            lock (Gate)
                return new(Id, Owner, name, command, workingDirectory, _status, _exitCode, StartedUtc, _ended, Buffer.Written)
                    { Kind = Kind, OutputIncomplete = Terminal?.OutputIncomplete == true, ProjectCommandResult = ProjectResult,
                        ProjectInvocation = ProjectInvocation, TestEvidence = ProjectEvidence };
        }

        private void Pulse()
        {
            var previous = _signal;
            _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            previous.TrySetResult();
        }
    }
}
