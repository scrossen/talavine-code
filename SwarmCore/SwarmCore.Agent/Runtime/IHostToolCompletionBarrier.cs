namespace SwarmCore.Agent.Runtime;

/// <summary>
/// Runtime-only owning-host rendezvous. A declared completion read runs alone; its producer waits
/// after emitting the result until the durable objective consumer verifies it. Neither tool input
/// nor remote tool metadata can install this barrier or acknowledge completion.
/// </summary>
public interface IHostToolCompletionBarrier
{
    bool IsBarrier(string toolId);
    Task<HostToolCompletionDecision> WaitAsync(string toolCallId, CancellationToken ct);
}

public sealed record HostToolCompletionDecision(bool Completed, string Detail);
