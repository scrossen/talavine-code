using System.Text.Json;
using SwarmCore.Abstractions.Storage;
using SwarmCore.Coding.Supervision;

namespace SwarmCode.Hosting.Supervision;

/// <summary>Profile-owned fields only, atomic replace under a cross-process lock. Configuration generation
/// is separate from heartbeat revisions, so a pulse cannot overwrite a newer pause or handoff.</summary>
public sealed class SupervisionStore : ISupervisionStateStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public string DirectoryPath { get; }
    private volatile bool _stateSeen;
    private readonly SwarmCodeDataPaths _paths;
    private readonly bool _existingOnly;
    private readonly Action? _beforeDirectoryAccess;
    private string StatePath => Path.Combine(DirectoryPath, "state.json");
    private string ProfileRoot => Path.GetDirectoryName(DirectoryPath)!;
    public SupervisionStore(SwarmCodeDataPaths paths) : this(paths, false, null) { }
    public SupervisionStore(SwarmCodeDataPaths paths, bool existingOnly) : this(paths, existingOnly, null) { }
    internal SupervisionStore(SwarmCodeDataPaths paths, bool existingOnly, Action? beforeDirectoryAccess)
    { _paths = paths; _existingOnly = existingOnly; _beforeDirectoryAccess = beforeDirectoryAccess; DirectoryPath = Path.Combine(Path.GetFullPath(paths.RootDirectory), "supervision"); }
    private void PrepareDirectory()
    {
        if (!Directory.Exists(ProfileRoot)) throw new DirectoryNotFoundException("The supervised profile was removed.");
        _beforeDirectoryAccess?.Invoke();
        // Helpers never initialize authority. Once observed, the app also cannot
        // recreate a removed configuration, including a delete between checks.
        if (_existingOnly || _stateSeen)
        {
            if (!Directory.Exists(DirectoryPath)) throw new DirectoryNotFoundException("Supervision was removed.");
            if (!File.Exists(StatePath)) throw new InvalidDataException("Existing supervision authority was removed.");
        }
        else Directory.CreateDirectory(DirectoryPath);
    }
    public FileStream? TryOwn(string role)
    {
        if (role is not ("host" or "watchdog" or "registration")) throw new ArgumentException("Unknown supervisor role.");
        PrepareDirectory();
        if (new DirectoryInfo(DirectoryPath).LinkTarget is not null || new FileInfo(Path.Combine(DirectoryPath, role + ".lock")).LinkTarget is not null)
            throw new IOException("Supervision ownership files must not be symbolic links.");
        try { return new FileStream(Path.Combine(DirectoryPath, role + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }
    public Task<SupervisionState> ReadAsync(CancellationToken ct = default) => UpdateAsync(s => null, ct);
    public async Task<SupervisionState> UpdateAsync(Func<SupervisionState, SupervisionState?> edit, CancellationToken ct = default)
    {
        PrepareDirectory();
        if (new DirectoryInfo(DirectoryPath).LinkTarget is not null || new FileInfo(StatePath).LinkTarget is not null
            || new FileInfo(Path.Combine(DirectoryPath, "state.lock")).LinkTarget is not null)
            throw new IOException("Supervision files must not be symbolic links.");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        FileStream? gate = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        while (gate is null)
        {
            deadline.Token.ThrowIfCancellationRequested();
            try { gate = new FileStream(Path.Combine(DirectoryPath, "state.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { await Task.Delay(25, deadline.Token).ConfigureAwait(false); }
        }
        using (gate)
        {
            if ((_existingOnly || _stateSeen) && !File.Exists(StatePath)) throw new InvalidDataException("Supervision state was removed; stale writers cannot recreate it.");
            if (File.Exists(StatePath)) _stateSeen = true;
            if (File.Exists(StatePath) && new FileInfo(StatePath).Length > 1024 * 1024) throw new InvalidDataException("Supervision state exceeds its bound.");
            var current = File.Exists(StatePath)
                ? JsonSerializer.Deserialize<SupervisionState>(await File.ReadAllTextAsync(StatePath, deadline.Token).ConfigureAwait(false), Json)
                    ?? throw new InvalidDataException("The supervision state is empty.") : new SupervisionState();
            if (current.ProfileRoot is not null && !string.Equals(current.ProfileRoot, ProfileRoot,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("Copied supervision state cannot control another profile.");
            var changed = edit(current);
            if (changed is null) return current;
            changed = changed with { Revision = checked(current.Revision + 1), ProfileRoot = ProfileRoot };
            var temp = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(changed, Json), deadline.Token).ConfigureAwait(false);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                // Keep the writer lock and the already computed revision while a scanner or reader
                // briefly prevents replacement. Never recreate a state file removed while waiting.
                await Task.Run(() => TransientFileLock.Retry(() =>
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    if ((_existingOnly || _stateSeen) && !File.Exists(StatePath))
                        throw new InvalidDataException("Supervision state was removed; stale writers cannot recreate it.");
                    File.Move(temp, StatePath, true);
                }, accessDeniedIsTransient: OperatingSystem.IsWindows(),
                   canRetry: () => !deadline.IsCancellationRequested && File.Exists(temp)), deadline.Token).ConfigureAwait(false);
                _stateSeen = true;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return changed;
        }
    }
    public async Task<bool> AllowsRepairAsync(Guid goalId, CancellationToken ct = default)
    {
        var state = await ReadAsync(ct).ConfigureAwait(false);
        var binding = state.Goals.FirstOrDefault(g => g.Id == goalId);
        if (binding is null) return true;
        if (state.Mode != SupervisionMode.Active || state.Exit != SupervisorExit.Running || state.ExternalOwner is not null && !state.ExternalOwnerReleased) return false;
        var goal = await new Goals.FileCodingGoalStore(_paths).GetAsync(goalId, ct).ConfigureAwait(false);
        return goal is not null && binding.ConversationId == goal.ConversationId && binding.WorkIntentDigest == SupervisionPolicy.Intent(goal);
    }
    public async Task<T> RegistrationAsync<T>(Func<Task<T>> action, CancellationToken ct = default)
    {
        FileStream? gate = null;
        while ((gate = TryOwn("registration")) is null) { await Task.Delay(25, ct).ConfigureAwait(false); }
        using (gate) return await action().ConfigureAwait(false);
    }
    public Task<SupervisionState> ControlAsync(long generation, SupervisionMode mode, IReadOnlyList<SupervisedGoal>? goals = null,
        string? handoffDigest = null, string? externalOwner = null, CancellationToken ct = default)
        => RegistrationAsync(() => UpdateAsync(s => s.Generation != generation ? throw new InvalidOperationException("Supervision changed. Reload before changing it.")
            : externalOwner is not null && externalOwner != s.ExternalOwner || handoffDigest is not null && handoffDigest != s.HandoffDigest
                ? throw new InvalidOperationException("A controller change requires an explicit structured handoff and release.")
            : mode == SupervisionMode.Active && s.ExternalOwner is not null && !s.ExternalOwnerReleased
                ? throw new InvalidOperationException("The previous controller has not released supervision.")
            : goals?.Count > 64 ? throw new InvalidOperationException("Supervision is bounded to 64 adopted goals.")
            : SupervisionPolicy.Event(s with { Generation = checked(s.Generation + 1), Mode = mode, Goals = goals ?? s.Goals,
                HandoffDigest = handoffDigest ?? s.HandoffDigest, ExternalOwner = externalOwner ?? s.ExternalOwner,
                Exit = mode == SupervisionMode.Active ? SupervisorExit.Running : s.Exit,
                RestartToken = null, StartupToken = null, RecoveryHeld = false, Restarts = 0, NextRestartAt = null },
                mode == SupervisionMode.Active ? "Built-in supervision owns the adopted goals." : mode == SupervisionMode.Off
                    ? "Supervision is off; no automatic continuation or restart." : "Supervision is observing; no automatic continuation or restart.", DateTimeOffset.UtcNow), ct), ct);
}
