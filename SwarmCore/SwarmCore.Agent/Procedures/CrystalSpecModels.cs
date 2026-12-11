using System.Text.Json.Nodes;
using SwarmCore.Agent.Catalog;

namespace SwarmCore.Agent.Procedures;

public enum CrystalMode
{
    VerifiedCompletion,
    EvidencePreparation,
}

public enum CrystalSideEffect
{
    ReadOnly,
    WritesLocal,
    Exec,
    ExternalSend,
    Destructive,
}

public enum CrystalParamType
{
    String,
    Path,
    Enum,
    Integer,
    Boolean,
}

public enum CrystalStringSafetyClass
{
    StrictToken,
    PlainText,
}

public enum CrystalSlotSafetyClass
{
    StrictToken,
    Path,
    Integer,
    Boolean,
}

public enum CrystalPreconditionKind
{
    FileExists,
    DirExists,
    EnvPresent,
    ToolAvailable,
    GitBranch,
}

public enum CrystalValueSource
{
    Input,
    PriorResult,
}

public enum CrystalBindingKind
{
    Direct,
    Template,
}

public static class CrystalWireNames
{
    public static string ToWire(CrystalMode mode) => mode switch
    {
        CrystalMode.VerifiedCompletion => "verified_completion",
        CrystalMode.EvidencePreparation => "evidence_preparation",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown CrystalMode.")
    };

    public static bool TryParseMode(string? value, out CrystalMode mode)
    {
        switch (value)
        {
            case "verified_completion": mode = CrystalMode.VerifiedCompletion; return true;
            case "evidence_preparation": mode = CrystalMode.EvidencePreparation; return true;
            default: mode = default; return false;
        }
    }

    public static string ToWire(CrystalSideEffect sideEffect) => sideEffect switch
    {
        CrystalSideEffect.ReadOnly => "read_only",
        CrystalSideEffect.WritesLocal => "writes_local",
        CrystalSideEffect.Exec => "exec",
        CrystalSideEffect.ExternalSend => "external_send",
        CrystalSideEffect.Destructive => "destructive",
        _ => throw new ArgumentOutOfRangeException(nameof(sideEffect), sideEffect, "Unknown CrystalSideEffect.")
    };

    public static bool TryParseSideEffect(string? value, out CrystalSideEffect sideEffect)
    {
        switch (value)
        {
            case "read_only": sideEffect = CrystalSideEffect.ReadOnly; return true;
            case "writes_local": sideEffect = CrystalSideEffect.WritesLocal; return true;
            case "exec": sideEffect = CrystalSideEffect.Exec; return true;
            case "external_send": sideEffect = CrystalSideEffect.ExternalSend; return true;
            case "destructive": sideEffect = CrystalSideEffect.Destructive; return true;
            default: sideEffect = default; return false;
        }
    }

    public static CrystalSideEffect FromToolSideEffect(ToolSideEffect sideEffect) => sideEffect switch
    {
        ToolSideEffect.ReadOnly => CrystalSideEffect.ReadOnly,
        ToolSideEffect.WritesLocal => CrystalSideEffect.WritesLocal,
        ToolSideEffect.ExecutionMetadata => CrystalSideEffect.WritesLocal,
        ToolSideEffect.Exec => CrystalSideEffect.Exec,
        ToolSideEffect.ExternalSend => CrystalSideEffect.ExternalSend,
        ToolSideEffect.Destructive => CrystalSideEffect.Destructive,
        _ => CrystalSideEffect.Destructive
    };

    public static string ToWire(CrystalParamType type) => type switch
    {
        CrystalParamType.String => "string",
        CrystalParamType.Path => "path",
        CrystalParamType.Enum => "enum",
        CrystalParamType.Integer => "integer",
        CrystalParamType.Boolean => "boolean",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown CrystalParamType.")
    };

