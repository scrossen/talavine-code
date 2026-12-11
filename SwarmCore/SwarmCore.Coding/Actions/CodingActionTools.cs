using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Procedures;
using SwarmCore.Agent.Runtime;

namespace SwarmCore.Coding.Actions;

public sealed record ActionsListInput(string? Scope = null, bool IncludeHidden = true);

public sealed record ActionsGetInput(string ActionId, string? Scope = null);

public sealed record ActionPlacementInput(string Surface, string? When = null, int? Order = null);

public sealed record ActionParameterInput(
    string Name,
    string? Description = null,
    string? Type = null,
    bool Required = false,
    string? DefaultValue = null,
    IReadOnlyList<string>? Choices = null);

public sealed record ActionCommandStepInput(
    string Executable,
    IReadOnlyList<string>? Arguments = null,
    string? Name = null,
    string? WorkingDirectory = null,
    bool Background = false,
    bool ContinueOnError = false,
    int? TimeoutSeconds = null,
    IReadOnlyDictionary<string, string>? Environment = null);

public sealed record ActionLlmInput(string? Lane = null, string? Provider = null, string? Model = null, int? MaxTokens = null);

public sealed record ActionsSaveInput(
    string Id,
    string Name,
    string? Description = null,
    string? Scope = null,
    string? Kind = null,
    IReadOnlyList<ActionCommandStepInput>? Steps = null,
    string? Script = null,
    IReadOnlyList<ActionParameterInput>? Parameters = null,
    IReadOnlyList<ActionPlacementInput>? Placements = null,
    IReadOnlyList<string>? SecretRefs = null,
    ActionLlmInput? Llm = null,
    bool? AgentCallable = null,
    int? TimeoutSeconds = null,
    string? Icon = null,
    long? ExpectedRevision = null,
    string? CrystalJson = null);

public sealed record ActionsImportCrystalInput(
    string CrystalJson,
    string? Scope = null,
    string? Id = null,
    IReadOnlyList<ActionPlacementInput>? Placements = null);

public sealed record ActionsExportCrystalInput(
    string ActionId,
    string? Scope = null);

public sealed record ActionsSetPlacementsInput(
    string ActionId,
    string? Scope = null,
    string? Mode = null,
    IReadOnlyList<ActionPlacementInput>? Placements = null,
    IReadOnlyList<string>? RemoveSurfaces = null,
    bool? PersonalOnly = null,
    bool? Hidden = null);

public sealed record ActionsMoveScopeInput(string ActionId, string FromScope, string ToScope);

public sealed record ActionsDeleteInput(string ActionId, string? Scope = null);

public sealed record ActionsRollbackInput(string ActionId, string? Scope = null, long TargetRevision = 0);

public sealed record ActionsRunInput(
    string ActionId,
    string? Scope = null,
    IReadOnlyDictionary<string, string>? Arguments = null,
    bool DryRun = false);

public sealed record ActionPlacementView(string Surface, string When, int Order);

public sealed record ActionView(
    string Id,
    string Name,
    string Description,
    string Scope,
    string Kind,
    bool IsDefaultInstalled,
    bool Hidden,
    bool NeedsRepoApproval,
    bool AgentCallable,
    long Revision,
    IReadOnlyList<ActionPlacementView> Placements,
    IReadOnlyList<CodingActionParameter> Parameters,
    string? Script = null,
    IReadOnlyList<CodingActionCommandStep>? Steps = null,
    CodingActionLlmOptions? Llm = null,
    string? LastRunStatus = null,
    string? LastRunSummary = null,
    int? LastRunLlmCalls = null,
    string? CrystalJson = null)
{
    public static ActionView From(CodingActionResolved resolved, CodingActionRunner? runner, bool includeBody)
    {
        var def = resolved.Definition;
        var last = runner?.LatestForAction(def.Id, def.Scope);
        return new ActionView(
            def.Id,
            def.Name,
            def.Description,
            def.Scope.ToString().ToLowerInvariant(),
            def.Kind.ToString().ToLowerInvariant(),
            def.IsDefaultInstalled,
            resolved.Hidden,
            resolved.NeedsRepoApproval,
            def.AgentCallable,
            def.Revision,
            resolved.EffectivePlacements.Select(p => new ActionPlacementView(
                CodingActionParsing.FormatSurface(p.Surface),
                CodingActionParsing.FormatCondition(p.When),
                p.Order)).ToArray(),
            def.Parameters,
            includeBody ? def.Script : null,
            includeBody ? def.Steps : null,
            def.Llm,
            last?.Status.ToString().ToLowerInvariant(),
            last?.Summary,
            last?.LlmCalls,
            includeBody ? def.CrystalJson : null);
    }
}

public sealed record ActionsToolResult(
    bool Success,
    string? Message,
    IReadOnlyList<ActionView> Actions,
    CodingActionRunResult? Run = null,
    IReadOnlyList<long>? Revisions = null,
    string? CrystalJson = null)
{
    public static ActionsToolResult Fail(string message) => new(false, message, []);
}

public static class CodingActionParsing
{
    public static bool TryParseScope(string? raw, out CodingActionScope scope)
    {
        if (string.IsNullOrWhiteSpace(raw)) { scope = CodingActionScope.Project; return false; }
        switch (raw.Trim().ToLowerInvariant())
        {
            case "global" or "user" or "personal": scope = CodingActionScope.Global; return true;
            case "project" or "repo" or "repository": scope = CodingActionScope.Project; return true;
            default: scope = CodingActionScope.Project; return false;
        }
    }

