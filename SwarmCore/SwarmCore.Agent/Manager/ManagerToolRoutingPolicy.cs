using SwarmCore.Agent.Runtime;

namespace SwarmCore.Agent.Manager;

/// <summary>
/// Pure routing policy for the Agent Manager surface and cross-chat background
/// task / worker / human-task / watch tool families.
/// </summary>
public static class ManagerToolRoutingPolicy
{
    public static readonly string[] ManagerCoreToolIds =
    [
        AgentManagerProfileContract.OverviewToolId,
        AgentManagerProfileContract.RecallToolId,
        "context.remember",
        "missions.create",
        "missions.list",
        "missions.inspect",
        "missions.pause",
        "missions.resume",
        "missions.cancel",
        "workers.list",
        "workers.runs",
        "workers.investigate",
        "workers.set_state",
        "workers.create",
        "workers.list_roles",
        "agents.get_recipe",
        "agents.edit_recipe",
        "agents.send_instruction",
        "schedules.list",
        "schedules.create",
        "schedules.update",
        "message_watch.list",
        "message_watch.create",
        "humantasks.list_pending",
        "humantasks.resolve",
        "accounts.list",
        "today.layout",
        "today.update_card",
    ];

    public static readonly string[] MissionWorkflowToolIds =
    [
        "missions.create",
        "missions.list",
        "missions.inspect",
        "missions.pause",
        "missions.resume",
        "missions.cancel",
        AgentManagerProfileContract.OverviewToolId,
    ];

    public static readonly string[] WorkerManagementToolIds =
    [
        "workers.investigate",
        "workers.runs",
        "workers.list",
        "workers.set_state",
        "agents.get_recipe",
        "agents.edit_recipe",
        "agents.send_instruction",
        AgentManagerProfileContract.OverviewToolId,
    ];

    public static readonly string[] HumanTaskWorkflowToolIds =
    [
        "humantasks.list_pending",
        "humantasks.get",
        "humantasks.resolve",
        "humantasks.dismiss",
    ];

    public static readonly string[] MessageWatchWorkflowToolIds =
    [
        "message_watch.list",
        "message_watch.create",
        "message_watch.cancel",
    ];

    public static readonly string[] CalendarWorkflowToolIds =
    [
        "shared.calendar-list-events",
        "calendar.create-event",
        "calendar.update-event",
        "calendar.delete-event",
        "calendar.list_accounts",
        "calendar.set_enabled",
        "calendar.sync_now",
    ];

    public static readonly string[] TodayLayoutWorkflowToolIds =
    [
        "today.layout",
        "today.update_card",
    ];

    public static readonly string[] AppearanceSettingsToolIds =
    [
        "appearance.get",
        "appearance.update",
    ];

    public static readonly string[] VoiceSettingsToolIds =
    [
        "voice.get",
        "voice.update",
    ];

    public static readonly string[] MailPolicySettingsToolIds =
    [
        "inbox.get_policy",
        "inbox.set_policy",
        "inbox.list_rules",
        "inbox.create_rule",
        "inbox.delete_rule",
        "vacation.get",
        "vacation.set",
        "spam.block_sender",
        "spam.trust_sender",
    ];

    public static readonly string[] SystemSettingsToolIds =
    [
        "spend-guard.get",
        "spend-guard.set",
        "backup.status",
        "sync.status",
        "model-scout.status",
        "catalog.search_tools",
    ];

    public static readonly string[] MobilePairingToolIds =
    [
        AgentManagerProfileContract.MobilePairingToolId,
    ];

    public static readonly string[] SettingsWorkflowToolIds =
    [
        .. TodayLayoutWorkflowToolIds,
        .. AppearanceSettingsToolIds,
        .. VoiceSettingsToolIds,
        .. MailPolicySettingsToolIds,
        .. SystemSettingsToolIds,
        .. MobilePairingToolIds,
    ];

    public static readonly string[] PlaybookWorkflowToolIds =
    [
        "skills.search",
        "skills.run",
        "skills.read_resource",
        "skills.create",
        "skills.build_guided",
        "skills.set_enabled",
        "skills.list_drafts",
        "skills.promote_draft",
        "catalog.search_tools",
    ];

