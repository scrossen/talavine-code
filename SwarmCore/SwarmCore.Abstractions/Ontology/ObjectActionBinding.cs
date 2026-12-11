using System.Text.Json.Nodes;

namespace SwarmCore.Abstractions.Ontology;

/// <summary>
/// Declares the domain object type, allowed states, target/version parameters,
/// and mutated fields for a tool or action.
/// </summary>
public sealed record ObjectActionBinding(
    string TargetTypeId,
    IReadOnlyList<string>? AllowedStates = null,
    string? TargetIdParameter = null,
    string? ExpectedVersionParameter = null,
    IReadOnlyList<string>? MutatesFields = null,
    string? ActionName = null);

public enum ObjectRuleDecisionKind
{
    Allowed = 0,
    Denied = 1,
    RequiresApproval = 2,
}

public sealed record ObjectRuleDecision(
    ObjectRuleDecisionKind Kind,
    string? Code = null,
    string? Reason = null,
    ObjectSourceRef? SourceRef = null)
{
    public bool IsAllowed => Kind == ObjectRuleDecisionKind.Allowed;
    public bool IsDenied => Kind == ObjectRuleDecisionKind.Denied;
    public bool NeedsApproval => Kind == ObjectRuleDecisionKind.RequiresApproval;

    public static ObjectRuleDecision Allowed() => new(ObjectRuleDecisionKind.Allowed);

    public static ObjectRuleDecision Denied(string code, string reason, ObjectSourceRef? sourceRef = null)
        => new(ObjectRuleDecisionKind.Denied, code, reason, sourceRef);

    public static ObjectRuleDecision RequiresApproval(string code, string reason, ObjectSourceRef? sourceRef = null)
        => new(ObjectRuleDecisionKind.RequiresApproval, code, reason, sourceRef);
}

public sealed record ObjectRuleContext(
    ObjectView Target,
    string ToolId,
    ObjectActionBinding Binding,
    JsonObject? Arguments = null);

/// <summary>
/// Deterministic host policy and local rule evaluator for object-bound actions.
/// </summary>
public interface IObjectRuleEvaluator
{
    Task<ObjectRuleDecision> EvaluateAsync(ObjectRuleContext context, CancellationToken ct = default);
}

public sealed record ObjectActionAvailability(
    string ToolId,
    string ActionName,
    string Description,
    ObjectActionBinding Binding,
    ObjectRuleDecision Decision);
