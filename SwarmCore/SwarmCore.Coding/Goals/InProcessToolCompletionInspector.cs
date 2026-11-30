using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Native;

namespace SwarmCore.Coding.Goals;

/// <summary>
/// Settles a dispatched call to one of this host's own in-process tools (an exact-text file edit, a
/// notebook edit, host-owned bookkeeping) that errored without claiming <c>LocalProcessCompleted</c>.
/// <para>
/// <see cref="OwnHostProcessCompletionInspector"/> settles a spawned child process from its exit
/// envelope. An in-process tool never spawns anything the host can lose track of: the call either
/// has not returned yet (the receipt stays <see cref="ContinualToolReceiptState.Started"/>, which this
/// inspector never touches) or it has returned a value in this exact process, success or a structured
/// failure, and that returned value is the entire outcome. There is no window in which the operation
/// is "still running somewhere" the way an external send or a spawned process can be, so a bridge or
/// engine that does not mark the tool's own completed, non-exec, non-destructive, non-external-send
/// result as <c>LocalProcessCompleted</c> leaves an ordinary, benign tool failure (for example an exact-text
/// edit whose old text no longer matches) parked in <c>Uncertain</c> forever with no registered contract
/// to clear it.
/// </para>
/// <para>
/// The proof rests only on host-owned facts: the current catalog must still identify the receipt's
/// tool name and input as naming exactly one of this host's own tools (never a model-authored lookalike),
/// and that tool's current effective side effect must still be the reversible, local-only class the
/// receipt recorded. A changed or ambiguous current classification, a foreign tool, or any class besides
/// <see cref="ContinualSideEffectClass.WritesLocal"/>/<see cref="ContinualSideEffectClass.ExecutionMetadata"/>
/// (destructive, external-send, exec, or unclassified) leaves the receipt unresolved for another contract.
/// </para>
/// </summary>
public sealed class InProcessToolCompletionInspector(ICapabilityCatalog? catalog = null) : ICodingGoalOutcomeInspector
{
    public const string InspectorIdentity = "swarmcore.coding.in-process-tool-completion/v1";

    public string Identity => InspectorIdentity;

    public Task<CodingGoalOutcomeInspection?> InspectAsync(ContinualObjectiveSnapshot goal, ContinualToolReceipt target,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Inspect(target));
    }

    /// <summary>Null means this inspector cannot establish the outcome; the receipt stays unresolved.</summary>
    public CodingGoalOutcomeInspection? Inspect(ContinualToolReceipt target)
    {
        if (catalog is null) return null;
        // Only a completed, dispatched call ever carries the finished result; a Started receipt never does.
        if (target.State != ContinualToolReceiptState.Completed || !target.WasDispatched || string.IsNullOrEmpty(target.Result)) return null;
        if (target.SideEffect is not (ContinualSideEffectClass.WritesLocal or ContinualSideEffectClass.ExecutionMetadata)) return null;
        if (Identify(target.ToolName, target.InputJson) is not ({ } toolId, { } effect)) return null;
        // Physical adapters can have uncertain partial effects despite returning a local result.
        // Keep them under their dedicated, evidence-sensitive outcome inspector.
        if (toolId.StartsWith("computer.", StringComparison.Ordinal)
            || toolId.StartsWith("browser.", StringComparison.Ordinal)) return null;
        var expected = effect switch
        {
            ToolSideEffect.WritesLocal => ContinualSideEffectClass.WritesLocal,
            ToolSideEffect.ExecutionMetadata => ContinualSideEffectClass.ExecutionMetadata,
            _ => (ContinualSideEffectClass?)null,
        };
        // The current catalog must still classify this exact tool the same reversible, local-only way the
        // receipt recorded; a tool that has since become destructive/external/exec is never resolved here.
        if (expected != target.SideEffect) return null;
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.Result)));
        return new(ContinualReceiptResolutionOutcome.KnownOutcome,
            $"Own-host in-process tool completion: {toolId} is this host's own local tool with no spawned process and no "
            + "external send. The recorded result ran synchronously to completion in this process, so it is the operation's "
            + $"entire outcome (receipt result SHA-256 {digest}). No action was replayed and no claim is made about the "
            + "result's content beyond this host already having produced it synchronously.");
    }

    /// <summary>
    /// Names the exact catalog tool this receipt calls, never from model-authored text. A direct in-process
    /// call records the tool's own id as its name; a native-lane relay names the bridge and must resolve to
    /// exactly one current tool after MCP-name normalization.
    /// </summary>
    private (string ToolId, ToolSideEffect SideEffect)? Identify(string toolName, string? inputJson)
    {
        if (string.IsNullOrEmpty(toolName)) return null;
        foreach (var tool in catalog!.All())
            if (string.Equals(tool.ToolId, toolName, StringComparison.Ordinal)) return (tool.ToolId, tool.SideEffect);
        if (inputJson is null) return null;
        JsonObject? input;
        try { input = JsonNode.Parse(inputJson) as JsonObject; }
        catch (JsonException) { return null; }
        return new NativeHostToolReceiptClassifier(catalog).ResolveMatch(toolName, input);
    }
}
