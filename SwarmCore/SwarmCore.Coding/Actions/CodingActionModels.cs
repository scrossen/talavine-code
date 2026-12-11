using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SwarmCore.Agent.Procedures;

namespace SwarmCore.Coding.Actions;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CodingActionScope
{
    Global,
    Project,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CodingActionKind
{
    Commands,
    CSharp,
    BuiltIn,
    Crystal,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CodingActionPlacementSurface
{
    Sidebar,
    AfterResult,
    Rail,
    Slash,
    Agent,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CodingActionCondition
{
    Always,
    HasChanges,
    HasWorktree,
    AfterFailedBuild,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CodingActionRunStatus
{
    Running,
    Succeeded,
    Failed,
    Canceled,
    BackgroundRunning,
    NeedsInput,
    NeedsApproval,
}

/// <summary>Where an action appears in the UI and under what session condition.</summary>
public sealed record CodingActionPlacement(
    CodingActionPlacementSurface Surface,
    CodingActionCondition When = CodingActionCondition.Always,
    int Order = 0);

/// <summary>A typed runtime input for an action. Required parameters without defaults prompt only on click.</summary>
public sealed record CodingActionParameter(
    string Name,
    string? Description = null,
    string Type = "string",
    bool Required = false,
    string? DefaultValue = null,
    IReadOnlyList<string>? Choices = null);

/// <summary>One deterministic shell/process step in a command-pipeline action.</summary>
public sealed record CodingActionCommandStep(
    string Executable,
    IReadOnlyList<string>? Arguments = null,
    string? Name = null,
    string? WorkingDirectory = null,
    bool Background = false,
    bool ContinueOnError = false,
    int? TimeoutSeconds = null,
    IReadOnlyDictionary<string, string>? Environment = null);

/// <summary>
/// Optional model override for micro-LLM calls inside an action (<c>ctx.AskAiAsync</c>).
/// When left null, the host uses the current session's selected model (or the default model outside a session).
/// </summary>
public sealed record CodingActionLlmOptions(
    string? Lane = null,
    string? Provider = null,
    string? Model = null,
    int MaxTokens = 1024);

/// <summary>Optional LLM synthesis guidance extracted from <c>x-synthesis</c> and/or a sibling <c>SKILL.md</c> for <c>evidence_preparation</c> Crystals.</summary>
public sealed record CrystalSynthesisGuidance(
    string? Instructions = null,
    string? SkillPath = null,
    string? SkillContent = null,
    string? SourceLabel = null);

/// <summary>Approval inspection metadata surfaced before running an untrusted repository Crystal.</summary>
public sealed record CrystalApprovalSummary(
    IReadOnlyList<string> SideEffects,
    IReadOnlyList<string> EnvPresentVars,
    string? SynthesisPreview = null,
    string? SkillPath = null);

/// <summary>A user-authored, project-shared, or default-installed Talavine Code Crystal.</summary>
public sealed record CodingActionDefinition
{
    public const string BuildRunTestActionId = "build-run-test";
    public const string ProjectCommandsBuiltInHandler = "project-commands";

    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public CodingActionScope Scope { get; init; } = CodingActionScope.Project;
    public CodingActionKind Kind { get; init; } = CodingActionKind.Commands;
    public string? BuiltInHandler { get; init; }
    public IReadOnlyList<CodingActionCommandStep>? Steps { get; init; }
    public string? Script { get; init; }
    /// <summary>Portable <c>crystal/0.1</c> JSON document when <see cref="Kind"/> is <see cref="CodingActionKind.Crystal"/>.</summary>
    public string? CrystalJson { get; init; }
    public IReadOnlyList<CodingActionParameter> Parameters { get; init; } = [];
    public IReadOnlyList<CodingActionPlacement> Placements { get; init; } = [];
    public IReadOnlyList<string> SecretRefs { get; init; } = [];
    public CodingActionLlmOptions? Llm { get; init; }
    public bool AgentCallable { get; init; }
    // Legacy metadata for portable export and existing definitions. Local runs are monitored.
    public int TimeoutSeconds { get; init; }
    public string? Icon { get; init; }
    public long Revision { get; init; } = 1;
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; init; } = DateTimeOffset.UtcNow;

    [JsonIgnore] public string? SourcePath { get; init; }
    [JsonIgnore] public bool IsDefaultInstalled { get; init; }
    [JsonIgnore] public string? SynthesisSkillSha256 { get; init; }

    /// <summary>Stable SHA-256 fingerprint of executable content (plus linked synthesis skill content, if any) for repository approval checks.</summary>
    public string ComputeContentSha256()
    {
        if (Kind == CodingActionKind.Crystal && !string.IsNullOrWhiteSpace(CrystalJson))
        {
            string baseSha;
            try
            {
                var node = JsonNode.Parse(CrystalJson, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
                baseSha = node is not null
                    ? CrystalJcsCanonicalizer.Sha256HexLower(node)
                    : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CrystalJson))).ToLowerInvariant();
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                // Fall back to deterministic UTF-8 SHA-256 of the raw text when malformed.
                baseSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CrystalJson))).ToLowerInvariant();
            }

