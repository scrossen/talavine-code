using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SwarmCore.Abstractions.Security;
using SwarmCore.Agent.Procedures;

namespace SwarmCore.Coding.Actions;

public sealed record CodingCrystalDistillationTurn(string Role, string Text);

public sealed record CodingCrystalDistillationToolCall(
    string ToolId,
    string? ArgumentsJson,
    string? ResultSnippet,
    bool Succeeded);

public sealed record CodingCrystalDistillationRequest(
    IReadOnlyList<CodingCrystalDistillationTurn> Turns,
    IReadOnlyList<CodingCrystalDistillationToolCall> ToolCalls,
    string? UserHint = null,
    string? RepositoryRoot = null,
    string? SessionLane = null,
    string? SessionModel = null,
    CodingActionScope? PreferredScope = null);

public sealed record CodingCrystalDistillationDraft(
    CodingActionDefinition Definition,
    CrystalMode? CrystalMode,
    string Rationale,
    IReadOnlyList<string> DeterministicStepsSummary,
    IReadOnlyList<string> LlmJudgmentSummary,
    CrystalApprovalSummary ApprovalSummary,
    CrystalSynthesisGuidance? SynthesisGuidance = null);

public sealed record CodingCrystalDistillationResult(
    bool Success,
    string Message,
    CodingCrystalDistillationDraft? Draft = null,
    TimeSpan Elapsed = default,
    string? Error = null);