    public static bool TryParseKind(string? raw, out CodingActionKind kind)
    {
        if (string.IsNullOrWhiteSpace(raw)) { kind = CodingActionKind.Commands; return false; }
        switch (raw.Trim().ToLowerInvariant())
        {
            case "commands" or "command" or "shell" or "pipeline": kind = CodingActionKind.Commands; return true;
            case "csharp" or "c#" or "cs" or "csx" or "script": kind = CodingActionKind.CSharp; return true;
            case "crystal" or "crystal/0.1" or "procedure": kind = CodingActionKind.Crystal; return true;
            case "builtin" or "built-in": kind = CodingActionKind.BuiltIn; return true;
            default: kind = CodingActionKind.Commands; return false;
        }
    }

    public static bool TryParseSurface(string? raw, out CodingActionPlacementSurface surface)
    {
        if (string.IsNullOrWhiteSpace(raw)) { surface = CodingActionPlacementSurface.Sidebar; return false; }
        switch (raw.Trim().ToLowerInvariant().Replace("_", "-").Replace(" ", "-"))
        {
            case "sidebar" or "left" or "left-panel" or "nav": surface = CodingActionPlacementSurface.Sidebar; return true;
            case "after-result" or "after-results" or "results" or "end-of-results" or "result" or "footer": surface = CodingActionPlacementSurface.AfterResult; return true;
            case "rail" or "right" or "right-panel" or "tools-rail" or "workspace-rail": surface = CodingActionPlacementSurface.Rail; return true;
            case "slash" or "command" or "chat": surface = CodingActionPlacementSurface.Slash; return true;
            case "agent" or "tool": surface = CodingActionPlacementSurface.Agent; return true;
            default: surface = CodingActionPlacementSurface.Sidebar; return false;
        }
    }

    public static string FormatSurface(CodingActionPlacementSurface surface) => surface switch
    {
        CodingActionPlacementSurface.Sidebar => "sidebar",
        CodingActionPlacementSurface.AfterResult => "after-result",
        CodingActionPlacementSurface.Rail => "rail",
        CodingActionPlacementSurface.Slash => "slash",
        CodingActionPlacementSurface.Agent => "agent",
        _ => "sidebar",
    };

    public static bool TryParseCondition(string? raw, out CodingActionCondition condition)
    {
        if (string.IsNullOrWhiteSpace(raw)) { condition = CodingActionCondition.Always; return true; }
        switch (raw.Trim().ToLowerInvariant().Replace("_", "-").Replace(" ", "-"))
        {
            case "always" or "any": condition = CodingActionCondition.Always; return true;
            case "has-changes" or "haschanges" or "changes" or "changed" or "dirty": condition = CodingActionCondition.HasChanges; return true;
            case "has-worktree" or "hasworktree" or "worktree": condition = CodingActionCondition.HasWorktree; return true;
            case "after-failed-build" or "afterfailedbuild" or "failed-build" or "build-failed": condition = CodingActionCondition.AfterFailedBuild; return true;
            default: condition = CodingActionCondition.Always; return false;
        }
    }

    public static string FormatCondition(CodingActionCondition condition) => condition switch
    {
        CodingActionCondition.Always => "always",
        CodingActionCondition.HasChanges => "hasChanges",
        CodingActionCondition.HasWorktree => "hasWorktree",
        CodingActionCondition.AfterFailedBuild => "afterFailedBuild",
        _ => "always",
    };
}

/// <summary>
/// Built-in <c>crystals.*</c> tools so the user can build, edit, compile-verify, pin, unpin, move, run, and delete
/// Talavine Code Crystals completely through natural language.
/// </summary>
public static class CodingActionTools
{
    public const string OwnerAgentId = "coding.crystals";
    public const string ListToolId = "crystals.list";
    public const string GetToolId = "crystals.get";
    public const string SaveToolId = "crystals.save";
    public const string SetPlacementsToolId = "crystals.set_placements";
    public const string MoveScopeToolId = "crystals.move_scope";
    public const string DeleteToolId = "crystals.delete";
    public const string RunToolId = "crystals.run";
    public const string RollbackToolId = "crystals.rollback";
    public const string ImportCrystalToolId = "crystals.import";
    public const string ExportCrystalToolId = "crystals.export";

    public static readonly IReadOnlyList<string> AllToolIds =
    [
        ListToolId, GetToolId, SaveToolId, SetPlacementsToolId, MoveScopeToolId, DeleteToolId, RunToolId, RollbackToolId,
        ImportCrystalToolId, ExportCrystalToolId,
    ];

    public static IReadOnlyList<ToolDescriptor> Create(
        ICodingActionStore store,
        CodingActionRunner runner,
        CodingActionScriptHost scriptHost,
        Func<string?> getRepositoryRoot,
        Func<string?> getWorkingRoot,
        Func<string?> getSessionId,
        Func<(string? Lane, string? Model)> getSessionRoute)
        => Create(store, runner, scriptHost, getRepositoryRoot, getWorkingRoot, getSessionId,
            _ => Task.FromResult(getSessionRoute()));