            if (!string.IsNullOrWhiteSpace(SynthesisSkillSha256))
            {
                var combined = $"{baseSha}:skill:{SynthesisSkillSha256.Trim().ToLowerInvariant()}";
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(combined))).ToLowerInvariant();
            }
            return baseSha;
        }

        var normalizedParameters = Parameters
            .Select(p => new
            {
                Name = p.Name?.Trim() ?? "",
                Type = string.IsNullOrWhiteSpace(p.Type) ? "string" : p.Type.Trim().ToLowerInvariant(),
                p.Required,
                p.DefaultValue,
                Choices = p.Choices is { Count: > 0 } ? p.Choices.ToArray() : null,
            })
            .ToArray();

        var payload = JsonSerializer.Serialize(new
        {
            Id,
            Kind,
            BuiltInHandler,
            Steps,
            Script,
            Parameters = normalizedParameters,
            SecretRefs,
            Llm,
            TimeoutSeconds,
        }, CodingActionJson.Options);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    public bool HasPlacement(CodingActionPlacementSurface surface)
        => Placements.Any(p => p.Surface == surface);
}

/// <summary>Personal UI placement override stored in user profile data so pinning a shared project action does not dirty Git.</summary>
public sealed record CodingActionPlacementOverride(
    string ActionId,
    CodingActionScope Scope,
    string? RepositoryKey,
    IReadOnlyList<CodingActionPlacement> Placements,
    bool Hidden = false,
    DateTimeOffset UpdatedUtc = default);

/// <summary>A resolved action ready for UI rendering, slash dispatch, or execution.</summary>
public sealed record CodingActionResolved(
    CodingActionDefinition Definition,
    IReadOnlyList<CodingActionPlacement> EffectivePlacements,
    bool HasPersonalPlacementOverride,
    bool Hidden,
    bool NeedsRepoApproval,
    string ContentSha256)
{
    public string Id => Definition.Id;
    public string Name => Definition.Name;
    public string Description => Definition.Description;
    public CodingActionScope Scope => Definition.Scope;
    public CodingActionKind Kind => Definition.Kind;
    public bool IsDefaultInstalled => Definition.IsDefaultInstalled;

    public CodingActionPlacement? FindPlacement(CodingActionPlacementSurface surface)
        => Hidden ? null : EffectivePlacements.FirstOrDefault(p => p.Surface == surface);

    public bool MatchesSurface(CodingActionPlacementSurface surface, CodingActionSurfaceContext context)
    {
        if (Hidden) return false;
        var placement = FindPlacement(surface);
        if (placement is null) return false;
        return placement.When switch
        {
            CodingActionCondition.Always => true,
            CodingActionCondition.HasChanges => context.HasChanges,
            CodingActionCondition.HasWorktree => context.HasWorktree,
            CodingActionCondition.AfterFailedBuild => context.AfterFailedBuild,
            _ => true,
        };
    }

    public bool SupportsSlash =>
        !Hidden && (EffectivePlacements.Any(p => p.Surface == CodingActionPlacementSurface.Slash)
            || Definition.Kind != CodingActionKind.BuiltIn);
}

