using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Extensions;

namespace SwarmCode.Hosting.Extensions;

/// <summary>What the UserPromptSubmit hooks decided for one message.</summary>
/// <param name="Blocked">True: the message must not reach any lane.</param>
/// <param name="LaneMessage">The text the lane receives (the message plus labelled hook context).</param>
/// <param name="Reason">Why it was blocked.</param>
/// <param name="Warnings">Non-blocking hook problems to show the person.</param>
public sealed record PromptHookResult(bool Blocked, string LaneMessage, string? Reason, IReadOnlyList<string> Warnings);

/// <summary>
/// Turn-level hooks (UserPromptSubmit, Stop) and lifecycle hooks (SessionStart, SessionEnd, SubagentStop, PreCompact,
/// Notification) for SwarmCode's console and desktop hosts. Every method is safe to call from any host path: a missing
/// hooks service means nothing runs, and failures come back as warnings.
/// </summary>
public static class SwarmCodeTurnHooks
{
    /// <summary>Runs UserPromptSubmit hooks on the protected (credential-scrubbed) message.</summary>
    public static async Task<PromptHookResult> BeforePromptAsync(IServiceProvider services, string conversationId, string message, CancellationToken ct,
        CodingWorkspace? expectedWorkspace = null)
    {
        if (services.GetService<CodingHooks>() is not { } hooks) return new(false, message, null, []);
        string? root;
        try { root = await RepositoryRootAsync(services, conversationId, expectedWorkspace, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return new(true, message, ex.Message, []); }
        CodingHookOutcome outcome;
        try { outcome = await hooks.UserPromptSubmitAsync(conversationId, message, root, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return new(false, message, null, ["UserPromptSubmit hooks could not be loaded: " + ex.Message]); }
        return outcome.Blocked
            ? new(true, message, outcome.Reason, outcome.Warnings)
            : new(false, CodingHooks.WithContext(message, outcome), null, outcome.Warnings);
    }

    /// <summary>Runs Stop hooks after a turn; returns warnings to show. Never throws.</summary>
    public static async Task<IReadOnlyList<string>> AfterTurnAsync(IServiceProvider services, string conversationId, bool completed, bool cancelled, string? error,
        CodingWorkspace? expectedWorkspace = null)
    {
        if (services.GetService<CodingHooks>() is not { } hooks) return [];
        try
        {
            var root = await RepositoryRootAsync(services, conversationId, expectedWorkspace, CancellationToken.None).ConfigureAwait(false);
            var outcome = await hooks.StopAsync(conversationId, root, completed, cancelled, error, CancellationToken.None).ConfigureAwait(false);
            return outcome.Warnings;
        }
        catch (Exception ex) { return ["Stop hooks could not run: " + ex.Message]; }
    }

    /// <summary>
    /// Runs SessionStart hooks when a session is opened (<paramref name="source"/>: startup, resume or new). The context
    /// the hooks produce goes in front of the session's next lane message. Never throws.
    /// </summary>
    public static async Task<SessionStartHookResult> SessionStartAsync(IServiceProvider services, string conversationId, string source, CancellationToken ct = default,
        CodingWorkspace? expectedWorkspace = null)
    {
        try
        {
            if (services.GetService<CodingHooks>() is not { } hooks) return SessionStartHookResult.None;
            var root = await RepositoryRootAsync(services, conversationId, expectedWorkspace, ct).ConfigureAwait(false);
            var outcome = await hooks.SessionStartAsync(conversationId, source, root, ct).ConfigureAwait(false);
            return new(CodingHooks.SessionContext(outcome), outcome.Warnings);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return SessionStartHookResult.None; }
        catch (Exception ex) { return new(null, ["SessionStart hooks could not run: " + ex.Message]); }
    }

    /// <summary>Runs SessionEnd hooks (<paramref name="reason"/>: exit, new or closed); returns warnings. Never throws.</summary>
    public static Task<IReadOnlyList<string>> SessionEndAsync(IServiceProvider services, string conversationId, string reason, CancellationToken ct = default,
        CodingWorkspace? expectedWorkspace = null)
        => Informational(services, conversationId, "SessionEnd", (hooks, root) => hooks.SessionEndAsync(conversationId, reason, root, ct), ct, expectedWorkspace);

    /// <summary>Runs SubagentStop hooks for an agent that reached a terminal state; returns warnings. Never throws.</summary>
    public static Task<IReadOnlyList<string>> SubagentStopAsync(IServiceProvider services, AgentRecord record, CancellationToken ct = default)
        => Informational(services, record.Id, "SubagentStop", (hooks, root) => hooks.SubagentStopAsync(record.Id, record.ParentId, record.Title, record.State.ToString(),
            record.Result, record.Error, root, ct), ct, record.Worktree is { } worktree ? new() { RepositoryRoot = worktree.WorkingRoot } : null);

    /// <summary>Runs PreCompact hooks when working-context compaction begins; returns warnings. Never throws.</summary>
    public static Task<IReadOnlyList<string>> PreCompactAsync(IServiceProvider services, string conversationId, string reason, CancellationToken ct = default)
        => Informational(services, conversationId, "PreCompact", (hooks, root) => hooks.PreCompactAsync(conversationId, reason, root, ct), ct);

    /// <summary>Runs Notification hooks (<paramref name="kind"/>: permission, question or idle); returns warnings. Never throws.</summary>
    public static Task<IReadOnlyList<string>> NotificationAsync(IServiceProvider services, string conversationId, string kind, string message, CancellationToken ct = default)
        => Informational(services, conversationId, "Notification", (hooks, root) => hooks.NotificationAsync(conversationId, kind, message, root, ct), ct);

    private static async Task<IReadOnlyList<string>> Informational(IServiceProvider services, string conversationId, string name,
        Func<CodingHooks, string?, Task<CodingHookOutcome>> run, CancellationToken ct, CodingWorkspace? expectedWorkspace = null)
    {
        try
        {
            if (services.GetService<CodingHooks>() is not { } hooks) return [];
            var root = await RepositoryRootAsync(services, conversationId, expectedWorkspace, ct).ConfigureAwait(false);
            return (await run(hooks, root).ConfigureAwait(false)).Warnings;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return []; }
        catch (Exception ex) { return [$"{name} hooks could not run: " + ex.Message]; }
    }

    private static async Task<string?> RepositoryRootAsync(IServiceProvider services, string conversationId, CodingWorkspace? expectedWorkspace, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var scoped = scope.ServiceProvider;
        if (scoped.GetService<ICodingWorkspaceResolver>() is not { } resolver)
            return expectedWorkspace?.FullRoot ?? scoped.GetService<IOptions<CodingOptions>>()?.Value.RepositoryRoot;

        var actual = await resolver.ResolveAsync(conversationId, ct).ConfigureAwait(false);
        if (scoped.GetService<SwarmCodeDataPaths>() is { } paths && WorkspaceSessionCatalog.IsDeleted(paths, conversationId))
            throw new TaskWorktreeUnavailableException("The task was deleted.");
        if (actual is null || !Directory.Exists(actual.FullRoot))
            throw new TaskWorktreeUnavailableException("The task's working folder is unavailable.");
        if (expectedWorkspace is not null && (actual.TaskWorktree != expectedWorkspace.TaskWorktree
            || !string.Equals(Path.TrimEndingDirectorySeparator(actual.FullRoot), Path.TrimEndingDirectorySeparator(expectedWorkspace.FullRoot),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            throw new TaskWorktreeUnavailableException("The task's recorded checkout changed. Reopen the task before continuing.");
        return expectedWorkspace?.FullRoot ?? actual.FullRoot;
    }
}

/// <summary>What SessionStart hooks produced: context for the session's next prompt (null: none) and warnings to show.</summary>
public sealed record SessionStartHookResult(string? Context, IReadOnlyList<string> Warnings)
{
    public static SessionStartHookResult None { get; } = new(null, []);
}