    public static IReadOnlyList<ToolDescriptor> Create(
        ICodingActionStore store,
        CodingActionRunner runner,
        CodingActionScriptHost scriptHost,
        Func<string?> getRepositoryRoot,
        Func<string?> getWorkingRoot,
        Func<string?> getSessionId,
        Func<CancellationToken, Task<(string? Lane, string? Model)>> getSessionRouteAsync) =>
    [
        ToolDescriptor.Create<ActionsListInput, ActionsToolResult>(
            ListToolId, OwnerAgentId,
            "List all Talavine Code Crystals (both global and current project Crystals), including their UI placements (sidebar, after-result, rail, slash), conditions, and last run status.",
            ToolCostClass.Trivial, ToolSideEffect.ReadOnly,
            async (input, ct) =>
            {
                var repo = getRepositoryRoot();
                var all = await store.ListAsync(repo, ct).ConfigureAwait(false);
                var filtered = all.Where(a => input.IncludeHidden || !a.Hidden);
                if (!string.IsNullOrWhiteSpace(input.Scope) && CodingActionParsing.TryParseScope(input.Scope, out var scope))
                    filtered = filtered.Where(a => a.Scope == scope);
                var views = filtered.Select(a => ActionView.From(a, runner, includeBody: false)).ToArray();
                return new ActionsToolResult(true, views.Length == 0 ? "No Crystals found." : $"Found {views.Length} Crystal(s).", views);
            },
            keywords: ["crystal", "crystals", "button", "pin", "sidebar", "shortcut", "task", "workflow", "build"]),

        ToolDescriptor.Create<ActionsGetInput, ActionsToolResult>(
            GetToolId, OwnerAgentId,
            "Read the full definition of a Crystal (including its crystal/0.1 JSON, command steps, or C# script source, placements, parameters, and revision history).",
            ToolCostClass.Trivial, ToolSideEffect.ReadOnly,
            async (input, ct) =>
            {
                var repo = getRepositoryRoot();
                CodingActionScope? scope = CodingActionParsing.TryParseScope(input.Scope, out var parsed) ? parsed : null;
                var found = await store.GetAsync(input.ActionId, scope, repo, ct).ConfigureAwait(false);
                if (found is null) return ActionsToolResult.Fail($"Crystal '{input.ActionId}' was not found.");
                var revs = await store.ListRevisionsAsync(found.Id, found.Scope, repo, ct).ConfigureAwait(false);
                return new ActionsToolResult(true, null, [ActionView.From(found, runner, includeBody: true)], Revisions: revs);
            },
            keywords: ["crystal", "inspect", "read", "script", "steps"]),

        ToolDescriptor.Create<ActionsSaveInput, ActionsToolResult>(
            SaveToolId, OwnerAgentId,
            "Create or update a deterministic Talavine Code Crystal (kind: 'crystal', 'commands', or 'csharp') in 'global' or 'project' scope. "
            + "crystal/0.1 JSON documents are strictly schema-checked and Zero-Secret validated; C# scripts are compile-checked and safety-checked before saving. "
            + "Placements may include surfaces: sidebar, after-result, rail, slash, agent; conditions: always, hasChanges, hasWorktree, afterFailedBuild. "
            + "Leave llm null unless the user explicitly requested a specific model for ctx.AskAiAsync calls.",
            ToolCostClass.Cheap, ToolSideEffect.WritesLocal,
            async (input, ct) =>
            {
                var normalizedId = CodingActionIds.Normalize(input.Id);
                if (normalizedId is null)
                    return ActionsToolResult.Fail($"Invalid Crystal id '{input.Id}'. Use lowercase letters, digits, hyphens, or underscores.");
                if (string.IsNullOrWhiteSpace(input.Name))
                    return ActionsToolResult.Fail("Crystal name is required.");

                var repo = getRepositoryRoot();
                var scope = CodingActionParsing.TryParseScope(input.Scope, out var parsedScope)
                    ? parsedScope
                    : (string.IsNullOrWhiteSpace(repo) ? CodingActionScope.Global : CodingActionScope.Project);
                if (scope == CodingActionScope.Project && string.IsNullOrWhiteSpace(repo))
                    return ActionsToolResult.Fail("No repository is open; save as scope='global' or open a repository first.");

                var existing = await store.GetAsync(normalizedId, scope, repo, ct).ConfigureAwait(false);

                CodingActionKind kind;
                if (CodingActionParsing.TryParseKind(input.Kind, out var parsedKind))
                    kind = parsedKind;
                else if (!string.IsNullOrWhiteSpace(input.CrystalJson))
                    kind = CodingActionKind.Crystal;
                else if (!string.IsNullOrWhiteSpace(input.Script))
                    kind = CodingActionKind.CSharp;
                else if (input.Steps is { Count: > 0 })
                    kind = CodingActionKind.Commands;
                else if (existing is not null)
                    kind = existing.Kind;
                else
                    return ActionsToolResult.Fail("Specify kind='commands' with steps, kind='csharp' with script, or kind='crystal' with crystalJson.");

                if (kind == CodingActionKind.BuiltIn)
                    return ActionsToolResult.Fail("Custom Crystals must use kind='crystal', kind='commands', or kind='csharp'.");

                IReadOnlyList<CodingActionCommandStep>? steps = null;
                string? script = null;
                string? crystalJson = null;
                CrystalDocument? parsedCrystalDoc = null;

                if (kind == CodingActionKind.Commands)
                {
                    steps = input.Steps is not null
                        ? input.Steps.Select(s => new CodingActionCommandStep(
                            s.Executable, s.Arguments, s.Name, s.WorkingDirectory, s.Background, s.ContinueOnError, s.TimeoutSeconds, s.Environment)).ToArray()
                        : existing?.Definition.Steps;
                    if (steps is null || steps.Count == 0)
                        return ActionsToolResult.Fail("Command actions require at least one step.");
                    foreach (var step in steps)
                    {
                        if (string.IsNullOrWhiteSpace(step.Executable))
                            return ActionsToolResult.Fail("Every command step must specify an executable.");
                    }
                }
                else if (kind == CodingActionKind.Crystal)
                {
                    var rawCrystal = input.CrystalJson ?? existing?.Definition.CrystalJson;
                    if (string.IsNullOrWhiteSpace(rawCrystal))
                        return ActionsToolResult.Fail("Portable Crystals require a crystalJson payload conforming to crystal/0.1.");
                    if (!CrystalCodec.TryParse(rawCrystal, out parsedCrystalDoc, out var validation) || parsedCrystalDoc is null)
                        return ActionsToolResult.Fail($"Invalid crystal/0.1 document ({validation.FirstFailureCode ?? "schema_invalid"}): {string.Join("; ", validation.Errors)}");
                    crystalJson = CrystalCodec.Serialize(parsedCrystalDoc, indented: true);
                }
                else
                {
                    script = input.Script ?? existing?.Definition.Script;
                    var (ok, compileError) = scriptHost.Validate(script);
                    if (!ok) return ActionsToolResult.Fail(compileError!);
                }

                var placements = existing?.Definition.Placements ?? [new CodingActionPlacement(CodingActionPlacementSurface.Slash)];
                if (input.Placements is not null)
                {
                    var parsedPlacements = new List<CodingActionPlacement>();
                    var order = 0;
                    foreach (var p in input.Placements)
                    {
                        if (!CodingActionParsing.TryParseSurface(p.Surface, out var surface))
                            return ActionsToolResult.Fail($"Unknown placement surface '{p.Surface}'. Valid surfaces: sidebar, after-result, rail, slash, agent.");
                        if (!CodingActionParsing.TryParseCondition(p.When, out var cond))
                            return ActionsToolResult.Fail($"Unknown placement condition '{p.When}'. Valid conditions: always, hasChanges, hasWorktree, afterFailedBuild.");
                        parsedPlacements.Add(new CodingActionPlacement(surface, cond, p.Order ?? order++));
                    }
                    placements = parsedPlacements;
                }

                var parameters = input.Parameters is not null
                    ? input.Parameters.Select(p => new CodingActionParameter(p.Name, p.Description, p.Type ?? "string", p.Required, p.DefaultValue, p.Choices)).ToArray()
                    : (parsedCrystalDoc is not null
                        ? CodingActionCrystalBridge.MapCrystalParameters(parsedCrystalDoc)
                        : (existing?.Definition.Parameters ?? []));

                var llm = input.Llm is not null
                    ? new CodingActionLlmOptions(input.Llm.Lane, input.Llm.Provider, input.Llm.Model, input.Llm.MaxTokens ?? 1024)
                    : existing?.Definition.Llm;

                var def = new CodingActionDefinition
                {
                    Id = normalizedId,
                    Name = input.Name.Trim(),
                    Description = input.Description?.Trim() ?? existing?.Description ?? parsedCrystalDoc?.Description ?? "",
                    Scope = scope,
                    Kind = kind,
                    Steps = steps,
                    Script = script,
                    CrystalJson = crystalJson,
                    Parameters = parameters,
                    Placements = placements,
                    SecretRefs = input.SecretRefs ?? existing?.Definition.SecretRefs ?? [],
                    Llm = llm,
                    AgentCallable = input.AgentCallable ?? existing?.Definition.AgentCallable ?? placements.Any(p => p.Surface == CodingActionPlacementSurface.Agent),
                    TimeoutSeconds = Math.Clamp(input.TimeoutSeconds ?? existing?.Definition.TimeoutSeconds ?? 0, 0, 3600),
                    Icon = input.Icon ?? existing?.Definition.Icon ?? (kind == CodingActionKind.Crystal ? "◆" : null),
                };

                try
                {
                    // Autonomous agent saves must not self-approve Project-scoped Crystals; human approval is required before first run.
                    var saved = await store.SaveAsync(def, repo, input.ExpectedRevision, ct, autoApproveProject: false).ConfigureAwait(false);
                    var verb = existing is null ? "Created" : "Updated";
                    var approvalNote = saved.NeedsRepoApproval ? " Approve it before its first run." : "";
                    return new ActionsToolResult(true,
                        $"{verb} {saved.Scope.ToString().ToLowerInvariant()} Crystal '{saved.Name}' (/{saved.Id}). UI buttons updated immediately.{approvalNote}",
                        [ActionView.From(saved, runner, includeBody: false)]);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    return ActionsToolResult.Fail(ex.Message);
                }
            },
            keywords: ["crystal", "create", "build", "save", "button", "script", "workflow", "merge", "push", "automation"]),

        ToolDescriptor.Create<ActionsSetPlacementsInput, ActionsToolResult>(
            SetPlacementsToolId, OwnerAgentId,
            "Dynamically add, remove, replace, or hide UI buttons/pins for any Crystal (including the default-installed 'build-run-test' Crystal). "
            + "mode: 'add' (default when placements provided), 'remove' (when removeSurfaces provided), or 'replace'. "
            + "Surfaces: sidebar, after-result, rail, slash, agent. Conditions: always, hasChanges, hasWorktree, afterFailedBuild. "
            + "For project Crystals, personalOnly defaults to true so personal pins do not dirty Git unless the user asks to change the repo default.",
            ToolCostClass.Cheap, ToolSideEffect.WritesLocal,
            async (input, ct) =>
            {
                var repo = getRepositoryRoot();
                CodingActionScope? scopeFilter = CodingActionParsing.TryParseScope(input.Scope, out var parsedScope) ? parsedScope : null;
                var existing = await store.GetAsync(input.ActionId, scopeFilter, repo, ct).ConfigureAwait(false);
                if (existing is null)
                    return ActionsToolResult.Fail($"Crystal '{input.ActionId}' was not found.");

                var mode = (input.Mode ?? (input.RemoveSurfaces is { Count: > 0 } && input.Placements is null ? "remove" : "add"))
                    .Trim().ToLowerInvariant();
                var current = existing.EffectivePlacements.ToList();

                if (mode == "replace")
                {
                    current.Clear();
                }

                if (input.RemoveSurfaces is { Count: > 0 })
                {
                    foreach (var rawSurface in input.RemoveSurfaces)
                    {
                        if (!CodingActionParsing.TryParseSurface(rawSurface, out var surface))
                            return ActionsToolResult.Fail($"Unknown surface '{rawSurface}'.");
                        current.RemoveAll(p => p.Surface == surface);
                    }
                }

                if (input.Placements is { Count: > 0 })
                {
                    var nextOrder = current.Count == 0 ? 0 : current.Max(p => p.Order) + 1;
                    foreach (var p in input.Placements)
                    {
                        if (!CodingActionParsing.TryParseSurface(p.Surface, out var surface))
                            return ActionsToolResult.Fail($"Unknown surface '{p.Surface}'. Valid: sidebar, after-result, rail, slash, agent.");
                        if (!CodingActionParsing.TryParseCondition(p.When, out var cond))
                            return ActionsToolResult.Fail($"Unknown condition '{p.When}'. Valid: always, hasChanges, hasWorktree, afterFailedBuild.");
                        current.RemoveAll(x => x.Surface == surface);
                        current.Add(new CodingActionPlacement(surface, cond, p.Order ?? nextOrder++));
                    }
                }

                var personalOnly = input.PersonalOnly ?? (existing.Scope == CodingActionScope.Project || existing.IsDefaultInstalled);
                var hidden = input.Hidden ?? existing.Hidden;

                try
                {
                    var updated = await store.SetPlacementsAsync(existing.Id, existing.Scope, repo, current, personalOnly, hidden, ct).ConfigureAwait(false);
                    return new ActionsToolResult(true, $"Updated placements for '{updated.Name}'. UI updated live.", [ActionView.From(updated, runner, includeBody: false)]);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    return ActionsToolResult.Fail(ex.Message);
                }
            },
            keywords: ["pin", "unpin", "button", "sidebar", "after-result", "results", "hide", "show", "placement", "crystal"]),

        ToolDescriptor.Create<ActionsMoveScopeInput, ActionsToolResult>(
            MoveScopeToolId, OwnerAgentId,
            "Move a Crystal between 'global' (follows you across all repositories) and 'project' (saved in <repo>/.crystals).",
            ToolCostClass.Cheap, ToolSideEffect.WritesLocal,
            async (input, ct) =>
            {
                if (!CodingActionParsing.TryParseScope(input.FromScope, out var from) || !CodingActionParsing.TryParseScope(input.ToScope, out var to))
                    return ActionsToolResult.Fail("Specify valid fromScope and toScope ('global' or 'project').");
                var repo = getRepositoryRoot();
                var source = await store.GetAsync(input.ActionId, from, repo, ct).ConfigureAwait(false);
                if (source is null)
                    return ActionsToolResult.Fail($"Crystal '{input.ActionId}' was not found in {from.ToString().ToLowerInvariant()} scope.");
                if (from == CodingActionScope.Project && to == CodingActionScope.Global && source.NeedsRepoApproval)
                    return ActionsToolResult.Fail($"Cannot move unapproved project Crystal '{source.Name}' to global scope. Approve it first.");
                try
                {
                    // Moving into Project scope via autonomous agent tool must not self-approve execution.
                    var moved = await store.MoveScopeAsync(input.ActionId, from, to, repo, ct, autoApproveProject: false).ConfigureAwait(false);
                    var approvalNote = moved.NeedsRepoApproval ? " Approve it before its first run." : "";
                    return new ActionsToolResult(true,
                        $"Moved '{moved.Name}' to {moved.Scope.ToString().ToLowerInvariant()} scope.{approvalNote}",
                        [ActionView.From(moved, runner, includeBody: false)]);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    return ActionsToolResult.Fail(ex.Message);
                }
            },
            keywords: ["move", "scope", "global", "project", "repo", "crystal"]),

        ToolDescriptor.Create<ActionsDeleteInput, ActionsToolResult>(
            DeleteToolId, OwnerAgentId,
            "Delete a custom Crystal (or hide the default-installed Build / Run / Test Crystal).",
            ToolCostClass.Cheap, ToolSideEffect.WritesLocal,
            async (input, ct) =>
            {
                var repo = getRepositoryRoot();
                CodingActionScope? scopeFilter = CodingActionParsing.TryParseScope(input.Scope, out var parsed) ? parsed : null;
                var existing = await store.GetAsync(input.ActionId, scopeFilter, repo, ct).ConfigureAwait(false);
                if (existing is null) return ActionsToolResult.Fail($"Crystal '{input.ActionId}' was not found.");
                var ok = await store.DeleteAsync(existing.Id, existing.Scope, repo, ct).ConfigureAwait(false);
                return ok
                    ? new ActionsToolResult(true, $"Removed '{existing.Name}'.", [])
                    : ActionsToolResult.Fail($"Could not remove '{input.ActionId}'.");
            },
            keywords: ["delete", "remove", "crystal", "button"]),

        ToolDescriptor.Create<ActionsRollbackInput, ActionsToolResult>(
            RollbackToolId, OwnerAgentId,
            "Roll back a Crystal to a prior saved revision number (from crystals.get).",
            ToolCostClass.Cheap, ToolSideEffect.WritesLocal,
            async (input, ct) =>
            {
                var repo = getRepositoryRoot();
                CodingActionScope? scopeFilter = CodingActionParsing.TryParseScope(input.Scope, out var parsed) ? parsed : null;
                var existing = await store.GetAsync(input.ActionId, scopeFilter, repo, ct).ConfigureAwait(false);
                if (existing is null) return ActionsToolResult.Fail($"Crystal '{input.ActionId}' was not found.");
                try
                {
                    var restored = await store.RollbackAsync(existing.Id, existing.Scope, repo, input.TargetRevision, ct, autoApproveProject: false).ConfigureAwait(false);
                    var approvalNote = restored.NeedsRepoApproval ? " Approve it before its first run." : "";
                    return new ActionsToolResult(true, $"Rolled back '{restored.Name}' to revision {input.TargetRevision}.{approvalNote}", [ActionView.From(restored, runner, includeBody: false)]);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    return ActionsToolResult.Fail(ex.Message);
                }
            },
            keywords: ["rollback", "undo", "revert", "revision", "crystal"]),

        ToolDescriptor.Create<ActionsRunInput, ActionsToolResult>(
            RunToolId, OwnerAgentId,
            "Run or dry-run a saved Talavine Code Crystal immediately in the active checkout/worktree and return its structured result and output.",
            ToolCostClass.Moderate, ToolSideEffect.Exec,
            async (input, ct) =>
            {
                var repo = getRepositoryRoot();
                var work = getWorkingRoot() ?? repo;
                CodingActionScope? scope = CodingActionParsing.TryParseScope(input.Scope, out var parsed) ? parsed : null;
                var existing = await store.GetAsync(input.ActionId, scope, repo, ct).ConfigureAwait(false);
                if (existing is null)
                    return ActionsToolResult.Fail($"Crystal '{input.ActionId}' was not found.");
                if (!existing.Definition.AgentCallable)
                    return ActionsToolResult.Fail($"Crystal '{existing.Name}' (/{existing.Id}) is not marked agent-callable (AgentCallable=false).");

                var (lane, model) = await getSessionRouteAsync(ct).ConfigureAwait(false);
                var result = await runner.RunAsync(new CodingActionRunRequest
                {
                    ActionId = input.ActionId,
                    Scope = scope,
                    RepositoryRoot = repo,
                    WorkingRoot = work,
                    SessionId = getSessionId(),
                    SessionLane = lane,
                    SessionModel = model,
                    Arguments = input.Arguments,
                    DryRun = input.DryRun,
                    BypassRepoApproval = false,
                    IsUserInitiated = false,
                    Confirmed = false,
                }, ct).ConfigureAwait(false);

                var action = await store.GetAsync(input.ActionId, scope, repo, ct).ConfigureAwait(false);
                return new ActionsToolResult(result.Succeeded, result.Summary ?? result.Error,
                    action is null ? [] : [ActionView.From(action, runner, includeBody: false)], Run: result);
            },
            keywords: ["run", "test", "execute", "dry-run", "crystal"]),

        ToolDescriptor.Create<ActionsImportCrystalInput, ActionsToolResult>(
            ImportCrystalToolId, OwnerAgentId,
            "Import a portable crystal/0.1 JSON document as a deterministic Talavine Code Crystal (enforcing strict schema and Zero-Secret validation).",
            ToolCostClass.Cheap, ToolSideEffect.WritesLocal,
            async (input, ct) =>
            {
                var repo = getRepositoryRoot();
                var scope = CodingActionParsing.TryParseScope(input.Scope, out var parsedScope)
                    ? parsedScope
                    : (string.IsNullOrWhiteSpace(repo) ? CodingActionScope.Global : CodingActionScope.Project);
                if (scope == CodingActionScope.Project && string.IsNullOrWhiteSpace(repo))
                    return ActionsToolResult.Fail("No repository is open; import with scope='global' or open a repository first.");

                if (!CodingActionCrystalBridge.TryFromPortableCrystal(input.CrystalJson, scope, input.Id, out var def, out var err) || def is null)
                    return ActionsToolResult.Fail(err ?? "Could not import crystal/0.1 document.");

                if (input.Placements is { Count: > 0 })
                {
                    var parsedPlacements = new List<CodingActionPlacement>();
                    var order = 0;
                    foreach (var p in input.Placements)
                    {
                        if (!CodingActionParsing.TryParseSurface(p.Surface, out var surface))
                            return ActionsToolResult.Fail($"Unknown placement surface '{p.Surface}'.");
                        if (!CodingActionParsing.TryParseCondition(p.When, out var cond))
                            return ActionsToolResult.Fail($"Unknown placement condition '{p.When}'.");
                        parsedPlacements.Add(new CodingActionPlacement(surface, cond, p.Order ?? order++));
                    }
                    def = def with
                    {
                        Placements = parsedPlacements,
                        AgentCallable = parsedPlacements.Any(p => p.Surface == CodingActionPlacementSurface.Agent),
                    };
                }

                try
                {
                    var saved = await store.SaveAsync(def, repo, expectedRevision: null, ct, autoApproveProject: false).ConfigureAwait(false);
                    var approvalNote = saved.NeedsRepoApproval
                        ? $" Approval is required before running this imported {saved.Scope.ToString().ToLowerInvariant()} Crystal."
                        : "";
                    return new ActionsToolResult(true,
                        $"Imported crystal/0.1 '{saved.Name}' (/{saved.Id}) in {saved.Scope.ToString().ToLowerInvariant()} scope.{approvalNote}",
                        [ActionView.From(saved, runner, includeBody: false)]);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    return ActionsToolResult.Fail(ex.Message);
                }
            },
            keywords: ["crystal", "import", "procedure", "crystal.json"]),

        ToolDescriptor.Create<ActionsExportCrystalInput, ActionsToolResult>(
            ExportCrystalToolId, OwnerAgentId,
            "Export a deterministic Crystal or Commands Talavine Code Crystal as a portable, zero-secret crystal/0.1 JSON document.",
            ToolCostClass.Trivial, ToolSideEffect.ReadOnly,
            async (input, ct) =>
            {
                var repo = getRepositoryRoot();
                CodingActionScope? scopeFilter = CodingActionParsing.TryParseScope(input.Scope, out var parsed) ? parsed : null;
                var existing = await store.GetAsync(input.ActionId, scopeFilter, repo, ct).ConfigureAwait(false);
                if (existing is null)
                    return ActionsToolResult.Fail($"Crystal '{input.ActionId}' was not found.");

                if (!CodingActionCrystalBridge.TryToPortableCrystal(existing.Definition, out _, out var json, out var err) || json is null)
                    return ActionsToolResult.Fail(err ?? $"Crystal '{existing.Name}' cannot be exported as crystal/0.1.");

                return new ActionsToolResult(true,
                    $"Exported '{existing.Name}' as portable crystal/0.1 JSON.",
                    [ActionView.From(existing, runner, includeBody: false)],
                    CrystalJson: json);
            },
            keywords: ["crystal", "export", "portable", "crystal.json"]),
    ];
}