/// <summary>Live session facts used to evaluate conditional placements like <see cref="CodingActionCondition.HasChanges"/>.</summary>
public sealed record CodingActionSurfaceContext(
    bool HasChanges = false,
    bool HasWorktree = false,
    bool AfterFailedBuild = false);

public sealed record CodingActionRunRequest
{
    public required string ActionId { get; init; }
    public CodingActionScope? Scope { get; init; }
    public string? RepositoryRoot { get; init; }
    public string? WorkingRoot { get; init; }
    public string? SessionId { get; init; }
    public string? SessionLane { get; init; }
    public string? SessionModel { get; init; }
    public IReadOnlyDictionary<string, string>? Arguments { get; init; }
    public bool DryRun { get; init; }
    public bool BypassRepoApproval { get; init; }
    /// <summary>True when a human explicitly clicked Run or invoked a slash command; false for autonomous agent/headless calls.</summary>
    public bool IsUserInitiated { get; init; }
    /// <summary>True when the user explicitly confirmed a per-invocation confirmation gate (e.g. Crystal <c>safety.requireConfirmation</c>).</summary>
    public bool Confirmed { get; init; }
}

public sealed record CodingActionRunProgress
{
    public required string RunId { get; init; }
    public required string ActionId { get; init; }
    public required string ActionName { get; init; }
    public CodingActionScope Scope { get; init; }
    public CodingActionKind Kind { get; init; }
    public string? SessionId { get; init; }
    public string? RepositoryRoot { get; init; }
    public CodingActionRunStatus Status { get; init; }
    public string? StepLabel { get; init; }
    public string Output { get; init; } = "";
    public string? Summary { get; init; }
    public string? Error { get; init; }
    public string? BackgroundShellId { get; init; }
    public int LlmCalls { get; init; }
    public DateTimeOffset StartedUtc { get; init; }
    public DateTimeOffset? LastActivityUtc { get; init; }
    public DateTimeOffset? EndedUtc { get; init; }
    public IReadOnlyList<CodingActionParameter>? MissingParameters { get; init; }
    public string? ApprovalSha256 { get; init; }
    /// <summary>True when the run is paused waiting for a per-invocation confirmation (distinct from one-time repo approval).</summary>
    public bool NeedsConfirmation { get; init; }
    /// <summary>Scrubbed arguments bound to this run so UI approval/confirmation buttons preserve user-submitted inputs.</summary>
    public IReadOnlyDictionary<string, string>? PendingArguments { get; init; }
    /// <summary>Optional machine-readable <c>crystal/0.1</c> failure code when a Crystal action fails or drifts.</summary>
    public string? FailureCode { get; init; }
    /// <summary>Optional scrubbed <c>crystal/0.1</c> repair packet for agent-assisted repair after drift.</summary>
    public CrystalRepairPacket? RepairPacket { get; init; }
    /// <summary>True once the user dismissed this finished run or handed it off to an agent.</summary>
    public bool Dismissed { get; init; }
    /// <summary>True once this failed run was handed off to an agent via "Fix with Agent" / "Clarify / Repair in chat".</summary>
    public bool HandedOffToAgent { get; init; }
    /// <summary>Optional session ID where the agent handoff for this failed run was sent.</summary>
    public string? HandedOffSessionId { get; init; }
    /// <summary>Portable <c>crystal/0.1</c> execution mode when running a Crystal.</summary>
    public CrystalMode? CrystalMode { get; init; }
    /// <summary>Scrubbed evidence envelope returned by an <c>evidence_preparation</c> Crystal.</summary>
    public CrystalEvidenceEnvelope? Evidence { get; init; }
    /// <summary>Approved synthesis guidance (<c>x-synthesis</c> / sibling <c>SKILL.md</c>) for chat handoff.</summary>
    public CrystalSynthesisGuidance? SynthesisGuidance { get; init; }
    /// <summary>Declared side effects, environment variables, and synthesis preview surfaced during repo approval.</summary>
    public CrystalApprovalSummary? ApprovalSummary { get; init; }