/// <summary>
/// On-demand chat-to-Crystal distiller (<c>/crystallize</c> or "Turn this chat into a Crystal").
/// Scrubs session history and verified tool receipts, prompts the model to separate what can be
/// deterministic (0 tokens) from what still requires LLM judgment, validates the candidate
/// (<c>crystal/0.1</c> schema or Roslyn C# + Zero-Secret checks), and returns a preview draft
/// without auto-saving.
/// </summary>
public sealed class CodingCrystalDistillationService(
    CodingActionScriptHost scriptHost,
    Func<ICodingActionLlmCallback?> llmFactory)
{
    private const int MaxTranscriptChars = 12_000;
    private const int MaxToolReceipts = 24;

    public async Task<CodingCrystalDistillationResult> DistillAsync(
        CodingCrystalDistillationRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sw = Stopwatch.StartNew();

        if ((request.Turns is null || request.Turns.Count == 0)
            && (request.ToolCalls is null || request.ToolCalls.Count == 0)
            && string.IsNullOrWhiteSpace(request.UserHint))
        {
            return new CodingCrystalDistillationResult(
                false,
                "Nothing in this chat yet to distill into a Crystal.",
                Elapsed: sw.Elapsed,
                Error: "Empty conversation.");
        }

        var llm = llmFactory();
        if (llm is null)
        {
            return new CodingCrystalDistillationResult(
                false,
                "No AI model is configured yet. Open Settings to connect a provider or Ollama.",
                Elapsed: sw.Elapsed,
                Error: "No LLM callback available.");
        }

        var systemPrompt = BuildDistillationSystemPrompt(request);
        var userPayload = BuildScrubbedSessionContext(request);

        string raw;
        try
        {
            raw = await llm.CompleteAsync(new CodingActionLlmRequest(
                systemPrompt,
                userPayload,
                request.SessionLane,
                request.SessionModel,
                ActionOverride: null,
                MaxTokens: 3072), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new CodingCrystalDistillationResult(
                false,
                "Could not reach the AI model: " + ex.Message,
                Elapsed: sw.Elapsed,
                Error: ex.Message);
        }

        var plan = TryParsePlan(raw, out var parseError);
        if (plan is null)
        {
            try
            {
                var repaired = await llm.CompleteAsync(new CodingActionLlmRequest(
                    systemPrompt + "\n\nYour previous reply was not valid JSON (" + parseError + "). Reply with ONLY one raw JSON object, no markdown fences or prose.",
                    userPayload,
                    request.SessionLane,
                    request.SessionModel,
                    ActionOverride: null,
                    MaxTokens: 3072), ct).ConfigureAwait(false);
                plan = TryParsePlan(repaired, out parseError);
            }
            catch (Exception ex)
            {
                return new CodingCrystalDistillationResult(
                    false,
                    "Crystal distillation failed: " + ex.Message,
                    Elapsed: sw.Elapsed,
                    Error: ex.Message);
            }
        }

        if (plan is null)
        {
            return new CodingCrystalDistillationResult(
                false,
                "Could not parse the distilled Crystal draft: " + parseError,
                Elapsed: sw.Elapsed,
                Error: parseError);
        }

        var input = plan.Crystal ?? plan.Action;
        if (input is null || string.IsNullOrWhiteSpace(input.Id) || string.IsNullOrWhiteSpace(input.Name))
        {
            return new CodingCrystalDistillationResult(
                false,
                "Distilled Crystal draft is missing an id or name.",
                Elapsed: sw.Elapsed,
                Error: "Missing id/name.");
        }

        var id = CodingActionIds.Normalize(input.Id);
        if (id is null)
        {
            return new CodingCrystalDistillationResult(
                false,
                $"Distilled Crystal id '{input.Id}' is invalid.",
                Elapsed: sw.Elapsed,
                Error: "Invalid id.");
        }

        var explicitScope = CodingActionPromptBuilder.TryDetectExplicitScope(request.UserHint);
        CodingActionScope scope;
        if (explicitScope is { } requestedScope)
            scope = requestedScope;
        else if (request.PreferredScope is { } preferredScope)
            scope = preferredScope;
        else if (CodingActionParsing.TryParseScope(input.Scope, out var parsedScope))
            scope = parsedScope;
        else
            scope = string.IsNullOrWhiteSpace(request.RepositoryRoot) ? CodingActionScope.Global : CodingActionScope.Project;
        if (scope == CodingActionScope.Project && string.IsNullOrWhiteSpace(request.RepositoryRoot))
            scope = CodingActionScope.Global;

        var kind = CodingActionParsing.TryParseKind(input.Kind, out var parsedKind)
            ? parsedKind
            : (!string.IsNullOrWhiteSpace(input.CrystalJson)
                ? CodingActionKind.Crystal
                : (!string.IsNullOrWhiteSpace(input.Script) ? CodingActionKind.CSharp : CodingActionKind.Commands));
        if (kind == CodingActionKind.BuiltIn) kind = CodingActionKind.Crystal;

        string? crystalJson = null;
        CrystalDocument? parsedCrystalDoc = null;
        string? script = input.Script;
        IReadOnlyList<CodingActionCommandStep>? steps = null;
        CrystalSynthesisGuidance? synthesisGuidance = null;

        if (kind == CodingActionKind.Crystal)
        {
            var candidateJson = input.CrystalJson;
            if (string.IsNullOrWhiteSpace(candidateJson))
            {
                return new CodingCrystalDistillationResult(
                    false,
                    "Distilled Crystal draft is missing crystalJson.",
                    Elapsed: sw.Elapsed,
                    Error: "Missing crystalJson.");
            }

            if (!CrystalCodec.TryParse(candidateJson, out parsedCrystalDoc, out var crystalValidation) || parsedCrystalDoc is null)
            {
                // One fast schema repair attempt if the model made a minor crystal/0.1 schema mistake.
                var schemaErr = $"{crystalValidation.FirstFailureCode ?? "schema_invalid"}: {string.Join("; ", crystalValidation.Errors)}";
                try
                {
                    var fixedRaw = await llm.CompleteAsync(new CodingActionLlmRequest(
                        systemPrompt + $"\n\nYour crystal/0.1 JSON failed validation ({schemaErr}). Fix crystalJson and return ONLY the corrected raw JSON object.",
                        candidateJson,
                        request.SessionLane,
                        request.SessionModel,
                        ActionOverride: null,
                        MaxTokens: 3072), ct).ConfigureAwait(false);
                    var repairedPlan = TryParsePlan(fixedRaw, out _);
                    var repairedInput = repairedPlan?.Crystal ?? repairedPlan?.Action;
                    if (repairedInput?.CrystalJson is { } nextJson
                        && CrystalCodec.TryParse(nextJson, out var nextDoc, out var nextVal)
                        && nextDoc is not null)
                    {
                        parsedCrystalDoc = nextDoc;
                        crystalValidation = nextVal;
                        if (repairedPlan?.DeterministicSteps is { Count: > 0 })
                            plan = plan with { DeterministicSteps = repairedPlan.DeterministicSteps };
                        if (repairedPlan?.LlmJudgmentSteps is { Count: > 0 })
                            plan = plan with { LlmJudgmentSteps = repairedPlan.LlmJudgmentSteps };
                    }
                    else
                    {
                        return new CodingCrystalDistillationResult(
                            false,
                            $"Distilled crystal/0.1 failed validation ({crystalValidation.FirstFailureCode ?? "schema_invalid"}): {string.Join("; ", crystalValidation.Errors)}",
                            Elapsed: sw.Elapsed,
                            Error: schemaErr);
                    }
                }
                catch (Exception ex)
                {
                    return new CodingCrystalDistillationResult(
                        false,
                        $"Distilled crystal/0.1 failed validation ({schemaErr}): {ex.Message}",
                        Elapsed: sw.Elapsed,
                        Error: ex.Message);
                }
            }

            if (!CodingActionCrystalBridge.TryExtractSynthesisGuidance(
                    parsedCrystalDoc,
                    sourcePath: null,
                    workingRoot: request.RepositoryRoot,
                    protectedPaths: null,
                    out synthesisGuidance,
                    out _,
                    out var synthError))
            {
                return new CodingCrystalDistillationResult(
                    false,
                    synthError ?? "Distilled Crystal synthesis guidance failed security validation.",
                    Elapsed: sw.Elapsed,
                    Error: synthError);
            }

            crystalJson = CrystalCodec.Serialize(parsedCrystalDoc, indented: true);
        }
        else if (kind == CodingActionKind.CSharp)
        {
            var (ok, compileError) = scriptHost.Validate(script);
            if (!ok)
            {
                var fixPrompt = $"""
                    Fix the C# script for Talavine Code Crystal '{input.Name}' (`{id}`).
                    Roslyn error:
                    {compileError}

                    Return ONLY the fixed C# script body (no JSON wrapper, no markdown fences).
                    Available ctx API:
                    {CodingActionPrompts.CtxApiCheatSheet}
                    """;
                var fixedRaw = await llm.CompleteAsync(new CodingActionLlmRequest(
                    fixPrompt,
                    script ?? "",
                    request.SessionLane,
                    request.SessionModel,
                    ActionOverride: null,
                    MaxTokens: 2048), ct).ConfigureAwait(false);
                script = StripCodeFences(fixedRaw);
                var (ok2, err2) = scriptHost.Validate(script);
                if (!ok2)
                {
                    return new CodingCrystalDistillationResult(
                        false,
                        "Distilled C# script did not compile: " + err2,
                        Elapsed: sw.Elapsed,
                        Error: err2);
                }
            }
        }
        else if (kind == CodingActionKind.Commands)
        {
            steps = (input.Steps ?? [])
                .Select(s => new CodingActionCommandStep(s.Executable, s.Arguments, s.Name, s.WorkingDirectory, s.Background, s.ContinueOnError, s.TimeoutSeconds, s.Environment))
                .ToArray();
            if (steps.Count == 0)
            {
                return new CodingCrystalDistillationResult(
                    false,
                    "Distilled command Crystal has no steps.",
                    Elapsed: sw.Elapsed,
                    Error: "No steps.");
            }
        }

        var placements = ParsePlacements(input.Placements, [
            new CodingActionPlacement(CodingActionPlacementSurface.Slash),
            new CodingActionPlacement(CodingActionPlacementSurface.Sidebar),
        ]);
        if (!placements.Any(p => p.Surface == CodingActionPlacementSurface.Slash))
            placements = [.. placements, new CodingActionPlacement(CodingActionPlacementSurface.Slash)];

        var parameters = input.Parameters is { Count: > 0 }
            ? input.Parameters.Select(p => new CodingActionParameter(p.Name, p.Description, p.Type ?? "string", p.Required, p.DefaultValue, p.Choices)).ToArray()
            : (parsedCrystalDoc is not null
                ? CodingActionCrystalBridge.MapCrystalParameters(parsedCrystalDoc)
                : []);

        var llmOptions = input.Llm is not null && (!string.IsNullOrWhiteSpace(input.Llm.Lane) || !string.IsNullOrWhiteSpace(input.Llm.Provider) || !string.IsNullOrWhiteSpace(input.Llm.Model))
            ? new CodingActionLlmOptions(input.Llm.Lane, input.Llm.Provider, input.Llm.Model, input.Llm.MaxTokens ?? 1024)
            : null;

        var def = new CodingActionDefinition
        {
            Id = id,
            Name = input.Name.Trim(),
            Description = input.Description?.Trim() ?? parsedCrystalDoc?.Description ?? "",
            Scope = scope,
            Kind = kind,
            Steps = kind == CodingActionKind.Commands ? steps : null,
            Script = kind == CodingActionKind.CSharp ? script : null,
            CrystalJson = kind == CodingActionKind.Crystal ? crystalJson : null,
            Parameters = parameters,
            Placements = placements,
            SecretRefs = input.SecretRefs ?? [],
            Llm = llmOptions,
            AgentCallable = input.AgentCallable ?? placements.Any(p => p.Surface == CodingActionPlacementSurface.Agent),
            TimeoutSeconds = Math.Clamp(input.TimeoutSeconds ?? 0, 0, 3600),
            Icon = input.Icon ?? (kind == CodingActionKind.Crystal ? "◆" : null),
        };

        var (secretOk, secretError) = CodingActionCrystalBridge.ValidateNoHardcodedSecrets(def);
        if (!secretOk)
        {
            return new CodingCrystalDistillationResult(
                false,
                secretError ?? "Distilled Crystal failed Zero-Secret validation.",
                Elapsed: sw.Elapsed,
                Error: secretError);
        }

        var approvalSummary = CodingActionCrystalBridge.BuildApprovalSummary(def, request.RepositoryRoot, protectedPaths: null);
        var deterministic = (plan.DeterministicSteps ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => CredentialPatterns.Scrub(s.Trim(), "[redacted]"))
            .ToArray();
        var judgment = (plan.LlmJudgmentSteps ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => CredentialPatterns.Scrub(s.Trim(), "[redacted]"))
            .ToArray();
        var rationale = CredentialPatterns.Scrub(
            string.IsNullOrWhiteSpace(plan.Rationale)
                ? (plan.Summary ?? $"Distilled '{def.Name}' from this conversation.")
                : plan.Rationale.Trim(),
            "[redacted]");

        var draft = new CodingCrystalDistillationDraft(
            Definition: def,
            CrystalMode: parsedCrystalDoc?.Mode,
            Rationale: rationale,
            DeterministicStepsSummary: deterministic,
            LlmJudgmentSummary: judgment,
            ApprovalSummary: approvalSummary,
            SynthesisGuidance: synthesisGuidance);

        return new CodingCrystalDistillationResult(
            true,
            $"Ready to review Crystal '{def.Name}' (/{def.Id}). Confirm to save.",
            draft,
            sw.Elapsed);
    }

    private static string BuildDistillationSystemPrompt(CodingCrystalDistillationRequest request)
    {
        var defaultScope = request.PreferredScope
            ?? (string.IsNullOrWhiteSpace(request.RepositoryRoot) ? CodingActionScope.Global : CodingActionScope.Project);
        if (defaultScope == CodingActionScope.Project && string.IsNullOrWhiteSpace(request.RepositoryRoot))
            defaultScope = CodingActionScope.Global;

        return $$"""
            You distill a chat session into a reusable Talavine Code Crystal.
            Reply with ONLY ONE raw JSON object (no markdown fences, no prose outside JSON).

            CRITICAL DESIGN JUDGMENT — Deterministic vs. LLM Judgment:
            Inspect the conversation and verified tool calls carefully and decide WHICH parts are genuinely repeatable and deterministic (0 tokens) vs. WHICH parts require LLM judgment, disambiguation, or synthesis:
            1. Keep unambiguous, repeatable commands/reads deterministic (0 tokens):
               - Use `kind: "crystal"` (`crystal/0.1`) with `mode: "verified_completion"` when the entire task is deterministic (e.g. build, test, lint, package, git checks).
            2. When the workflow has deterministic baseline gathering PLUS judgment, disambiguation, or prose synthesis:
               - Use `kind: "crystal"` (`crystal/0.1`) with `mode: "evidence_preparation"` and `"x-synthesis": { "instructions": "..." }`.
               - Only put strictly repeatable, unambiguous read/lookup steps in `steps` (do NOT force fuzzy or multi-branch searches into rigid shell steps!). Put the ambiguous matching, disambiguation (e.g. asking the user if multiple records match), edge-case judgment, and final response drafting into `x-synthesis.instructions` and list them in `llmJudgmentSteps`.
            3. Use `kind: "csharp"` ONLY when complex branching, loops, background processes, or mid-pipeline `ctx.AskAiAsync` calls are truly required.
            4. NEVER hardcode secrets, API keys, passwords, or tokens anywhere (including `x-synthesis`). Use `env_present` preconditions for `crystal/0.1` or `ctx.SecretAsync("name")` for `csharp`.

            Open repository: {{(string.IsNullOrWhiteSpace(request.RepositoryRoot) ? "(none)" : request.RepositoryRoot)}}
            Default target scope: {{defaultScope.ToString().ToLowerInvariant()}}

            Output JSON schema:
            {
              "rationale": "1-2 sentences explaining why this split between deterministic steps and LLM judgment fits the task",
              "deterministicSteps": [ "Bullet describing each deterministic 0-token step" ],
              "llmJudgmentSteps": [ "Bullet describing each step left to LLM judgment (empty array if fully deterministic)" ],
              "crystal": {
                "id": "kebab-case-id",
                "name": "Short Crystal Name",
                "description": "One-sentence description",
                "scope": "project" | "global",
                "kind": "crystal" | "csharp" | "commands",
                "crystalJson": "escaped JSON string of a valid crystal/0.1 document (when kind='crystal')",
                "script": "C# script body (only when kind='csharp')",
                "steps": [ { "name": "...", "executable": "...", "arguments": ["..."] } ],
                "parameters": [ { "name": "param", "description": "...", "type": "string", "required": true } ],
                "placements": [ { "surface": "slash", "when": "always" }, { "surface": "sidebar", "when": "always" } ]
              }
            }

            Valid crystal/0.1 rules when kind='crystal':
            - Required fields: specVersion ("crystal/0.1"), slug (^[a-z0-9][a-z0-9-]{1,47}$), name, description, mode ("verified_completion" or "evidence_preparation"), steps (1..32).
            - Each step needs: id, toolId (e.g. "shell.exec", "fs.read_file", "fs.list_files", "git.status", "git.diff"), sideEffect ("read_only", "writes_local", "exec"), arguments (object; for shell.exec use { "fileName": "...", "argumentList": [...] }).
            - Optional top-level x-synthesis: { "instructions": "..." }.
            - Bind runtime inputs cleanly with bindings (`kind: "direct"` or `kind: "template"` with `{{"{{param}}"}}` and `slots`).

            Available C# `ctx` API (only if kind='csharp'):
            {{CodingActionPrompts.CtxApiCheatSheet}}
            """;
    }

    private static string BuildScrubbedSessionContext(CodingCrystalDistillationRequest request)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(request.UserHint))
        {
            sb.AppendLine("User request / hint:");
            sb.AppendLine(CredentialPatterns.Scrub(request.UserHint.Trim(), "[redacted]"));
            sb.AppendLine();
        }

        if (request.ToolCalls is { Count: > 0 })
        {
            sb.AppendLine("Observed tool calls:");
            foreach (var call in request.ToolCalls.TakeLast(MaxToolReceipts))
            {
                var status = call.Succeeded ? "ok" : "error";
                var args = Truncate(CredentialPatterns.Scrub(call.ArgumentsJson ?? "{}", "[redacted]"), 400);
                var snippet = string.IsNullOrWhiteSpace(call.ResultSnippet)
                    ? ""
                    : " => " + Truncate(CredentialPatterns.Scrub(call.ResultSnippet.Trim(), "[redacted]"), 280);
                sb.AppendLine($"- {call.ToolId} [{status}] args={args}{snippet}");
            }
            sb.AppendLine();
        }

        if (request.Turns is { Count: > 0 })
        {
            sb.AppendLine("Conversation transcript:");
            var transcript = new StringBuilder();
            foreach (var turn in request.Turns)
            {
                var role = string.IsNullOrWhiteSpace(turn.Role) ? "user" : turn.Role.Trim();
                var text = Truncate(CredentialPatterns.Scrub(turn.Text ?? "", "[redacted]"), 1800);
                if (string.IsNullOrWhiteSpace(text)) continue;
                var line = $"[{role}] {text}\n";
                if (transcript.Length + line.Length > MaxTranscriptChars)
                {
                    if (transcript.Length == 0)
                        transcript.Append(line[..MaxTranscriptChars]);
                    break;
                }
                transcript.Append(line);
            }
            sb.Append(transcript);
        }

        return sb.ToString().Trim();
    }

    private static IReadOnlyList<CodingActionPlacement> ParsePlacements(
        IReadOnlyList<ActionPlacementInput>? input,
        IReadOnlyList<CodingActionPlacement> fallback)
    {
        if (input is null) return fallback;
        var list = new List<CodingActionPlacement>();
        var order = 0;
        foreach (var p in input)
        {
            if (!CodingActionParsing.TryParseSurface(p.Surface, out var surf)) continue;
            CodingActionParsing.TryParseCondition(p.When, out var cond);
            list.Add(new CodingActionPlacement(surf, cond, p.Order ?? order++));
        }
        return list.Count == 0 ? fallback : list;
    }

    private static DistillationPlan? TryParsePlan(string raw, out string? error)
    {
        error = null;
        var text = StripCodeFences(raw);
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            error = "Response did not contain a JSON object.";
            return null;
        }
        var json = text[start..(end + 1)];
        try
        {
            return JsonSerializer.Deserialize<DistillationPlan>(json, CodingActionJson.Options);
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private static string StripCodeFences(string raw)
    {
        var trimmed = (raw ?? "").Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal)) return trimmed;
        var nl = trimmed.IndexOf('\n');
        if (nl < 0) return trimmed;
        trimmed = trimmed[(nl + 1)..];
        var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        if (lastFence >= 0) trimmed = trimmed[..lastFence];
        return trimmed.Trim();
    }

    private static string Truncate(string text, int maxChars)
        => text.Length <= maxChars ? text : text[..maxChars].TrimEnd() + "…";

    private sealed record DistillationPlan(
        string? Rationale = null,
        string? Summary = null,
        IReadOnlyList<string>? DeterministicSteps = null,
        IReadOnlyList<string>? LlmJudgmentSteps = null,
        ActionsSaveInput? Crystal = null,
        ActionsSaveInput? Action = null);
}
