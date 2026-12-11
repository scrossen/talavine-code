using System.Text;
using System.Text.RegularExpressions;

namespace SwarmCore.Coding.Actions;

/// <summary>
/// Context for turning plain-English text entered on the Crystals screen into either a
/// 1-shot authoring request or a full coding-session handoff that creates/updates a
/// reusable Crystal instead of executing the described task directly.
/// </summary>
public sealed record CodingActionPromptContext(
    string UserInput,
    CodingActionScope? PreferredScope = null,
    string? RepositoryRoot = null,
    string? ProjectName = null,
    CodingActionResolved? EditingAction = null);

public static partial class CodingActionPromptBuilder
{
    public static CodingActionScope? TryDetectExplicitScope(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var hasGlobal = GlobalScopeRegex().IsMatch(text);
        var hasProject = ProjectScopeRegex().IsMatch(text);
        if (hasGlobal && !hasProject) return CodingActionScope.Global;
        if (hasProject && !hasGlobal) return CodingActionScope.Project;
        return null;
    }

    public static CodingActionScope ResolveTargetScope(CodingActionPromptContext context)
    {
        var hasRepo = !string.IsNullOrWhiteSpace(context.RepositoryRoot);
        var explicitScope = TryDetectExplicitScope(context.UserInput);
        if (explicitScope is { } detected)
            return detected == CodingActionScope.Project && !hasRepo ? CodingActionScope.Global : detected;

        if (context.EditingAction is { } editing)
            return editing.Scope == CodingActionScope.Project && !hasRepo ? CodingActionScope.Global : editing.Scope;

        if (context.PreferredScope is { } preferred)
            return preferred == CodingActionScope.Project && !hasRepo ? CodingActionScope.Global : preferred;

        return hasRepo ? CodingActionScope.Project : CodingActionScope.Global;
    }

    /// <summary>
    /// True when the user's text already explicitly asks to manage a Talavine Code Crystal
    /// (create/update/edit/pin/unpin/hide/delete/move a Crystal) rather than simply describing
    /// what a new Crystal should do (e.g. "Build and sign Talavine and copy it to /Applications").
    /// </summary>
    public static bool IsExplicitActionManagementRequest(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        return ExplicitCrystalVerbRegex().IsMatch(trimmed) || PinSurfaceCommandRegex().IsMatch(trimmed);
    }

    /// <summary>
    /// Formats the text sent to 1-shot <see cref="CodingActionAuthoringService"/> when editing
    /// an existing Crystal or authoring a new one.
    /// </summary>
    public static string BuildAuthoringUserPrompt(CodingActionPromptContext context)
    {
        var text = (context.UserInput ?? "").Trim();
        if (text.Length == 0) return "";
        if (context.EditingAction is not { } editing) return text;

        var scopeLabel = editing.Scope.ToString().ToLowerInvariant();
        if (text.Contains(editing.Id, StringComparison.OrdinalIgnoreCase))
            return text;

        return $"Update my {scopeLabel} Crystal '{editing.Name}' (`{editing.Id}`): {text}";
    }

