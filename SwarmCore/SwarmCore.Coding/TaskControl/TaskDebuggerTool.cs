using SwarmCore.Abstractions.Processes;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Permissions;

namespace SwarmCore.Coding.TaskControl;

/// <summary>Hosts resolve the currently owned task and the live checkout's permission rules. No model-supplied target.</summary>
public interface ITaskDebuggerAgentHost
{
    Task<TaskDebuggerAccess?> ResolveAsync(string conversationId, string checkout, CancellationToken ct);
}
public sealed record TaskDebuggerAccess(TaskControlBinding ExpectedOwner, TaskDebuggerSession Session);

public static class TaskDebuggerTool
{
    public const string Id = "debugger.inspect";
    public sealed record Input();

    public static ToolDescriptor Create(ITaskDebuggerAgentHost host, ICurrentTurnContextAccessor turns,
        ActiveCodingPermissions permissions, ActiveCodingWorkspaces workspaces) =>
        ToolDescriptor.Create<Input, TaskDebugObservation>(Id, "coding",
            "Read the attached editor's recent observed breakpoint stack and diagnostic locations for this task. " +
            "The observation is timestamped and the target can resume after it. Frames contain project paths, lines and columns.",
            ToolCostClass.Cheap, ToolSideEffect.ReadOnly, async (_, ct) =>
            {
                var turn = turns.Current;
                if (turn?.WorkspaceRoot is not { Length: > 0 } root || !Path.IsPathFullyQualified(root))
                    throw new ToolCallNotDispatchedException("Debugger inspection requires the active coding task.");
                var id = turn.ConversationId;
                var checkout = PhysicalPathIdentity.Resolve(root);
                var attempt = workspaces.BridgeCapability(id);
                bool Granted() => ReferenceEquals(turns.Current, turn) && turn.ToolsWithheldByUser != true
                    && turn.AdmittedToolIds?.Contains(Id) == true && attempt is not null && workspaces.BridgeCapability(id) == attempt
                    && workspaces.AdmitsTool(id, Id) && permissions.Get(id)?.Decide(Id, ToolSideEffect.ReadOnly).Runs == true
                    && workspaces.Get(id)?.FullRoot is { } active && PhysicalPathIdentity.Resolve(active) == checkout;
                if (!Granted()) throw new ToolCallNotDispatchedException("This turn has no permission to inspect this task's debugger.");
                var access = await host.ResolveAsync(id, checkout, ct).ConfigureAwait(false);
                if (access is null || access.ExpectedOwner.TaskId != id || access.ExpectedOwner.Checkout != checkout)
                    throw new ToolCallNotDispatchedException("This coding task has no attached debugger observation.");
                return await access.Session.InspectAsync(access.ExpectedOwner, Granted, ct).ConfigureAwait(false);
            });
}
