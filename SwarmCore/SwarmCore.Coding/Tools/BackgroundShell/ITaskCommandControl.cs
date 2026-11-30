using SwarmCore.Coding.Agents;

namespace SwarmCore.Coding.Tools.BackgroundShell;

public enum BackgroundShellKind { Agent, User, UserTerminal, ProjectCommand }

/// <summary>The displayed checkout and its saved identity, bound to one execution owner.</summary>
public sealed record TaskCommandBinding(string TaskId, Guid OwnerGeneration, string WorkingDirectory,
    DateTime CreatedUtc, string RepositoryRoot, string? RecordedWorkingRoot, TaskWorktreeBinding? Worktree, string DirectoryIdentity);

/// <summary>OmittedCharacters counts retained characters outside this view. RetentionOmittedCharacters counts discarded output.</summary>
public sealed record TaskCommandOutput(string Output, long OmittedCharacters, int MatchCount, long RetentionOmittedCharacters);

/// <summary>Byte offsets into the session's UTF-8/VT stream. EndCursor is the high-water mark at read time.</summary>
public sealed record TaskTerminalOutput(byte[] Data, long NextCursor, long OmittedBytes, bool HasMore, long EndCursor);

/// <summary>Private human terminal. Every call carries the checkout and owner generation captured on launch.</summary>
public interface ITaskTerminalControl
{
    Task<BackgroundShellInfo> StartTerminalAsync(TaskCommandBinding expected, int columns, int rows, CancellationToken ct = default);
    IReadOnlyList<BackgroundShellInfo> ListTerminals(TaskCommandBinding expected);
    IReadOnlyList<(TaskCommandBinding Binding, BackgroundShellInfo Info)> ListTerminals();
    TaskTerminalOutput ReadTerminal(TaskCommandBinding expected, string id, long cursor);
    Task WriteTerminalAsync(TaskCommandBinding expected, string id, byte[] data, CancellationToken ct = default);
    Task ResizeTerminalAsync(TaskCommandBinding expected, string id, int columns, int rows, CancellationToken ct = default);
    Task<BackgroundShellInfo> StopTerminalAsync(TaskCommandBinding expected, string id, CancellationToken ct = default);
    bool RemoveTerminal(TaskCommandBinding expected, string id);
}

/// <summary>Human-operated one-shot commands in a task. The host supplies this from the runner that owns the task.</summary>
public interface ITaskCommandControl
{
    string TaskId { get; }
    event Action<BackgroundShellChange>? Changed;
    Task<TaskCommandBinding> ReadBindingAsync(CancellationToken ct = default);
    Task<BackgroundShellInfo> StartAsync(TaskCommandBinding expected, string command, CancellationToken ct = default);
    IReadOnlyList<BackgroundShellInfo> List();
    Task<TaskCommandOutput> ReadOutputAsync(string id, string? search = null, CancellationToken ct = default);
    BackgroundShellInfo Stop(string id);
    bool Remove(string id);
}