    public static bool TryParseParamType(string? value, out CrystalParamType type)
    {
        switch (value)
        {
            case "string": type = CrystalParamType.String; return true;
            case "path": type = CrystalParamType.Path; return true;
            case "enum": type = CrystalParamType.Enum; return true;
            case "integer": type = CrystalParamType.Integer; return true;
            case "boolean": type = CrystalParamType.Boolean; return true;
            default: type = default; return false;
        }
    }

    public static string ToWire(CrystalStringSafetyClass safetyClass) => safetyClass switch
    {
        CrystalStringSafetyClass.StrictToken => "strict_token",
        CrystalStringSafetyClass.PlainText => "plain_text",
        _ => throw new ArgumentOutOfRangeException(nameof(safetyClass), safetyClass, "Unknown CrystalStringSafetyClass.")
    };

    public static bool TryParseStringSafetyClass(string? value, out CrystalStringSafetyClass safetyClass)
    {
        switch (value)
        {
            case "strict_token": safetyClass = CrystalStringSafetyClass.StrictToken; return true;
            case "plain_text": safetyClass = CrystalStringSafetyClass.PlainText; return true;
            default: safetyClass = default; return false;
        }
    }

    public static string ToWire(CrystalSlotSafetyClass safetyClass) => safetyClass switch
    {
        CrystalSlotSafetyClass.StrictToken => "strict_token",
        CrystalSlotSafetyClass.Path => "path",
        CrystalSlotSafetyClass.Integer => "integer",
        CrystalSlotSafetyClass.Boolean => "boolean",
        _ => throw new ArgumentOutOfRangeException(nameof(safetyClass), safetyClass, "Unknown CrystalSlotSafetyClass.")
    };

    public static bool TryParseSlotSafetyClass(string? value, out CrystalSlotSafetyClass safetyClass)
    {
        switch (value)
        {
            case "strict_token": safetyClass = CrystalSlotSafetyClass.StrictToken; return true;
            case "path": safetyClass = CrystalSlotSafetyClass.Path; return true;
            case "integer": safetyClass = CrystalSlotSafetyClass.Integer; return true;
            case "boolean": safetyClass = CrystalSlotSafetyClass.Boolean; return true;
            default: safetyClass = default; return false;
        }
    }

    public static string ToWire(CrystalPreconditionKind kind) => kind switch
    {
        CrystalPreconditionKind.FileExists => "file_exists",
        CrystalPreconditionKind.DirExists => "dir_exists",
        CrystalPreconditionKind.EnvPresent => "env_present",
        CrystalPreconditionKind.ToolAvailable => "tool_available",
        CrystalPreconditionKind.GitBranch => "git_branch",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown CrystalPreconditionKind.")
    };

    public static bool TryParsePreconditionKind(string? value, out CrystalPreconditionKind kind)
    {
        switch (value)
        {
            case "file_exists": kind = CrystalPreconditionKind.FileExists; return true;
            case "dir_exists": kind = CrystalPreconditionKind.DirExists; return true;
            case "env_present": kind = CrystalPreconditionKind.EnvPresent; return true;
            case "tool_available": kind = CrystalPreconditionKind.ToolAvailable; return true;
            case "git_branch": kind = CrystalPreconditionKind.GitBranch; return true;
            default: kind = default; return false;
        }
    }

    public static string ToWire(CrystalValueSource source) => source switch
    {
        CrystalValueSource.Input => "input",
        CrystalValueSource.PriorResult => "prior_result",
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, "Unknown CrystalValueSource.")
    };

    public static bool TryParseValueSource(string? value, out CrystalValueSource source)
    {
        switch (value)
        {
            case "input": source = CrystalValueSource.Input; return true;
            case "prior_result": source = CrystalValueSource.PriorResult; return true;
            default: source = default; return false;
        }
    }

    public static string ToWire(CrystalBindingKind kind) => kind switch
    {
        CrystalBindingKind.Direct => "direct",
        CrystalBindingKind.Template => "template",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown CrystalBindingKind.")
    };

    public static bool TryParseBindingKind(string? value, out CrystalBindingKind kind)
    {
        switch (value)
        {
            case "direct": kind = CrystalBindingKind.Direct; return true;
            case "template": kind = CrystalBindingKind.Template; return true;
            default: kind = default; return false;
        }
    }
}