    public bool IsActive => Status is CodingActionRunStatus.Running or CodingActionRunStatus.BackgroundRunning;
    public TimeSpan Elapsed => (EndedUtc ?? DateTimeOffset.UtcNow) - StartedUtc;
}

public sealed record CodingActionRunResult(
    string RunId,
    string ActionId,
    string ActionName,
    CodingActionScope Scope,
    CodingActionRunStatus Status,
    string Output,
    string? Summary,
    string? Error,
    string? BackgroundShellId,
    int LlmCalls,
    TimeSpan Duration,
    IReadOnlyList<CodingActionParameter>? MissingParameters = null,
    string? ApprovalSha256 = null,
    string? FailureCode = null,
    CrystalRepairPacket? RepairPacket = null,
    bool NeedsConfirmation = false,
    CrystalMode? CrystalMode = null,
    CrystalEvidenceEnvelope? Evidence = null,
    CrystalSynthesisGuidance? SynthesisGuidance = null,
    CrystalApprovalSummary? ApprovalSummary = null)
{
    public bool Succeeded => Status is CodingActionRunStatus.Succeeded or CodingActionRunStatus.BackgroundRunning;
}

public sealed record CodingActionLlmRequest(
    string Prompt,
    string? Input,
    string? SessionLane,
    string? SessionModel,
    CodingActionLlmOptions? ActionOverride,
    int MaxTokens);

public static partial class CodingActionIds
{
    private const int MaxLength = 64;

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.Compiled)]
    private static partial Regex ValidIdPattern();

    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var sb = new StringBuilder(raw.Length);
        var prevDash = false;
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if (ch is '-' or '_' or ' ' or '/' or '.')
            {
                if (sb.Length > 0 && !prevDash)
                {
                    sb.Append(ch == '_' ? '_' : '-');
                    prevDash = true;
                }
            }
        }
        var result = sb.ToString().Trim('-', '_');
        if (result.Length == 0) return null;
        if (result.Length > MaxLength) result = result[..MaxLength].TrimEnd('-', '_');
        return ValidIdPattern().IsMatch(result) ? result : null;
    }

    public static bool IsValid(string? id)
        => !string.IsNullOrWhiteSpace(id) && ValidIdPattern().IsMatch(id);

    /// <summary>Default-installed Build / Run / Test action. Can be repinned, hidden, or replaced by the user.</summary>
    public static CodingActionDefinition CreateDefaultBuildRunTest() => new()
    {
        Id = CodingActionDefinition.BuildRunTestActionId,
        Name = "Build / Run / Test",
        Description = "Discover, build, run, or test this project in the current checkout.",
        Scope = CodingActionScope.Global,
        Kind = CodingActionKind.BuiltIn,
        BuiltInHandler = CodingActionDefinition.ProjectCommandsBuiltInHandler,
        Placements =
        [
            new(CodingActionPlacementSurface.AfterResult, CodingActionCondition.HasChanges, Order: 0),
            new(CodingActionPlacementSurface.Rail, CodingActionCondition.Always, Order: 10),
            new(CodingActionPlacementSurface.Slash, CodingActionCondition.Always, Order: 0),
        ],
        AgentCallable = false,
        Icon = "▷",
        Revision = 1,
        CreatedUtc = DateTimeOffset.UnixEpoch,
        UpdatedUtc = DateTimeOffset.UnixEpoch,
        IsDefaultInstalled = true,
    };
}

public static class CodingActionJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