public static class CodingActionPrompts
{
    public const string CtxApiCheatSheet = """
        - `ctx.RepoRoot` (string), `ctx.WorkingRoot` (string), `ctx.SessionId` (string?), `ctx.DryRun` (bool), `ctx.CancellationToken`
        - `ctx.Arg(name, defaultValue)` -> string
        - `ctx.Progress(label)`, `ctx.Log(message)`, `ctx.SetSummary(summary)`
        - `await ctx.RunAsync(exe, params string[] args)` -> `ActionProcessResult(ExitCode, Stdout, Stderr, Succeeded, Combined)` (overload takes `args, workingDir, env, continueOnError`)
        - `await ctx.ShellAsync(command, workingDir?, continueOnError?)` -> `ActionProcessResult`
        - `await ctx.RunBackgroundAsync(exe, args?, name?, workingDir?, replaceExisting: true)` -> starts/replaces managed background process with Stop button
        - `ctx.Git`: `CurrentBranchAsync()`, `DefaultBranchAsync()`, `StatusShortAsync()`, `HasChangesAsync()`, `ChangedFilesAsync()`, `DiffAsync(staged: false, maxChars: 16000)`, `StageAllAsync()`, `CommitAsync(msg)`, `MergeAsync(branch)`, `PushAsync(remote?, branch?)`, `RunAsync(params string[] args)`, `TryRunAsync(params string[] args)`
        - `await ctx.AskAiAsync(prompt, input?, maxTokens?)` -> opt-in micro-LLM call (uses current session/default model; 0 tokens if not called)
        - `await ctx.SecretAsync(name)` -> reads declared vault secret (auto-redacted)
        - `ctx.FileExists(path)`, `ctx.ReadFile(path)`, `ctx.WriteFile(path, content)`, `ctx.ResolvePath(path)`
        """;