/// <summary>Portable <c>crystal/0.1</c> procedure definition. Contains zero host CAS state or secrets.</summary>
public sealed record CrystalDocument
{
    public const string CurrentSpecVersion = "crystal/0.1";

    public string SpecVersion { get; init; } = CurrentSpecVersion;
    public required string Slug { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required CrystalMode Mode { get; init; }
    public IReadOnlyList<string>? Commands { get; init; }
    public IReadOnlyDictionary<string, CrystalParamSpec>? Parameters { get; init; }
    public IReadOnlyList<CrystalPrecondition>? Preconditions { get; init; }
    public required IReadOnlyList<CrystalStep> Steps { get; init; }
    public CrystalSafetyPolicy? Safety { get; init; }
    public CrystalOutputSpec? Output { get; init; }
    /// <summary>Opaque <c>x-*</c> top-level extension properties preserved losslessly on round-trip and never executed.</summary>
    public IReadOnlyDictionary<string, JsonNode?>? Extensions { get; init; }
}

public sealed record CrystalParamSpec
{
    public required CrystalParamType Type { get; init; }
    public string? Description { get; init; }
    public bool? Required { get; init; }
    public JsonNode? Default { get; init; }
    public string? Pattern { get; init; }
    public int? MaxLength { get; init; }
    public CrystalStringSafetyClass? SafetyClass { get; init; }
    public IReadOnlyList<string>? EnumValues { get; init; }
    public long? Minimum { get; init; }
    public long? Maximum { get; init; }

    public bool IsRequired => Required ?? (Default is null);

    public CrystalStringSafetyClass EffectiveStringSafetyClass => SafetyClass ?? CrystalStringSafetyClass.StrictToken;

    public int EffectiveMaxLength => Type switch
    {
        CrystalParamType.Path => MaxLength ?? 260,
        _ => MaxLength ?? 200
    };
}

public sealed record CrystalPrecondition
{
    public required CrystalPreconditionKind Kind { get; init; }
    public string? Path { get; init; }
    public string? Sha256 { get; init; }
    public long? MinBytes { get; init; }
    public string? Name { get; init; }
    public string? ToolId { get; init; }
    public string? Pattern { get; init; }
}

public sealed record CrystalValueRef
{
    public required CrystalValueSource Source { get; init; }
    public required string SourcePointer { get; init; }
    public int? StepIndex { get; init; }
    public CrystalSlotSafetyClass? SafetyClass { get; init; }
}

public sealed record CrystalBinding
{
    public required CrystalBindingKind Kind { get; init; }
    public required string TargetPointer { get; init; }
    public CrystalValueSource? Source { get; init; }
    public string? SourcePointer { get; init; }
    public int? StepIndex { get; init; }
    public string? Template { get; init; }
    public IReadOnlyDictionary<string, CrystalValueRef>? Slots { get; init; }

    public static CrystalBinding DirectInput(string targetPointer, string sourcePointer) => new()
    {
        Kind = CrystalBindingKind.Direct,
        TargetPointer = targetPointer,
        Source = CrystalValueSource.Input,
        SourcePointer = sourcePointer,
    };

    public static CrystalBinding DirectPriorResult(string targetPointer, int stepIndex, string sourcePointer) => new()
    {
        Kind = CrystalBindingKind.Direct,
        TargetPointer = targetPointer,
        Source = CrystalValueSource.PriorResult,
        SourcePointer = sourcePointer,
        StepIndex = stepIndex,
    };

