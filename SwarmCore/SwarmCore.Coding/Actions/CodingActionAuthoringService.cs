using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SwarmCore.Abstractions.Security;
using SwarmCore.Agent.Procedures;

namespace SwarmCore.Coding.Actions;

public sealed record CodingCrystalEditChatTurn(string Role, string Content);

public sealed record CodingActionAuthoringRequest(
    string Prompt,
    string? RepositoryRoot = null,
    string? SessionLane = null,
    string? SessionModel = null,
    CodingActionScope? PreferredScope = null,
    CodingActionResolved? TargetAction = null,
    IReadOnlyList<CodingCrystalEditChatTurn>? ConversationHistory = null);

public sealed record CodingActionAuthoringResult(
    bool Success,
    string Message,
    CodingActionResolved? Action = null,
    TimeSpan Elapsed = default,
    string? Error = null,
    bool ChangedCrystal = false,
    long? PreviousRevision = null);

/// <summary>
/// Fast 1-shot natural-language builder & editor for Talavine Code Actions.
/// Avoids multi-turn coding agent overhead (repo scanning, MEMORY.md, scratch projects): sends a single
/// compact schema + <c>ctx</c> API prompt to the session/default model, compile-checks C# in-process via
/// <see cref="CodingActionScriptHost"/> (with one automatic repair attempt on compiler error), and persists
/// directly to <see cref="ICodingActionStore"/> so UI pins update live in seconds.
/// </summary>
public sealed class CodingActionAuthoringService(
    ICodingActionStore store,
    CodingActionScriptHost scriptHost,
    Func<ICodingActionLlmCallback?> llmFactory)
{
    public async Task<CodingActionAuthoringResult> AuthorAsync(CodingActionAuthoringRequest request, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(request.Prompt))
            return new CodingActionAuthoringResult(false, "Describe the Crystal you want to create or change.", Elapsed: sw.Elapsed, Error: "Empty prompt.");

        var llm = llmFactory();
        if (llm is null)
            return new CodingActionAuthoringResult(false, "No AI model is configured yet. Open Settings to connect a provider or Ollama.", Elapsed: sw.Elapsed, Error: "No LLM callback available.");

        var existing = await store.ListAsync(request.RepositoryRoot, ct).ConfigureAwait(false);
        var scrubbedPrompt = CredentialPatterns.Scrub(request.Prompt.Trim(), "[redacted]");
        var systemPrompt = BuildAuthoringPrompt(
            existing,
            request.RepositoryRoot,
            request.PreferredScope,
            request.TargetAction,
            request.ConversationHistory);

        string raw;
        try
        {
            raw = await llm.CompleteAsync(new CodingActionLlmRequest(
                systemPrompt,
                scrubbedPrompt,
                request.SessionLane,
                request.SessionModel,
                ActionOverride: null,
                MaxTokens: 2048), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new CodingActionAuthoringResult(false, "Could not reach the AI model: " + ex.Message, Elapsed: sw.Elapsed, Error: ex.Message);
        }

        var plan = TryParsePlan(raw, out var parseError);
        if (plan is null)
        {
            // One quick repair call if the model returned non-JSON prose.
            try
            {
                var repaired = await llm.CompleteAsync(new CodingActionLlmRequest(
                    systemPrompt + "\n\nYour previous reply was not valid JSON (" + parseError + "). Reply with ONLY a single raw JSON object, no markdown fences or explanation.",
                    scrubbedPrompt,
                    request.SessionLane,
                    request.SessionModel,
                    ActionOverride: null,
                    MaxTokens: 2048), ct).ConfigureAwait(false);
                plan = TryParsePlan(repaired, out parseError);
            }
            catch (Exception ex)
            {
                return new CodingActionAuthoringResult(false, "Crystal authoring failed: " + ex.Message, Elapsed: sw.Elapsed, Error: ex.Message);
            }
        }

        if (plan is null)
            return new CodingActionAuthoringResult(false, "Could not parse the generated Crystal plan: " + parseError, Elapsed: sw.Elapsed, Error: parseError);

        var op = (plan.Operation ?? "save").Trim().ToLowerInvariant();
        var scrubbedSummary = string.IsNullOrWhiteSpace(plan.Summary)
            ? null
            : CredentialPatterns.Scrub(plan.Summary.Trim(), "[redacted]");
        try
        {
            return op switch
            {
                "explain" or "chat" or "answer" => new CodingActionAuthoringResult(
                    true,
                    scrubbedSummary ?? "No changes made.",
                    request.TargetAction,
                    sw.Elapsed,
                    ChangedCrystal: false),
                "set_placements" or "pin" or "unpin" => await ApplySetPlacementsAsync(plan, scrubbedSummary, request.RepositoryRoot, sw, ct).ConfigureAwait(false),
                "move_scope" or "move" => await ApplyMoveScopeAsync(plan, scrubbedSummary, request.RepositoryRoot, sw, ct).ConfigureAwait(false),
                "delete" or "remove" => await ApplyDeleteAsync(plan, scrubbedSummary, request.RepositoryRoot, sw, ct).ConfigureAwait(false),
                _ => await ApplySaveAsync(plan, scrubbedSummary, request, systemPrompt, llm, sw, ct).ConfigureAwait(false),
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return new CodingActionAuthoringResult(false, ex.Message, Elapsed: sw.Elapsed, Error: ex.Message);
        }
    }

    private async Task<CodingActionAuthoringResult> ApplySaveAsync(
        AuthoringPlan plan,
        string? scrubbedSummary,
        CodingActionAuthoringRequest request,
        string systemPrompt,
        ICodingActionLlmCallback llm,
        Stopwatch sw,
        CancellationToken ct)
    {
        var input = plan.Action;
        if (input is null || string.IsNullOrWhiteSpace(input.Id) || string.IsNullOrWhiteSpace(input.Name))
            return new CodingActionAuthoringResult(false, "Generated Crystal is missing an id or name.", Elapsed: sw.Elapsed, Error: "Missing id/name.");

        var id = CodingActionIds.Normalize(input.Id);
        if (id is null)
            return new CodingActionAuthoringResult(false, $"Invalid Crystal id '{input.Id}'.", Elapsed: sw.Elapsed, Error: "Invalid id.");

        var explicitScope = CodingActionPromptBuilder.TryDetectExplicitScope(request.Prompt);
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
        if (kind == CodingActionKind.BuiltIn) kind = CodingActionKind.CSharp;

        var script = input.Script;
        string? crystalJson = null;
        CrystalDocument? parsedCrystalDoc = null;
        if (kind == CodingActionKind.Crystal)
        {
            if (string.IsNullOrWhiteSpace(input.CrystalJson))
            {
                return new CodingActionAuthoringResult(false, "Generated crystal action is missing crystalJson.", Elapsed: sw.Elapsed, Error: "Missing crystalJson.");
            }
            if (!CrystalCodec.TryParse(input.CrystalJson, out parsedCrystalDoc, out var crystalValidation)
                || parsedCrystalDoc is null)
            {
                var err = $"Generated crystal/0.1 failed validation ({crystalValidation.FirstFailureCode ?? "schema_invalid"}): {string.Join("; ", crystalValidation.Errors)}";
                return new CodingActionAuthoringResult(false, err, Elapsed: sw.Elapsed, Error: err);
            }
            crystalJson = CrystalCodec.Serialize(parsedCrystalDoc, indented: true);
        }
        else if (kind == CodingActionKind.CSharp)
        {
            var (ok, compileError) = scriptHost.Validate(script);
            if (!ok)
            {
                // One fast automatic repair round with the exact Roslyn diagnostic.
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
                    return new CodingActionAuthoringResult(false, "Generated C# script did not compile: " + err2, Elapsed: sw.Elapsed, Error: err2);
            }
        }

        var existing = await store.GetAsync(id, scope, request.RepositoryRoot, ct).ConfigureAwait(false);
        var placements = ParsePlacements(input.Placements, existing?.Definition.Placements ?? [new CodingActionPlacement(CodingActionPlacementSurface.Slash)]);
        if (!placements.Any(p => p.Surface == CodingActionPlacementSurface.Slash))
            placements = [.. placements, new CodingActionPlacement(CodingActionPlacementSurface.Slash)];

        var steps = kind == CodingActionKind.Commands
            ? (input.Steps ?? []).Select(s => new CodingActionCommandStep(s.Executable, s.Arguments, s.Name, s.WorkingDirectory, s.Background, s.ContinueOnError, s.TimeoutSeconds, s.Environment)).ToArray()
            : null;
        if (kind == CodingActionKind.Commands && (steps is null || steps.Length == 0))
            return new CodingActionAuthoringResult(false, "Generated command action has no steps.", Elapsed: sw.Elapsed, Error: "No steps.");

        var parameters = input.Parameters is { Count: > 0 }
            ? input.Parameters.Select(p => new CodingActionParameter(p.Name, p.Description, p.Type ?? "string", p.Required, p.DefaultValue, p.Choices)).ToArray()
            : (parsedCrystalDoc is not null
                ? CodingActionCrystalBridge.MapCrystalParameters(parsedCrystalDoc)
                : []);

        var llmOptions = input.Llm is not null && (!string.IsNullOrWhiteSpace(input.Llm.Lane) || !string.IsNullOrWhiteSpace(input.Llm.Provider) || !string.IsNullOrWhiteSpace(input.Llm.Model))
            ? new CodingActionLlmOptions(input.Llm.Lane, input.Llm.Provider, input.Llm.Model, input.Llm.MaxTokens ?? 1024)
            : existing?.Definition.Llm;

        var def = new CodingActionDefinition
        {
            Id = id,
            Name = input.Name.Trim(),
            Description = input.Description?.Trim() ?? existing?.Description ?? parsedCrystalDoc?.Description ?? "",
            Scope = scope,
            Kind = kind,
            Steps = steps,
            Script = kind == CodingActionKind.CSharp ? script : null,
            CrystalJson = kind == CodingActionKind.Crystal ? crystalJson : null,
            Parameters = parameters,
            Placements = placements,
            SecretRefs = input.SecretRefs ?? existing?.Definition.SecretRefs ?? [],
            Llm = llmOptions,
            AgentCallable = input.AgentCallable ?? existing?.Definition.AgentCallable ?? false,
            TimeoutSeconds = Math.Clamp(input.TimeoutSeconds ?? existing?.Definition.TimeoutSeconds ?? 0, 0, 3600),
            Icon = input.Icon ?? existing?.Definition.Icon ?? (kind == CodingActionKind.Crystal ? "◆" : null),
        };

        var prevRev = existing?.Definition.Revision;
        var saved = await store.SaveAsync(def, request.RepositoryRoot, null, ct).ConfigureAwait(false);
        var verb = existing is null ? "Created" : "Updated";
        var summary = scrubbedSummary ?? $"{verb} {saved.Scope.ToString().ToLowerInvariant()} Crystal '{saved.Name}' (/{saved.Id}).";
        return new CodingActionAuthoringResult(true, summary, saved, sw.Elapsed, ChangedCrystal: true, PreviousRevision: prevRev);
    }

    private async Task<CodingActionAuthoringResult> ApplySetPlacementsAsync(AuthoringPlan plan, string? scrubbedSummary, string? repoRoot, Stopwatch sw, CancellationToken ct)
    {
        var actionId = plan.ActionId ?? plan.Action?.Id;
        if (string.IsNullOrWhiteSpace(actionId))
            return new CodingActionAuthoringResult(false, "No Crystal id was specified.", Elapsed: sw.Elapsed, Error: "Missing actionId.");

        CodingActionScope? scopeFilter = CodingActionParsing.TryParseScope(plan.Scope, out var ps) ? ps : null;
        var existing = await store.GetAsync(actionId, scopeFilter, repoRoot, ct).ConfigureAwait(false);
        if (existing is null)
            return new CodingActionAuthoringResult(false, $"Crystal '{actionId}' was not found.", Elapsed: sw.Elapsed, Error: "Not found.");

        var mode = (plan.Mode ?? (plan.RemoveSurfaces is { Count: > 0 } && plan.Placements is null ? "remove" : "add")).Trim().ToLowerInvariant();
        var current = existing.EffectivePlacements.ToList();
        if (mode == "replace") current.Clear();

        if (plan.RemoveSurfaces is { Count: > 0 })
        {
            foreach (var s in plan.RemoveSurfaces)
            {
                if (CodingActionParsing.TryParseSurface(s, out var surf))
                    current.RemoveAll(p => p.Surface == surf);
            }
        }
        if (plan.Placements is { Count: > 0 })
        {
            var nextOrder = current.Count == 0 ? 0 : current.Max(p => p.Order) + 1;
            foreach (var p in plan.Placements)
            {
                if (!CodingActionParsing.TryParseSurface(p.Surface, out var surf)) continue;
                CodingActionParsing.TryParseCondition(p.When, out var cond);
                current.RemoveAll(x => x.Surface == surf);
                current.Add(new CodingActionPlacement(surf, cond, p.Order ?? nextOrder++));
            }
        }

        var personalOverrideOnly = plan.PersonalOnly ?? (existing.Scope == CodingActionScope.Project || existing.IsDefaultInstalled);
        var prevRev = personalOverrideOnly ? null : (long?)existing.Definition.Revision;
        var updated = await store.SetPlacementsAsync(
            existing.Id, existing.Scope, repoRoot, current,
            personalOverrideOnly: personalOverrideOnly,
            hidden: plan.Hidden ?? existing.Hidden,
            ct).ConfigureAwait(false);

        return new CodingActionAuthoringResult(
            true,
            scrubbedSummary ?? $"Updated pins for '{updated.Name}'.",
            updated,
            sw.Elapsed,
            ChangedCrystal: true,
            PreviousRevision: prevRev);
    }

    private async Task<CodingActionAuthoringResult> ApplyMoveScopeAsync(AuthoringPlan plan, string? scrubbedSummary, string? repoRoot, Stopwatch sw, CancellationToken ct)
    {
        var actionId = plan.ActionId ?? plan.Action?.Id ?? "";
        if (!CodingActionParsing.TryParseScope(plan.FromScope, out var from) || !CodingActionParsing.TryParseScope(plan.ToScope, out var to))
            return new CodingActionAuthoringResult(false, "Invalid scope move.", Elapsed: sw.Elapsed, Error: "Invalid scope.");
        var moved = await store.MoveScopeAsync(actionId, from, to, repoRoot, ct).ConfigureAwait(false);
        return new CodingActionAuthoringResult(
            true,
            scrubbedSummary ?? $"Moved '{moved.Name}' to {moved.Scope.ToString().ToLowerInvariant()} scope.",
            moved,
            sw.Elapsed,
            ChangedCrystal: true);
    }

    private async Task<CodingActionAuthoringResult> ApplyDeleteAsync(AuthoringPlan plan, string? scrubbedSummary, string? repoRoot, Stopwatch sw, CancellationToken ct)
    {
        var actionId = plan.ActionId ?? plan.Action?.Id ?? "";
        CodingActionScope? scopeFilter = CodingActionParsing.TryParseScope(plan.Scope, out var ps) ? ps : null;
        var existing = await store.GetAsync(actionId, scopeFilter, repoRoot, ct).ConfigureAwait(false);
        if (existing is null)
            return new CodingActionAuthoringResult(false, $"Crystal '{actionId}' was not found.", Elapsed: sw.Elapsed, Error: "Not found.");
        await store.DeleteAsync(existing.Id, existing.Scope, repoRoot, ct).ConfigureAwait(false);
        return new CodingActionAuthoringResult(
            true,
            scrubbedSummary ?? $"Removed '{existing.Name}'.",
            null,
            sw.Elapsed,
            ChangedCrystal: true,
            PreviousRevision: existing.Definition.Revision);
    }

    private static IReadOnlyList<CodingActionPlacement> ParsePlacements(IReadOnlyList<ActionPlacementInput>? input, IReadOnlyList<CodingActionPlacement> fallback)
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

    private static string BuildAuthoringPrompt(
        IReadOnlyList<CodingActionResolved> existing,
        string? repoRoot,
        CodingActionScope? preferredScope,
        CodingActionResolved? targetAction = null,
        IReadOnlyList<CodingCrystalEditChatTurn>? history = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You create, edit, explain, pin, move, or remove Talavine Code Crystals.");
        sb.AppendLine("Reply with ONLY ONE raw JSON object (no markdown fences, no prose outside JSON).");
        sb.AppendLine();
        sb.AppendLine("Existing Crystals:");
        foreach (var a in existing)
        {
            var pins = string.Join(", ", a.EffectivePlacements.Select(p => $"{CodingActionParsing.FormatSurface(p.Surface)}({CodingActionParsing.FormatCondition(p.When)})"));
            sb.AppendLine($"- id={a.Id}, name=\"{a.Name}\", scope={a.Scope.ToString().ToLowerInvariant()}, kind={a.Kind.ToString().ToLowerInvariant()}, hidden={a.Hidden}, pins=[{pins}]");
        }
        sb.AppendLine($"Open repository: {(string.IsNullOrWhiteSpace(repoRoot) ? "(none)" : repoRoot)}");
        var defaultScope = preferredScope ?? targetAction?.Scope ?? (string.IsNullOrWhiteSpace(repoRoot) ? CodingActionScope.Global : CodingActionScope.Project);
        if (defaultScope == CodingActionScope.Project && string.IsNullOrWhiteSpace(repoRoot))
            defaultScope = CodingActionScope.Global;
        sb.AppendLine($"Default target scope: {defaultScope.ToString().ToLowerInvariant()} (use this scope unless the user explicitly asks for the other scope).");

        if (targetAction is { } target)
        {
            sb.AppendLine();
            sb.AppendLine("Selected Crystal (target of this edit chat):");
            sb.AppendLine($"- id: {target.Id}");
            sb.AppendLine($"- name: {target.Name}");
            sb.AppendLine($"- scope: {target.Scope.ToString().ToLowerInvariant()}");
            sb.AppendLine($"- kind: {target.Kind.ToString().ToLowerInvariant()}");
            sb.AppendLine($"- revision: {target.Definition.Revision}");
            sb.AppendLine($"- description: {CredentialPatterns.Scrub(target.Description ?? "", "[redacted]")}");
            if (target.Definition.Parameters.Count > 0)
            {
                sb.AppendLine("- parameters: " + CredentialPatterns.Scrub(JsonSerializer.Serialize(target.Definition.Parameters, CodingActionJson.Options), "[redacted]"));
            }
            var targetPins = string.Join(", ", target.EffectivePlacements.Select(p => $"{CodingActionParsing.FormatSurface(p.Surface)}({CodingActionParsing.FormatCondition(p.When)})"));
            sb.AppendLine($"- placements: [{targetPins}]");
            if (target.Kind == CodingActionKind.Crystal && !string.IsNullOrWhiteSpace(target.Definition.CrystalJson))
            {
                sb.AppendLine("- crystalJson:");
                sb.AppendLine(CredentialPatterns.Scrub(target.Definition.CrystalJson, "[redacted]"));
            }
            else if (target.Kind == CodingActionKind.Commands && target.Definition.Steps is { Count: > 0 })
            {
                sb.AppendLine("- steps: " + CredentialPatterns.Scrub(JsonSerializer.Serialize(target.Definition.Steps, CodingActionJson.Options), "[redacted]"));
            }
            else if (target.Kind == CodingActionKind.CSharp && !string.IsNullOrWhiteSpace(target.Definition.Script))
            {
                sb.AppendLine("- script:");
                sb.AppendLine(CredentialPatterns.Scrub(target.Definition.Script, "[redacted]"));
            }
        }

        if (history is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("Recent conversation in this Crystal edit chat:");
            foreach (var turn in history.TakeLast(10))
            {
                var role = string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "Assistant" : "User";
                sb.AppendLine($"{role}: {CredentialPatterns.Scrub(turn.Content ?? "", "[redacted]")}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("JSON schema:");
        sb.AppendLine("""
            For answering a question or explaining without modifying the Crystal:
            { "operation": "explain", "summary": "Plain-English explanation or answer for the user" }
            For creating or editing a Crystal:
            {
              "operation": "save",
              "summary": "Short plain-English confirmation",
              "action": {
                "id": "kebab-case-id",
                "name": "Short Button Label",
                "description": "One-sentence description",
                "scope": "global" | "project",
                "kind": "crystal" | "commands" | "csharp",
                "steps": [ { "name": "Build", "executable": "dotnet", "arguments": ["build"], "background": false } ],
                "script": "concise C# script body using ctx (only for kind='csharp')",
                "crystalJson": "portable crystal/0.1 JSON string (only for kind='crystal')",
                "parameters": [ { "name": "branch", "description": "Target branch", "required": false, "defaultValue": "master" } ],
                "placements": [ { "surface": "sidebar" | "after-result" | "rail" | "slash" | "agent", "when": "always" | "hasChanges" | "hasWorktree" | "afterFailedBuild" } ],
                "llm": null
              }
            }
            For pinning / unpinning / hiding an existing Crystal (including build-run-test):
            {
              "operation": "set_placements",
              "actionId": "existing-id",
              "scope": "global" | "project" | null,
              "mode": "add" | "remove" | "replace",
              "placements": [ { "surface": "sidebar", "when": "always" } ],
              "removeSurfaces": ["after-result"],
              "hidden": false,
              "summary": "Short confirmation"
            }
            For moving scope: { "operation": "move_scope", "actionId": "...", "fromScope": "project", "toScope": "global", "summary": "..." }
            For deleting/hiding: { "operation": "delete", "actionId": "...", "scope": "global" | "project" | null, "summary": "..." }
            """);
        sb.AppendLine();
        sb.AppendLine("Rules:");
        if (targetAction is not null)
        {
            sb.AppendLine("- When a Selected Crystal is shown and the user asks a question about how it works or what it does without requesting a change, return operation='explain' with a clear answer.");
            sb.AppendLine("- When updating the Selected Crystal, preserve its `id`, existing steps, and placements unless the user asks to change or rename them.");
        }
        sb.AppendLine("- The user's input describes what the reusable Crystal should do, even if phrased as a direct command (e.g. 'Build and sign the app'). Always return operation='save' unless they asked to explain, pin, unpin, hide, move, or delete an existing Crystal.");
        sb.AppendLine("- This fast builder cannot inspect repository files. If exact commands or artifact paths require inspection, return operation='explain' and tell the user to use Build in chat. Never generate code that guesses the target by scanning scripts, projects, or artifacts.");
        sb.AppendLine("- Use command output and ctx.Progress for status during long-running steps.");
        sb.AppendLine("- Keep C# scripts concise (typically 15-45 lines), clean, and deterministic (0 tokens unless ctx.AskAiAsync is truly needed, e.g. generating a short commit message).");
        sb.AppendLine("- Never use `dynamic`, reflection invoke, or `Assembly.Load`. Leave `llm` null unless the user explicitly named a model.");
        sb.AppendLine("- Available C# script `ctx` API (pre-imported: System, System.Collections.Generic, System.IO, System.Linq, System.Text, System.Text.Json, System.Text.RegularExpressions, System.Threading, System.Threading.Tasks, SwarmCore.Coding.Actions):");
        sb.AppendLine(CodingActionPrompts.CtxApiCheatSheet);
        return sb.ToString();
    }

    private static AuthoringPlan? TryParsePlan(string raw, out string? error)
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
            return JsonSerializer.Deserialize<AuthoringPlan>(json, CodingActionJson.Options);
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

    private sealed record AuthoringPlan(
        string? Operation = null,
        string? Summary = null,
        ActionsSaveInput? Action = null,
        string? ActionId = null,
        string? Scope = null,
        string? Mode = null,
        IReadOnlyList<ActionPlacementInput>? Placements = null,
        IReadOnlyList<string>? RemoveSurfaces = null,
        bool? PersonalOnly = null,
        bool? Hidden = null,
        string? FromScope = null,
        string? ToScope = null);
}