    public const string Guidance = """
        Talavine Code Crystals (deterministic everyday workflows):
        - Users can create, edit, pin, unpin, move, remove, import, or export Crystals via `crystals.list`, `crystals.get`, `crystals.save`, `crystals.set_placements`, `crystals.move_scope`, `crystals.delete`, `crystals.rollback`, `crystals.run`, `crystals.import`, and `crystals.export`.
        - SPEED RULE: Do NOT read Talavine Code's own source files, search the repo for Crystal/Action classes, or create/build scratch `.csproj` harnesses to test a Crystal. Call `crystals.save` or `crystals.set_placements` directly in 1 step—`crystals.save` already schema-checks `crystal/0.1` JSON and compile-checks C# via Roslyn in milliseconds. Keep C# scripts concise (~15-50 lines). Only run `crystals.run` with `dryRun: true` if helpful; never build elaborate test repos unless asked.
        - Prefer deterministic `crystal` (`crystal/0.1`), `commands` pipelines, or `csharp` (.csx) scripts so runs cost 0 tokens. Use `crystals.import` / `crystals.export` for portable zero-secret `.crystal.json` workflows. Use `await ctx.AskAiAsync(prompt, input)` ONLY for tiny judgment steps (like writing a 1-line commit message). Leave `llm` null unless the user named a specific model.
        - Available C# `ctx` API (pre-imported: System, System.Collections.Generic, System.IO, System.Linq, System.Text, System.Text.Json, System.Text.RegularExpressions, System.Threading, System.Threading.Tasks, SwarmCore.Coding.Actions):
          - `ctx.RepoRoot`, `ctx.WorkingRoot`, `ctx.DryRun`, `ctx.Arg(name, defaultValue)`
          - `ctx.Progress(label)`, `ctx.Log(msg)`, `ctx.SetSummary(summary)`
          - `await ctx.RunAsync(exe, params string[] args)` / `await ctx.ShellAsync(cmd)` / `await ctx.RunBackgroundAsync(exe, args, name, replaceExisting: true)`
          - `ctx.Git`: `CurrentBranchAsync()`, `DefaultBranchAsync()`, `StatusShortAsync()`, `HasChangesAsync()`, `ChangedFilesAsync()`, `DiffAsync(staged, maxChars)`, `StageAllAsync()`, `CommitAsync(msg)`, `MergeAsync(branch)`, `PushAsync(remote?, branch?)`, `RunAsync(...)`, `TryRunAsync(...)`
          - `await ctx.AskAiAsync(prompt, input?, maxTokens?)`, `await ctx.SecretAsync(name)`
        - UI placements update live: `sidebar` (left panel pinned list), `after-result` (button at the end of results; conditions: `always`, `hasChanges`, `hasWorktree`, `afterFailedBuild`), `rail` (right workspace rail), `slash` (`/<id>`), and `agent`.
        - The default-installed `build-run-test` Crystal is managed with the same `crystals.*` tools (repin, hide, or customize).
        - Scope: `global` for cross-repo workflows (stored in `<dataRoot>/crystals/` or `~/.agent-crystals/crystals/`); `project` for repo-specific workflows (stored in `<repo>/.crystals/`).
        - Fallback if `crystals.*` tools are unavailable in a native CLI: write `<id>.crystal.json` directly under `<repo>/.crystals/` (project) or `%LOCALAPPDATA%/SwarmCode/crystals/` (global) without reading source code or compiling scratch projects.
        """;
}