    public static readonly string[] MemoryRecallWorkflowToolIds =
    [
        AgentManagerProfileContract.RecallToolId,
        "context.build-pack",
        "context.remember",
        "continual.history",
        "chats.read",
        "personal-memory.search",
        "personal-memory.remember",
        "personal-memory.list",
    ];

    private static readonly HashSet<string> BackgroundIntentTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "mission", "missions", "background", "async", "asynchronously"
    };

    private static readonly string[] BackgroundPhrases =
    [
        "in the background",
        "behind the scenes",
        "keep working on",
        "let me know when",
        "report back when",
        "run a background",
        "background task"
    ];

    private static readonly HashSet<string> HumanTaskIntentTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "approval", "approvals", "decision", "decisions", "humantask", "humantasks", "waiting", "pending"
    };

    private static readonly HashSet<string> MessageWatchIntentTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "watch", "watches", "alert", "alerts", "notify"
    };

    private static readonly HashSet<string> AgentManagementIntentTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "agent", "agents", "worker", "workers", "employee", "employees",
        "mission", "missions", "schedule", "schedules", "watch", "watches",
        "background", "manager"
    };

    private static readonly HashSet<string> CalendarIntentTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "calendar", "calendars", "appointment", "appointments", "availability", "reschedule"
    };

    private static readonly string[] CalendarPhrases =
    [
        "calendar event",
        "on my calendar",
        "add to calendar",
        "schedule a meeting",
        "schedule an event",
        "schedule a call",
        "create an event",
        "create a meeting",
        "update the event",
        "cancel the meeting",
        "book time"
    ];

    private static readonly HashSet<string> TodayLayoutIntentTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "unpin"
    };

    private static readonly string[] TodayLayoutPhrases =
    [
        "today page",
        "today layout",
        "today card",
        "today cards",
        "on today",
        "pin my calendar",
        "pin the ",
        "hide the ",
        "show the "
    ];

    private static readonly HashSet<string> AppearanceIntentTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "appearance", "theme", "font"
    };

    private static readonly string[] AppearancePhrases =
    [
        "dark mode",
        "light mode",
        "zoom level",
        "accent color"
    ];

    private static readonly HashSet<string> VoiceIntentTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "whisper"
    };

    private static readonly string[] VoicePhrases =
    [
        "voice setting",
        "voice settings",
        "transcription setting",
        "speech to text",
        "microphone setting"
    ];

    private static readonly HashSet<string> MailPolicyIntentTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "vacation", "autoresponder"
    };

    private static readonly string[] MailPolicyPhrases =
    [
        "out of office",
        "inbox policy",
        "inbox rule",
        "inbox rules",
        "block sender",
        "trust sender",
        "spam setting",
        "spam settings",
        "vacation responder"
    ];

    private static readonly HashSet<string> SystemSettingsIntentTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "setting", "settings", "preference", "preferences"
    };

    private static readonly string[] SystemSettingsPhrases =
    [
        "spend guard",
        "spending cap",
        "spending limit",
        "backup status",
        "change setting",
        "change my settings",
        "talavine settings"
    ];

    private static readonly HashSet<string> PlaybookIntentTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "playbook", "playbooks", "skill", "skills", "workflow", "workflows", "automation"
    };

    private static readonly string[] PlaybookPhrases =
    [
        "run a playbook",
        "set up a playbook",
        "create a playbook",
        "new feature"
    ];

    private static readonly HashSet<string> EmptyTokenSet = new(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] MobilePairingPhrases =
    [
        "pair my phone",
        "pair a phone",
        "pair phone",
        "pair iphone",
        "pair my iphone",
        "pair android",
        "pair my android",
        "pair mobile",
        "connect my phone",
        "connect a phone",
        "connect iphone",
        "connect android",
        "connect mobile",
        "phone pairing",
        "mobile pairing",
        "pairing code",
        "mobile companion",
        "mobile app",
        "talavine mobile",
        "chat on my phone",
        "tala on my phone",
    ];

    private static readonly HashSet<string> MemoryRecallIntentTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "remember", "recall", "forgot", "previously"
    };

    private static readonly string[] MemoryRecallPhrases =
    [
        "did we",
        "we set up",
        "we changed",
        "we ran",
        "told you",
        "what did i tell",
        "how did we",
        "last time we",
        "what we did"
    ];

    public static bool IsManagerSurface(string? profileName, CurrentViewSnapshot? view) =>
        string.Equals(profileName, AgentManagerProfileContract.ProfileName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(profileName, AgentManagerProfileContract.LegacyProfileName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(view?.Kind, AgentManagerProfileContract.ViewSnapshotKind, StringComparison.OrdinalIgnoreCase)
        || string.Equals(view?.Kind, "agents-hub", StringComparison.OrdinalIgnoreCase);

    public static bool IsBackgroundTaskIntent(IReadOnlySet<string> intentTokens, string? rawMessage)
        => Matches(intentTokens, rawMessage, BackgroundIntentTokens, BackgroundPhrases);

    public static bool IsHumanTaskIntent(IReadOnlySet<string> intentTokens)
        => Matches(intentTokens, null, HumanTaskIntentTokens, []);

    public static bool IsMessageWatchIntent(IReadOnlySet<string> intentTokens)
        => Matches(intentTokens, null, MessageWatchIntentTokens, []);

    public static bool IsAgentManagementIntent(IReadOnlySet<string> intentTokens)
        => Matches(intentTokens, null, AgentManagementIntentTokens, []);

    public static bool IsCalendarIntent(IReadOnlySet<string> intentTokens, string? rawMessage)
        => Matches(intentTokens, rawMessage, CalendarIntentTokens, CalendarPhrases);

    public static bool IsTodayLayoutIntent(IReadOnlySet<string> intentTokens, string? rawMessage)
        => Matches(intentTokens, rawMessage, TodayLayoutIntentTokens, TodayLayoutPhrases);

    public static bool IsAppearanceIntent(IReadOnlySet<string> intentTokens, string? rawMessage)
        => Matches(intentTokens, rawMessage, AppearanceIntentTokens, AppearancePhrases);

    public static bool IsVoiceSettingsIntent(IReadOnlySet<string> intentTokens, string? rawMessage)
        => Matches(intentTokens, rawMessage, VoiceIntentTokens, VoicePhrases);

    public static bool IsMailPolicySettingsIntent(IReadOnlySet<string> intentTokens, string? rawMessage)
        => Matches(intentTokens, rawMessage, MailPolicyIntentTokens, MailPolicyPhrases);

    public static bool IsSystemSettingsIntent(IReadOnlySet<string> intentTokens, string? rawMessage)
        => Matches(intentTokens, rawMessage, SystemSettingsIntentTokens, SystemSettingsPhrases);

    public static bool IsMobilePairingIntent(IReadOnlySet<string> intentTokens, string? rawMessage)
        => Matches(intentTokens, rawMessage, EmptyTokenSet, MobilePairingPhrases);

    public static bool IsSettingsIntent(IReadOnlySet<string> intentTokens, string? rawMessage)
        => IsTodayLayoutIntent(intentTokens, rawMessage)
           || IsAppearanceIntent(intentTokens, rawMessage)
           || IsVoiceSettingsIntent(intentTokens, rawMessage)
           || IsMailPolicySettingsIntent(intentTokens, rawMessage)
           || IsSystemSettingsIntent(intentTokens, rawMessage)
           || IsMobilePairingIntent(intentTokens, rawMessage);

    public static bool IsPlaybookIntent(IReadOnlySet<string> intentTokens, string? rawMessage)
        => Matches(intentTokens, rawMessage, PlaybookIntentTokens, PlaybookPhrases);

    public static bool IsMemoryRecallIntent(IReadOnlySet<string> intentTokens, string? rawMessage)
        => Matches(intentTokens, rawMessage, MemoryRecallIntentTokens, MemoryRecallPhrases);

    private static bool Matches(
        IReadOnlySet<string> intentTokens,
        string? rawMessage,
        IReadOnlySet<string> tokenSet,
        IReadOnlyList<string> phrases)
    {
        foreach (var token in tokenSet)
        {
            if (intentTokens.Contains(token))
            {
                return true;
            }
        }

        if (string.IsNullOrWhiteSpace(rawMessage))
        {
            return false;
        }

        foreach (var phrase in phrases)
        {
            if (rawMessage.Contains(phrase, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
