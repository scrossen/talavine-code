using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Abstractions.Scheduling;
using SwarmCore.Coding;

namespace SwarmCode.Hosting;

public sealed class TaskOwnedElsewhereException(string taskId) : InvalidOperationException(
    "Another host owns this task. You can view its saved work here.")
{
    public string TaskId { get; } = taskId;
}

/// <summary>File-backed exclusion shared by every workspace and process using this profile.</summary>
public sealed class FileTaskOwnership(SwarmCodeDataPaths paths)
{
    private readonly string _profile = PhysicalPathIdentity.Resolve(paths.RootDirectory);
    private static readonly AsyncLocal<Binding?> Current = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CodingTaskOwner, Authority> Profiles = new();
    private sealed class Authority(string profile, bool deleted)
    {
        public string Profile { get; } = profile;
        public volatile bool Deleted = deleted;
    }
    private sealed record Binding(string Profile, CodingTaskOwner Owner);

    public CodingTaskOwner Acquire(string taskId) => Claim(taskId, execution: true);

    // Checked under the newly acquired owner before the runner exposes controls. A catalog
    // entry by itself is an unused task; any saved execution data needs normal restoration.
    internal bool HasSavedExecution(string taskId)
    {
        StorageIds.Validate(taskId);
        var sessions = paths.SessionsDirectory;
        return File.Exists(Path.Combine(sessions, "jobs", taskId + ".json"))
            || File.Exists(Path.Combine(sessions, "controls", taskId + ".json"))
            || File.Exists(Path.Combine(sessions, "presentation", taskId + ".jsonl"))
            || File.Exists(Path.Combine(paths.TranscriptsDirectory, taskId + ".jsonl"))
            || File.Exists(Path.Combine(paths.PendingToolCallsDirectory, taskId + ".jsonl"))
            || File.Exists(Path.Combine(sessions, taskId + ".json"))
            || File.Exists(Path.Combine(sessions, taskId + ".turns.jsonl"));
    }

    private CodingTaskOwner Claim(string taskId, bool execution, bool cleanup = false)
    {
        StorageIds.Validate(taskId);
        var sessions = Path.Combine(_profile, "sessions");
        if (!Directory.Exists(sessions)) throw new DirectoryNotFoundException("The task profile was removed.");
        var directory = Directory.CreateDirectory(Path.Combine(sessions, "owners"));
        var handle = ExclusiveFileLease.TryOpen(Path.Combine(directory.FullName, taskId + ".lock"))
            ?? throw new TaskOwnedElsewhereException(taskId);
        try
        {
            var deleted = WorkspaceSessionCatalog.IsDeleted(paths, taskId);
            if (deleted && !cleanup) throw new InvalidOperationException("This task was deleted. Start a new task.");
            if (!execution && handle.Length != 0)
                throw new InvalidOperationException("The task changed execution owners. Reopen it before saving.");
            var owner = new CodingTaskOwner(taskId, handle);
            if (execution)
            {
                handle.Write(owner.Generation.ToByteArray());
                handle.SetLength(16);
                handle.Flush(flushToDisk: true);
            }
            Profiles.Add(owner, new(_profile, deleted));
            return owner;
        }
        catch { handle.Dispose(); throw; }
    }

    internal IDisposable Write(string taskId, bool explicitOperation = false, bool cleanup = false)
    {
        var current = Current.Value;
        if (current is not null && current.Owner.TaskId == taskId && SameProfile(current.Profile))
        {
            if (Profiles.GetValue(current.Owner, _ => throw new InvalidOperationException()).Deleted && !cleanup)
                throw new InvalidOperationException("This task was deleted. Start a new task.");
            return current.Owner.BeginWrite();
        }
        // Unattached writers (fork creation, imports, and deletion) must win the same lock.
        var temporary = Claim(taskId, execution: explicitOperation, cleanup: cleanup);
        var scope = Bind(temporary);
        return new Scope(() => { scope.Dispose(); temporary.Dispose(); });
    }

    public IDisposable Bind(CodingTaskOwner owner)
    {
        if (!Profiles.TryGetValue(owner, out var authority) || !SameProfile(authority.Profile))
            throw new InvalidOperationException("The task owner belongs to another profile.");
        var previous = Current.Value;
        var write = owner.BeginWrite();
        Current.Value = new(_profile, owner);
        return new Scope(() => { Current.Value = previous; write.Dispose(); });
    }

    private bool SameProfile(string other) => string.Equals(_profile, other, StringComparison.Ordinal);

    internal bool IsBound(string id) => Current.Value is { } scope && scope.Owner.TaskId == id && SameProfile(scope.Profile);

    internal void MarkDeleting(string id)
    {
        if (IsBound(id) && Profiles.TryGetValue(Current.Value!.Owner, out var authority)) authority.Deleted = true;
    }

    internal IDisposable BeginMaintenance(CodingTaskOwner owner)
    {
        var maintenance = new CodingTaskOwner(owner.TaskId, owner.BeginWrite());
        Profiles.Add(maintenance, Profiles.GetValue(owner, _ => throw new InvalidOperationException()));
        var bound = Bind(maintenance);
        return new Scope(() => { bound.Dispose(); maintenance.Dispose(); });
    }

    public CodingTaskOwner Open(string taskId, IServiceProvider services)
    {
        var owner = Acquire(taskId);
        try
        {
            var concrete = services.GetService<FileAgentSessionStore>();
            concrete?.Invalidate(taskId);
            if (services.GetService<SwarmCore.Agent.ToolUseEngine.IAgentSessionStore>() is FileAgentSessionStore effective
                && !ReferenceEquals(effective, concrete)) effective.Invalidate(taskId);
            (services.GetService<SwarmCore.Agent.Runtime.IConversationStore>() as FileConversationStore)?.Invalidate(taskId);
            return owner;
        }
        catch { owner.Dispose(); throw; }
    }

    private sealed class Scope(Action onClose) : IDisposable
    {
        public void Dispose() => Interlocked.Exchange(ref _close, null)?.Invoke();
        private Action? _close = onClose;
    }
}