/// <summary>Publishes <c>crystals.*</c> tools to the capability catalog (reaching both API and native lanes).</summary>
public sealed class CodingActionToolRegistration(IServiceProvider services) : IHostedService, SwarmCore.Abstractions.IRuntimeCapabilityRegistration
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<ICodingActionStore>() is not { } store
            || services.GetService<CodingActionRunner>() is not { } runner)
            return Task.CompletedTask;

        var scriptHost = services.GetService<CodingActionScriptHost>() ?? new CodingActionScriptHost();
        var turns = services.GetRequiredService<ICurrentTurnContextAccessor>();
        var workspaces = services.GetService<ActiveCodingWorkspaces>();
        var coding = services.GetService<IOptions<CodingOptions>>();
        var catalog = services.GetRequiredService<ICapabilityCatalog>();
        var routeResolver = services.GetService<ICodingActionSessionRouteResolver>();

        string? ResolveSession() => turns.Current?.ConversationId;
        string? ResolveRepo()
        {
            var sid = ResolveSession();
            return (!string.IsNullOrEmpty(sid) ? workspaces?.Get(sid)?.RepositoryRoot : null)
                ?? coding?.Value.RepositoryRoot;
        }
        string? ResolveWork()
        {
            var sid = ResolveSession();
            return turns.Current?.WorkspaceRoot
                ?? (!string.IsNullOrEmpty(sid) ? workspaces?.Get(sid)?.RepositoryRoot : null)
                ?? coding?.Value.RepositoryRoot;
        }
        Task<(string?, string?)> ResolveRouteAsync(CancellationToken ct)
            => routeResolver is not null ? routeResolver.ResolveAsync(ResolveSession(), ct) : Task.FromResult<(string?, string?)>((null, null));

        foreach (var tool in CodingActionTools.Create(store, runner, scriptHost, ResolveRepo, ResolveWork, ResolveSession, ResolveRouteAsync))
            catalog.Register(tool);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Optional host seam so <c>crystals.run</c> inside a chat turn inherits that session's selected lane and model.</summary>
