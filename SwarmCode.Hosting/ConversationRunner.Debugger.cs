using SwarmCode.Hosting.Agents;
using SwarmCore.Agent.Catalog;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.TaskControl;

namespace SwarmCode.Hosting;

internal sealed class TaskDebuggerAgentHost(IConversationRunnerSource runners) : ITaskDebuggerAgentHost
{
    public Task<TaskDebuggerAccess?> ResolveAsync(string conversationId, string checkout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(runners.TryGetRunner(conversationId)?.ResolveDebugger(checkout));
    }
}

public sealed partial class ConversationRunner
{
    private OwnedTaskControl? _debuggerOwner;

    internal TaskDebuggerAccess? ResolveDebugger(string checkout)
    {
        lock (_gate)
        {
            if (_disposed || !_running || _debuggerOwner is not { } owner || owner.Binding.Checkout != checkout
                || owner.Binding.OwnerGeneration != _taskOwner?.Generation) return null;
            return new(owner.Binding, owner.Debugger);
        }
    }

    internal sealed partial class OwnedTaskControl
    {
        private TaskDebuggerSession? _debugger;
        public TaskDebuggerSession Debugger
        {
            get
            {
                lock (runner._gate)
                {
                    if (_closed || runner._disposed || recoveryHold is not null || runner._taskOwner?.Generation != binding.OwnerGeneration)
                        throw new TaskControlConflictException("This task owner is unavailable for debugging.");
                    if (runner._debuggerOwner is { } other && other != this)
                        throw new TaskControlConflictException("Another task endpoint owns the debugger.");
                    _debugger ??= new(binding, async ct =>
                    {
                        await SessionAsync(ct).ConfigureAwait(false);
                        lock (runner._gate)
                            if (_closed || runner._disposed || runner._taskOwner?.Generation != binding.OwnerGeneration)
                                throw new TaskControlConflictException("The debugger task owner changed.");
                    }, currentCheckoutReadGrant: async ct =>
                    {
                        var policy = await SwarmCodePermissions.PolicyAsync(CodingPermissionMode.Auto, runner._services,
                            repositoryRoot: binding.Checkout, ct: ct).ConfigureAwait(false);
                        return policy.Decide(TaskDebuggerTool.Id, ToolSideEffect.ReadOnly).Runs;
                    });
                    runner._debuggerOwner = this;
                    return _debugger;
                }
            }
        }
    }
}
