namespace SwarmCore.Abstractions.Tools;

/// <summary>Trusted in-process adapter evidence, never parsed from model or external tool JSON.
/// True means no physical action in this entire invocation was dispatched. Unknown defaults to false.</summary>
public interface IToolDispatchEvidence
{
    bool NoPhysicalAction => false;
}

/// <summary>Trusted adapter evidence that a read actually completed, even though it sent no input.
/// This is never inferred from serialized tool output and applies only to successful read-only calls.</summary>
public interface IToolReadEvidence
{
    bool ReadCompleted { get; }
}

public static class ToolDispatchEvidence
{
    public static bool WasNotExecuted(object? result, bool readOnly, bool failed) =>
        result is IToolDispatchEvidence { NoPhysicalAction: true }
        && !(readOnly && !failed && result is IToolReadEvidence { ReadCompleted: true });
}