    public static CrystalBinding CreateTemplate(
        string targetPointer,
        string template,
        IReadOnlyDictionary<string, CrystalValueRef> slots) => new()
    {
        Kind = CrystalBindingKind.Template,
        TargetPointer = targetPointer,
        Template = template,
        Slots = slots,
    };
}

public sealed record CrystalExpectations
{
    public int? ExitCode { get; init; }
    public string? OutputContains { get; init; }
    public string? OutputNotContains { get; init; }
    public IReadOnlyDictionary<string, JsonNode?>? JsonPointerEquals { get; init; }
    public IReadOnlyList<string>? JsonPointerExists { get; init; }
}

public sealed record CrystalStep
{
    public const int DefaultTimeoutSeconds = 120;
    public required string Id { get; init; }
    public required string ToolId { get; init; }
    public required CrystalSideEffect SideEffect { get; init; }
    public required JsonObject Arguments { get; init; }
    public IReadOnlyList<CrystalBinding>? Bindings { get; init; }
    public int TimeoutSeconds { get; init; } = DefaultTimeoutSeconds;
    public CrystalExpectations? Expectations { get; init; }
}

public sealed record CrystalSafetyPolicy
{
    public IReadOnlyList<CrystalSideEffect>? AllowedSideEffects { get; init; }
    public bool RequireConfirmation { get; init; }
}

public sealed record CrystalOutputSpec
{
    public required string SummaryTemplate { get; init; }
}

/// <summary>Portable tool descriptor used for RFC 8785 JCS <c>toolFingerprint</c> calculation.</summary>
public sealed record CrystalToolDescriptor(
    string ToolId,
    CrystalSideEffect SideEffect,
    JsonObject? InputSchema = null,
    string? ImplementationFingerprint = null)
{
    public static CrystalToolDescriptor FromToolDescriptor(ToolDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return new CrystalToolDescriptor(
            descriptor.ToolId,
            CrystalWireNames.FromToolSideEffect(descriptor.SideEffect),
            descriptor.InputSchema?.DeepClone().AsObject(),
            descriptor.ImplementationFingerprint);
    }
}

public sealed record CrystalStepOutcome(
    string StepId,
    string? InvocationId,
    bool WasDispatched,
    bool OutcomeUncertain,
    int? ExitCode,
    bool TimedOut,
    bool Passed,
    string? FailureMessage,
    string? ScrubbedTailSnippet);

public sealed record CrystalRepairPacket(
    string Slug,
    string Name,
    string Description,
    Guid? FailedRevisionId,
    string FailureCode,
    int? FailedStepIndex,
    string? FailedStepId,
    IReadOnlyList<CrystalStepOutcome> ObservedOutcomes,
    CrystalDocument PreviousDefinition);

public sealed record CrystalEvidenceItem(
    string StepId,
    string ToolId,
    JsonNode? Result);

public sealed record CrystalEvidenceEnvelope(
    string Crystal,
    string Mode,
    IReadOnlyList<CrystalEvidenceItem> Evidence);

public sealed record CrystalCompletionEnvelope(
    string Crystal,
    string Mode,
    bool Passed,
    string Summary,
    int StepCount,
    int LlmTokens = 0);

public sealed record CrystalRunResult(
    bool Succeeded,
    string? FailureCode,
    string? FailureMessage,
    bool CallerError,
    Guid? RevisionId,
    long HistoryVersion,
    CrystalCompletionEnvelope? Completion = null,
    CrystalEvidenceEnvelope? Evidence = null,
    CrystalRepairPacket? RepairPacket = null,
    IReadOnlyList<CrystalStepOutcome>? Outcomes = null);

public sealed record CrystalValidationResult(
    bool IsValid,
    IReadOnlyList<string> Errors,
    string? FirstFailureCode = null);

public sealed record CrystalImportResult(
    bool Succeeded,
    Guid? RevisionId,
    long HistoryVersion,
    string? FailureCode,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> QueriedEnvVars);
