using System.Text.Json;
using SwarmCore.Agent.Continual;

namespace SwarmCore.Agent.Manager;

public sealed record TalaTaskEntityDraft(
    string Name,
    string Type,
    string? Description = null);

public sealed record TalaTaskRelationDraft(
    string SubjectName,
    string Predicate,
    string ObjectName);

public sealed record TalaTaskMemoryEpisode(
    string SourceId,
    string Title,
    string FactText,
    IReadOnlyList<string> Tags,
    DateTimeOffset ObservedAtUtc,
    IReadOnlyList<TalaTaskEntityDraft> Entities,
    IReadOnlyList<TalaTaskRelationDraft> Relations);

/// <summary>
/// Pure extraction of structured SK context facts and KG entities/relations
/// from Tala conversation turns and completed background missions.
/// </summary>
public static class TalaTaskMemoryBuilder
{
    public const int MaxFactTextChars = 700;

    private static readonly HashSet<string> TrivialReadOnlyTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "catalog.search_tools",
        "skills.search",
        "services.search",
        "context.build-pack",
        "messages.search",
        "chats.list",
        "chats.read",
        "personal-memory.search",
        "personal-memory.list",
        AgentManagerProfileContract.OverviewToolId,
        AgentManagerProfileContract.RecallToolId,
        "missions.list",
        "missions.inspect",
        "workers.list",
        "workers.list_roles",
        "workers.runs",
        "workers.investigate",
        "agents.get_recipe",
        "today.layout",
        "appearance.get",
        "voice.get",
        "inbox.get_policy",
        "inbox.list_rules",
        "vacation.get",
        "spend-guard.get",
        "backup.status",
        "sync.status",
        "model-scout.status",
        "shared.calendar-list-events",
        "calendar.list_accounts",
        "humantasks.list_pending",
        "humantasks.get",
        "accounts.list",
    };

    private static readonly string[] TargetJsonKeys =
    [
        "title",
        "Title",
        "displayName",
        "DisplayName",
        "calendarName",
        "CalendarName",
        "name",
        "Name",
        "slug",
        "Slug",
        "skillId",
        "SkillId",
        "cardId",
        "CardId",
        "objective",
        "Objective",
        "objectiveSummary",
        "ObjectiveSummary",
        "agent",
        "Agent",
        "accentColor",
        "AccentColor",
        "fontFamily",
        "FontFamily",
        "theme",
        "Theme",
    ];

    public static bool IsSoftFailure(string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(resultJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (TryGetBooleanPropertyCaseInsensitive(doc.RootElement, "success", out var success) && !success)
            {
                return true;
            }
        }
        catch (JsonException)
        {
            // Not JSON; rely on tool IsError flag.
        }

        return false;
    }

    public static bool ShouldRecordTurn(
        string? userMessage,
        string? finalText,
        IReadOnlyList<string> successfulToolNames)
    {
        if (string.IsNullOrWhiteSpace(userMessage) || string.IsNullOrWhiteSpace(finalText))
        {
            return false;
        }

        if (successfulToolNames.Count == 0)
        {
            return false;
        }

        return successfulToolNames.Any(t => !string.IsNullOrWhiteSpace(t) && !TrivialReadOnlyTools.Contains(t))
               || successfulToolNames.Count >= 2;
    }

    public static TalaTaskMemoryEpisode FromTurn(
        Guid turnRowId,
        string userMessage,
        string finalText,
        IReadOnlyList<(string ToolName, string? ResultJson, bool IsError)> toolCalls,
        DateTimeOffset observedAtUtc,
        Func<string, string>? sanitize = null)
    {
        var cleanAsk = CleanText(userMessage, 180, sanitize);
        var cleanOutcome = CleanText(finalText, 240, sanitize);

        var succeededCalls = toolCalls
            .Where(t => !t.IsError && !IsSoftFailure(t.ResultJson) && !string.IsNullOrWhiteSpace(t.ToolName))
            .ToList();

        var successfulTools = succeededCalls
            .Select(t => t.ToolName.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var tags = new List<string> { "tala-task" };
        foreach (var tool in successfulTools)
        {
            AddDomainTag(tool, tags);
        }

        var title = string.IsNullOrWhiteSpace(cleanAsk)
            ? "Tala task"
            : TrimSingleLine(cleanAsk, 80);

        var factText =
            $"Request: \"{cleanAsk}\". " +
            $"Handled on {observedAtUtc:yyyy-MM-dd} via {string.Join(", ", successfulTools.Take(6))}. " +
            $"Result: {cleanOutcome}";
        if (factText.Length > MaxFactTextChars)
        {
            factText = factText[..(MaxFactTextChars - 1)] + "…";
        }

        var entities = new List<TalaTaskEntityDraft>
        {
            new(title, "event", factText),
        };
        var relations = new List<TalaTaskRelationDraft>();
        var seenEntities = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { title };

        foreach (var call in succeededCalls)
        {
            var domain = ClassifyDomain(call.ToolName);
            var target = ExtractTargetLabel(call.ResultJson, sanitize) ?? domain;
            if (!string.IsNullOrWhiteSpace(target) && seenEntities.Add(target))
            {
                entities.Add(new TalaTaskEntityDraft(target, EntityTypeForDomain(domain), $"Updated via {call.ToolName}"));
            }

            if (!string.IsNullOrWhiteSpace(target) && !string.Equals(target, title, StringComparison.OrdinalIgnoreCase))
            {
                relations.Add(new TalaTaskRelationDraft(title, PredicateForTool(call.ToolName), target));
            }
        }

        return new TalaTaskMemoryEpisode(
            SourceId: $"tala-turn:{turnRowId:N}",
            Title: title,
            FactText: factText,
            Tags: tags,
            ObservedAtUtc: observedAtUtc,
            Entities: entities,
            Relations: relations);
    }

    public static TalaTaskMemoryEpisode FromCompletedMission(
        ContinualObjectiveSnapshot mission,
        Func<string, string>? sanitize = null)
    {
        ArgumentNullException.ThrowIfNull(mission);

        var summary = CleanText(mission.ObjectiveSummary, 100, sanitize);
        if (string.IsNullOrWhiteSpace(summary))
        {
            summary = CleanText(mission.ObjectiveText, 100, sanitize);
        }

        var title = string.IsNullOrWhiteSpace(summary) ? "Background task" : TrimSingleLine(summary, 80);
        var tools = mission.Receipts
            .Where(r => r.WasDispatched && !r.IsError && !string.IsNullOrWhiteSpace(r.ToolName))
            .Select(r => r.ToolName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToList();

        var outcome = CleanText(mission.LastOutput ?? mission.ObjectiveSummary, 260, sanitize);
        var toolsText = tools.Count > 0 ? $" using {string.Join(", ", tools)}" : "";
        var factText =
            $"Background task completed on {mission.UpdatedAtUtc:yyyy-MM-dd}{toolsText}: {title}. " +
            $"Result: {outcome}";
        if (factText.Length > MaxFactTextChars)
        {
            factText = factText[..(MaxFactTextChars - 1)] + "…";
        }

        var tags = new List<string> { "tala-mission", "background-task" };
        foreach (var tool in tools)
        {
            AddDomainTag(tool, tags);
        }

        var entities = new List<TalaTaskEntityDraft>
        {
            new(title, "topic", factText),
        };
        var relations = new List<TalaTaskRelationDraft>();
        foreach (var tool in tools.Take(4))
        {
            var domain = ClassifyDomain(tool);
            if (!string.IsNullOrWhiteSpace(domain) && !string.Equals(domain, title, StringComparison.OrdinalIgnoreCase))
            {
                if (entities.All(e => !string.Equals(e.Name, domain, StringComparison.OrdinalIgnoreCase)))
                {
                    entities.Add(new TalaTaskEntityDraft(domain, "topic", $"Background task area ({tool})"));
                }

                relations.Add(new TalaTaskRelationDraft(title, "concerns", domain));
            }
        }

        return new TalaTaskMemoryEpisode(
            SourceId: $"tala-mission:{mission.Id:N}",
            Title: title,
            FactText: factText,
            Tags: tags,
            ObservedAtUtc: mission.UpdatedAtUtc,
            Entities: entities,
            Relations: relations);
    }

    private static string ClassifyDomain(string toolName)
    {
        if (toolName.StartsWith("calendar.", StringComparison.OrdinalIgnoreCase)
            || toolName.StartsWith("shared.calendar-", StringComparison.OrdinalIgnoreCase))
            return "Calendar";
        if (toolName.StartsWith("workers.", StringComparison.OrdinalIgnoreCase)
            || toolName.StartsWith("agents.", StringComparison.OrdinalIgnoreCase))
            return "Agents";
        if (toolName.StartsWith("skills.", StringComparison.OrdinalIgnoreCase))
            return "Playbooks";
        if (toolName.StartsWith("today.", StringComparison.OrdinalIgnoreCase)
            || toolName.StartsWith("appearance.", StringComparison.OrdinalIgnoreCase)
            || toolName.StartsWith("voice.", StringComparison.OrdinalIgnoreCase)
            || toolName.StartsWith("inbox.", StringComparison.OrdinalIgnoreCase)
            || toolName.StartsWith("vacation.", StringComparison.OrdinalIgnoreCase)
            || toolName.StartsWith("spam.", StringComparison.OrdinalIgnoreCase)
            || toolName.StartsWith("spend-guard.", StringComparison.OrdinalIgnoreCase))
            return "Talavine Settings";
        if (toolName.StartsWith("missions.", StringComparison.OrdinalIgnoreCase))
            return "Background Tasks";
        if (toolName.StartsWith("schedules.", StringComparison.OrdinalIgnoreCase))
            return "Schedules";
        if (toolName.StartsWith("message_watch.", StringComparison.OrdinalIgnoreCase))
            return "Alerts & Watches";
        if (toolName.StartsWith("humantasks.", StringComparison.OrdinalIgnoreCase))
            return "Pending Decisions";
        return "Talavine Tasks";
    }

    private static string EntityTypeForDomain(string domain) => domain switch
    {
        "Agents" => "agent",
        "Playbooks" => "playbook",
        "Talavine Settings" => "setting",
        "Calendar" => "event",
        "Background Tasks" => "mission",
        _ => "topic",
    };

    private static string PredicateForTool(string toolName) => toolName.ToLowerInvariant() switch
    {
        "workers.create" => "created_agent",
        "agents.edit_recipe" or "workers.set_state" => "configured_agent",
        "agents.send_instruction" => "instructed_agent",
        "calendar.create-event" or "calendar.update-event" or "calendar.delete-event" => "updated_calendar",
        "skills.run" => "ran_playbook",
        "skills.create" or "skills.build_guided" or "skills.promote_draft" or "skills.set_enabled" => "configured_playbook",
        "missions.create" or "missions.pause" or "missions.resume" or "missions.cancel" => "managed_background_task",
        "humantasks.resolve" or "humantasks.dismiss" => "resolved_decision",
        _ => "completed_with",
    };

    private static void AddDomainTag(string toolName, List<string> tags)
    {
        var domain = ClassifyDomain(toolName).ToLowerInvariant().Replace(' ', '-');
        if (!tags.Contains(domain, StringComparer.OrdinalIgnoreCase))
        {
            tags.Add(domain);
        }
    }

    private static string? ExtractTargetLabel(string? json, Func<string, string>? sanitize)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var key in TargetJsonKeys)
            {
                if (TryGetStringPropertyCaseInsensitive(doc.RootElement, key, out var text)
                    && !string.IsNullOrWhiteSpace(text)
                    && !Guid.TryParse(text, out _))
                {
                    var cleaned = CleanText(text, 70, sanitize);
                    if (!string.IsNullOrWhiteSpace(cleaned))
                    {
                        return TrimSingleLine(cleaned, 70);
                    }
                }
            }

            if (TryGetBooleanPropertyCaseInsensitive(doc.RootElement, "darkMode", out var darkMode))
            {
                return darkMode ? "Dark mode" : "Light mode";
            }

            if (TryGetStringPropertyCaseInsensitive(doc.RootElement, "deepLink", out var deepLink)
                && string.Equals(deepLink, "/today", StringComparison.OrdinalIgnoreCase))
            {
                return "Today layout";
            }
        }
        catch (JsonException)
        {
            // Result isn't JSON; skip structured label extraction.
        }

        return null;
    }

    private static bool TryGetStringPropertyCaseInsensitive(JsonElement obj, string name, out string? value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String)
            {
                value = prop.Value.GetString();
                return true;
            }
        }

        value = null;
        return false;
    }

    private static bool TryGetBooleanPropertyCaseInsensitive(JsonElement obj, string name, out bool value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                && (prop.Value.ValueKind == JsonValueKind.True || prop.Value.ValueKind == JsonValueKind.False))
            {
                value = prop.Value.GetBoolean();
                return true;
            }
        }

        value = false;
        return false;
    }

    private static string CleanText(string? raw, int maxChars, Func<string, string>? sanitize)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var text = sanitize is null ? raw.Trim() : sanitize(raw.Trim());
        text = string.Join(' ', text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
        if (text.Length > maxChars)
        {
            text = text[..(maxChars - 1)] + "…";
        }

        return text;
    }

    private static string TrimSingleLine(string text, int maxChars)
    {
        var compact = string.Join(' ', text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
        return compact.Length > maxChars ? compact[..(maxChars - 1)] + "…" : compact;
    }
}
