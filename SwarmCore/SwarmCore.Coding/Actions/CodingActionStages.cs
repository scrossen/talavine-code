namespace SwarmCore.Coding.Actions;

/// <summary>Request to run a fresh sub-agent from a staged C# Action.</summary>
public sealed record CodingActionAgentRequest(
    string Task,
    string? Title = null,
    string? AgentRole = null,
    string? Lane = null,
    string? Model = null,
    string? Isolation = null,
    int TimeoutSeconds = 300,
    string? SessionId = null,
    string? WorkingRoot = null);

/// <summary>Result returned to a C# Action after a sub-agent settles.</summary>
public sealed record CodingActionAgentResult(
    bool Succeeded,
    string AgentId,
    string State,
    string Output,
    string? Error = null,
    string? Branch = null,
    string? WorktreePath = null,
    int Turns = 0,
    int ToolCalls = 0);

/// <summary>Host callback enabling <c>ctx.RunAgentAsync(...)</c> inside C# Actions.</summary>
public interface ICodingActionAgentCallback
{
    Task<CodingActionAgentResult> RunAgentAsync(CodingActionAgentRequest request, CancellationToken ct = default);
}

public enum ActionStageOutcome
{
    Continue,
    Fail,
    Backtrack,
}

/// <summary>Decision returned by a stage in <see cref="CodingActionContext.RunStagesAsync"/>.</summary>
public sealed record ActionStageDecision(
    ActionStageOutcome Outcome,
    string? TargetStage = null,
    string? Reason = null)
{
    public static ActionStageDecision Continue() => new(ActionStageOutcome.Continue);
    public static ActionStageDecision Fail(string reason) => new(ActionStageOutcome.Fail, Reason: reason);
    public static ActionStageDecision BacktrackTo(string stageName, string feedback)
        => new(ActionStageOutcome.Backtrack, TargetStage: stageName, Reason: feedback);
}

/// <summary>Per-stage execution state passed to each stage delegate in a pipeline.</summary>
public sealed class ActionStageContext
{
    internal ActionStageContext(string stageName, int attempt, string? feedback, IDictionary<string, object?> artifacts)
    {
        StageName = stageName;
        Attempt = attempt;
        Feedback = feedback;
        Artifacts = artifacts;
    }

    public string StageName { get; }
    public int Attempt { get; }
    public string? Feedback { get; }
    public IDictionary<string, object?> Artifacts { get; }

    public T? GetArtifact<T>(string key)
        => Artifacts.TryGetValue(key, out var val) && val is T typed ? typed : default;

    public void SetArtifact(string key, object? value)
        => Artifacts[key] = value;
}

/// <summary>A named stage in a deterministic + agentic C# Action pipeline.</summary>
public sealed record ActionPipelineStage(
    string Name,
    Func<ActionStageContext, Task<ActionStageDecision>> ExecuteAsync);

/// <summary>Execution record of one stage attempt inside <see cref="ActionPipelineResult"/>.</summary>
public sealed record ActionStageExecutionRecord(
    string StageName,
    int Attempt,
    ActionStageOutcome Outcome,
    string? TargetStage,
    string? Reason,
    TimeSpan Elapsed);

/// <summary>Final outcome of <see cref="CodingActionContext.RunStagesAsync"/>.</summary>
public sealed record ActionPipelineResult(
    bool Succeeded,
    int BacktracksUsed,
    string? Error,
    IReadOnlyList<ActionStageExecutionRecord> History,
    IReadOnlyDictionary<string, object?> Artifacts);