public interface ICodingActionSessionRouteResolver
{
    Task<(string? Lane, string? Model)> ResolveAsync(string? sessionId, CancellationToken ct = default);
}

public static class CodingActionServiceCollectionExtensions
{
    public static IServiceCollection AddSwarmCoreCodingActions(this IServiceCollection services)
    {
        services.TryAddSingleton<ICodingActionStore, InMemoryCodingActionStore>();
        services.TryAddSingleton<CodingActionScriptHost>();
        services.TryAddSingleton<ICodingActionCrystalExecutor>(sp =>
            new CodingCrystalActionExecutor(
                procedureStoreProvider: () => sp.GetService<IAgentProcedureStore>()));
        services.TryAddSingleton(sp => new CodingActionRunner(
            sp.GetRequiredService<ICodingActionStore>(),
            sp.GetRequiredService<CodingActionScriptHost>(),
            () => sp.GetService<SwarmCore.Services.Abstractions.ICredentialStore>(),
            () => sp.GetService<ICodingActionLlmCallback>(),
            () => sp.GetService<ICodingActionBackgroundStarter>(),
            () => sp.GetService<ICodingActionBuiltInHandler>(),
            () => sp.GetService<ICodingActionCrystalExecutor>(),
            () => sp.GetService<ICodingActionAgentCallback>()));

        services.TryAddSingleton(sp => new CodingActionAuthoringService(
            sp.GetRequiredService<ICodingActionStore>(),
            sp.GetRequiredService<CodingActionScriptHost>(),
            () => sp.GetService<ICodingActionLlmCallback>()));

        services.TryAddSingleton(sp => new CodingCrystalDistillationService(
            sp.GetRequiredService<CodingActionScriptHost>(),
            () => sp.GetService<ICodingActionLlmCallback>()));

        if (!services.Any(d => d.ImplementationType == typeof(CodingActionToolRegistration)))
            services.AddHostedService<CodingActionToolRegistration>();

        services.PostConfigure<CodingOptions>(coding =>
        {
            if (string.IsNullOrWhiteSpace(coding.AdditionalInstructions)
                || !coding.AdditionalInstructions.Contains("Talavine Code Crystals", StringComparison.Ordinal))
            {
                coding.AdditionalInstructions = string.IsNullOrWhiteSpace(coding.AdditionalInstructions)
                    ? CodingActionPrompts.Guidance
                    : coding.AdditionalInstructions.Trim() + Environment.NewLine + Environment.NewLine + CodingActionPrompts.Guidance;
            }
        });
        return services;
    }
}