    /// <summary>
    /// Wraps plain-English input from the Crystals form into an explicit coding-session prompt
    /// so the agent inspects the repository as needed and saves a reusable Crystal via
    /// <c>crystals.save</c> (or updates/pins a Crystal via crystal tools) instead of executing
    /// the described command directly in chat.
    /// </summary>
    public static string BuildChatHandoffPrompt(CodingActionPromptContext context)
    {
        var text = (context.UserInput ?? "").Trim();
        if (text.Length == 0) return "";

        var scope = ResolveTargetScope(context);
        var scopeName = scope.ToString().ToLowerInvariant();
        var projectLabel = ResolveProjectLabel(context);
        var scopeStorage = scope == CodingActionScope.Project
            ? "stored in `.crystals/` in this repository"
            : "available in every repository";

        var sb = new StringBuilder();

        if (context.EditingAction is { } editing)
        {
            sb.Append($"Update the existing {scopeName} Talavine Code Crystal \"{editing.Name}\" (`{editing.Id}`)");
            if (scope == CodingActionScope.Project && projectLabel is not null)
                sb.Append($" for {projectLabel}");
            sb.AppendLine(":");
            sb.AppendLine();
            sb.AppendLine(text);
            sb.AppendLine();
            sb.AppendLine("Important:");
            sb.AppendLine($"- Inspect `{editing.Id}` with `{CodingActionTools.GetToolId}` and save the updated reusable Crystal with `{CodingActionTools.SaveToolId}` (or `{CodingActionTools.SetPlacementsToolId}` / `{CodingActionTools.MoveScopeToolId}` / `{CodingActionTools.DeleteToolId}` as appropriate).");
            AppendWorkflowRequirements(sb);
            sb.AppendLine("- Do not just run the underlying task directly in chat instead of updating the saved Crystal.");
            return sb.ToString().TrimEnd();
        }

        if (IsExplicitActionManagementRequest(text))
        {
            sb.Append($"Create or update a reusable {scopeName} Talavine Code Crystal");
            if (scope == CodingActionScope.Project && projectLabel is not null)
                sb.Append($" for {projectLabel}");
            sb.AppendLine($" ({scopeStorage}) as requested below:");
            sb.AppendLine();
            sb.AppendLine(text);
            sb.AppendLine();
            sb.AppendLine("Important:");
            sb.AppendLine($"- Use the Talavine Code Crystal tools (`{CodingActionTools.ListToolId}`, `{CodingActionTools.SaveToolId}`, `{CodingActionTools.SetPlacementsToolId}`, `{CodingActionTools.MoveScopeToolId}`, `{CodingActionTools.DeleteToolId}`) with scope `{scopeName}` unless the request specifies otherwise.");
            AppendWorkflowRequirements(sb);
            sb.AppendLine("- Do not just execute the described task in this chat instead of saving the reusable Crystal.");
            return sb.ToString().TrimEnd();
        }

        sb.Append($"Create a reusable {scopeName} Talavine Code Crystal");
        if (scope == CodingActionScope.Project && projectLabel is not null)
            sb.Append($" for {projectLabel}");
        sb.AppendLine($" ({scopeStorage}) that performs the following:");
        sb.AppendLine();
        sb.AppendLine(text);
        sb.AppendLine();
        sb.AppendLine("Important:");
        sb.AppendLine($"- Your goal is to create and save the reusable Crystal using `{CodingActionTools.SaveToolId}` with `scope: \"{scopeName}\"`, NOT to just run this task directly in chat.");
        AppendWorkflowRequirements(sb);
        sb.AppendLine("- Report the saved Crystal's name, slash command, and steps so I can run or pin it.");
        return sb.ToString().TrimEnd();
    }

    private static void AppendWorkflowRequirements(StringBuilder sb)
    {
        sb.AppendLine("- Before saving an executable workflow, inspect the repository's docs and entry points for the requested product and platform. Bind exact commands and output paths supported by that evidence. Keep the workflow deterministic (0 tokens).");
        sb.AppendLine("- If the intended target or entry point is unclear after inspection, ask for that detail before saving. Never pick the first or newest matching script, project, or artifact by scanning at runtime.");
        sb.AppendLine("- Show progress during long-running steps. Check that each step succeeds and that the output is the expected artifact before installing or replacing anything.");
        sb.AppendLine("- During authoring, verify paths and command arguments without running long builds, signing, publishing, or installing. Save the workflow for the user to run.");
    }

    private static string? ResolveProjectLabel(CodingActionPromptContext context)
    {
        if (!string.IsNullOrWhiteSpace(context.ProjectName))
            return context.ProjectName.Trim();
        if (string.IsNullOrWhiteSpace(context.RepositoryRoot))
            return null;
        var trimmed = context.RepositoryRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    [GeneratedRegex(@"\b(global\s+(c#\s+|csharp\s+|command\s+)?crystals?|global\s+scope|in\s+global\b|for\s+all\s+(projects|repos|repositories)|every\s+(project|repo|repository))\b", RegexOptions.IgnoreCase)]
    private static partial Regex GlobalScopeRegex();

    [GeneratedRegex(@"\b(project\s+(c#\s+|csharp\s+|command\s+)?crystals?|repo(sitory)?\s+crystals?|project\s+scope|for\s+this\s+(project|repo|repository)|in\s+this\s+(project|repo|repository))\b", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectScopeRegex();

    [GeneratedRegex(@"^(create|add|make|build|update|edit|change|modify|delete|remove|hide|restore|move)\b.*\bcrystals?\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitCrystalVerbRegex();

    [GeneratedRegex(@"^(pin|unpin|hide|restore|remove|delete)\b.*\b(sidebar|left\s+(panel|sidebar)|after[- ]result|end\s+of\s+results?|rail|build\s*/\s*run\s*/\s*test)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PinSurfaceCommandRegex();
}
