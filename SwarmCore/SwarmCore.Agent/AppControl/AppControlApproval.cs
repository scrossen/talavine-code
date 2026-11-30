using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Interactions;
using SwarmCore.Agent.ToolUseEngine;

namespace SwarmCore.Agent.AppControl;

/// <summary>The answers an owner can give on a connected-agent approval card.</summary>
public static class AppControlApprovalChoice
{
    public const string ApproveOnce = "approve-once";
    public const string ApproveAndAllowScope = "approve-and-allow-scope";
    public const string Decline = "decline";

    /// <summary>The choices for one card; the standing-scope answer is offered only for a send whose account and recipients are known.</summary>
    public static IReadOnlyList<InteractionChoice> For(bool offersStandingScope)
    {
        var choices = new List<InteractionChoice>
        {
            new(ApproveOnce, "Approve once", "Run exactly this action now, one time."),
        };
        if (offersStandingScope)
            choices.Add(new(ApproveAndAllowScope, "Approve and allow for 30 days",
                $"Also let this agent send from this account to these recipients for {ConnectedAgentSendScope.DefaultAuthorityDays} days, "
                + $"up to {ConnectedAgentSendScope.DefaultDailyLimit} a day, without asking each time."));
        choices.Add(new(Decline, "Decline", "Do not run it. The agent is told the action was declined."));
        return choices;
    }
}

/// <summary>
/// The account and recipients of a send, read from the tool input's conventional fields
/// (<c>accountId</c>; <c>to</c>/<c>cc</c>/<c>bcc</c>/<c>recipients</c> as a string or array). Tools with another
/// shape have no envelope: they can still be approved once, but never under a standing scope.
/// </summary>
public sealed record AppControlSendEnvelope(Guid AccountId, IReadOnlyList<string> Recipients, string? Subject, string? Body)
{
    private static readonly string[] RecipientFields = ["to", "cc", "bcc", "recipients"];
    private static readonly string[] SubjectFields = ["subject", "title"];
    private static readonly string[] BodyFields = ["text", "body", "textBody", "message", "content"];

    /// <summary>More recipients than this (or a longer list) is not summarized as an envelope; the card shows the input instead.</summary>
    public const int MaxRecipients = 25;
    public const int MaxRecipientsChars = 1500;

    /// <summary>
    /// The envelope, or null when the input has no account, no recipients, too many recipients, or a recipient that is
    /// not one bare address (display names, quotes, angle brackets or whitespace): those sends are approved once from
    /// the raw input, never summarized and never widened into a standing scope.
    /// </summary>
    public static AppControlSendEnvelope? TryRead(JsonObject input)
    {
        var accountRaw = input["accountId"] ?? input["account_id"];
        if (accountRaw is not JsonValue accountValue || !accountValue.TryGetValue<string>(out var accountText)
            || !Guid.TryParse(accountText, out var accountId) || accountId == Guid.Empty)
            return null;
        var raw = RecipientFields.SelectMany(field => Strings(input[field])).ToArray();
        if (raw.Length == 0 || raw.Any(r => !IsBareAddress(r))) return null;
        var recipients = raw.Select(NormalizeAddress).Distinct(StringComparer.Ordinal).ToArray();
        if (recipients.Length > MaxRecipients || string.Join(", ", recipients).Length > MaxRecipientsChars) return null;
        return new AppControlSendEnvelope(accountId, recipients, FirstString(input, SubjectFields), FirstString(input, BodyFields));
    }

    /// <summary>One address and nothing else: no display name, quotes, angle brackets, whitespace or control characters, exactly one '@'.</summary>
    public static bool IsBareAddress(string raw)
    {
        var value = raw.Trim();
        if (value.Length is 0 or > 320) return false;
        if (value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '<' or '>' or '"' or ',' or ';')) return false;
        var at = value.IndexOf('@');
        return at > 0 && at == value.LastIndexOf('@') && at < value.Length - 1;
    }

    /// <summary>"Dana Whitfield &lt;dana@example.com&gt;" and "DANA@Example.com " both read as "dana@example.com".</summary>
    public static string NormalizeAddress(string raw)
    {
        var value = raw.Trim();
        var open = value.LastIndexOf('<');
        var close = value.LastIndexOf('>');
        if (open >= 0 && close > open) value = value[(open + 1)..close];
        return value.Trim().Trim('"').ToLowerInvariant();
    }

    private static IEnumerable<string> Strings(JsonNode? node) => node switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) => text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        JsonArray array => array.SelectMany(Strings),
        _ => [],
    };

    private static string? FirstString(JsonObject input, string[] fields)
    {
        foreach (var field in fields)
            if (input[field] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)) return text;
        return null;
    }
}

/// <summary>
/// What the owner sees on an approval card and what a retry is checked against: the tool, the person's request, the
/// recipient/subject/body digest and the SHA-256 of the canonical input. The prompt is both the human text and the
/// machine record (its labeled lines are read back by <see cref="ReadInputHash"/> and <see cref="ReadEnvelope"/>),
/// so one durable interaction row is the whole approval; no second queue exists.
/// </summary>
public sealed record AppControlApprovalDigest(string ToolId, string Title, string Prompt, string InputHash, AppControlSendEnvelope? Envelope)
{
    public const string HashLabel = "Input SHA-256: ";
    private const string AccountLabel = "Account: ";
    private const string RecipientsLabel = "Recipients: ";
    private const int MaxRequest = 400;
    private const int MaxBody = 600;
    private const int MaxInput = 1200;
    private const int MaxTitle = 300;

    public static AppControlApprovalDigest Build(ToolDescriptor tool, JsonObject input, string request, string appName)
    {
        var hash = HashInput(input, request);
        var envelope = tool.SideEffect == ToolSideEffect.ExternalSend ? AppControlSendEnvelope.TryRead(input) : null;
        var prompt = new StringBuilder();
        prompt.Append("A connected agent asked ").Append(appName).Append(" to run ").Append(tool.ToolId).Append('.').AppendLine();
        // Plain words for the card's headline, and the declared effect, so a host never has to guess from the tool id.
        prompt.Append("Action: ").AppendLine(OneLine(string.IsNullOrWhiteSpace(tool.Description) ? tool.ToolId : tool.Description, 200));
        prompt.Append("Effect: ").AppendLine(tool.SideEffect.ToString());
        prompt.Append("Request: ").AppendLine(OneLine(request, MaxRequest));
        string title;
        if (envelope is not null)
        {
            prompt.Append(AccountLabel).AppendLine(envelope.AccountId.ToString("D"));
            prompt.Append(RecipientsLabel).AppendLine(string.Join(", ", envelope.Recipients));
            if (envelope.Subject is { } subject) prompt.Append("Subject: ").AppendLine(OneLine(subject, 200));
            if (envelope.Body is { } body)
            {
                var shown = OneLine(body, MaxBody);
                prompt.Append("Body: ").Append(shown);
                if (shown.Length < body.Length) prompt.Append(" (showing ").Append(MaxBody).Append(" of ").Append(body.Length).Append(" characters; the approval covers the whole message)");
                prompt.AppendLine();
            }
            var others = envelope.Recipients.Count - 1;
            title = $"{tool.ToolId} to {envelope.Recipients[0]}{(others > 0 ? $" and {others} more" : "")}";
        }
        else
        {
            prompt.Append("Input: ").AppendLine(OneLine(AgentActionReceiptSanitizer.SanitizeInput(input, MaxInput), MaxInput));
            title = tool.ToolId;
        }
        prompt.Append(HashLabel).Append(hash);
        return new(tool.ToolId, title.Length <= MaxTitle ? title : title[..MaxTitle], prompt.ToString(), hash, envelope);
    }

    /// <summary>
    /// SHA-256 (lowercase hex) of the stated request plus the input with object keys sorted: a retry that only reorders
    /// keys still matches; different values, a different value spelling, or different request words do not.
    /// </summary>
    public static string HashInput(JsonObject input, string request)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join(' ', request.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) + "\n" + (Canonical(input)?.ToJsonString() ?? "{}"))));

    /// <summary>The hash recorded on a card, or null for a prompt this type did not write.</summary>
    public static string? ReadInputHash(string prompt)
    {
        var line = Lines(prompt).LastOrDefault(l => l.StartsWith(HashLabel, StringComparison.Ordinal));
        var hash = line?[HashLabel.Length..].Trim();
        return hash is { Length: 64 } && hash.All(Uri.IsHexDigit) ? hash.ToLowerInvariant() : null;
    }

    /// <summary>The account and recipients recorded on a card; null when the card was not for a send.</summary>
    public static (Guid AccountId, IReadOnlyList<string> Recipients)? ReadEnvelope(string prompt)
    {
        Guid? account = null;
        string[]? recipients = null;
        foreach (var line in Lines(prompt))
        {
            if (line.StartsWith(AccountLabel, StringComparison.Ordinal) && Guid.TryParse(line[AccountLabel.Length..].Trim(), out var id)) account = id;
            else if (line.StartsWith(RecipientsLabel, StringComparison.Ordinal))
                recipients = line[RecipientsLabel.Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(AppControlSendEnvelope.NormalizeAddress).Where(r => r.Length > 0).ToArray();
        }
        return account is { } a && a != Guid.Empty && recipients is { Length: > 0 } ? (a, recipients) : null;
    }

    private static IEnumerable<string> Lines(string prompt) => prompt.Split('\n').Select(l => l.TrimEnd('\r'));

    private static string OneLine(string value, int max)
    {
        var collapsed = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= max ? collapsed : collapsed[..max] + "…";
    }

    private static JsonNode? Canonical(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Canonical(p.Value)))),
        JsonArray array => new JsonArray(array.Select(Canonical).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };
}

/// <summary>A new approval card, handed to the host once so it can mirror it (a phone push, a task list).</summary>
public sealed record AppControlApprovalPending(string InteractionId, Guid OperationId, Guid GrantId, AppControlApprovalDigest Digest, IReadOnlyList<InteractionChoice> Choices);

/// <summary>Shared identifiers for connected-agent approvals, used by the surface and by host surfaces that list or answer them.</summary>
public static class AppControlApproval
{
    public const string OwnerKind = "app-control";
    public const string CallerRequestPrefix = "app-control:";

    /// <summary>The authority a connected agent's ordinary (read/local-write) calls run under; hosts may override it in <see cref="AppControlOptions.Authority"/>.</summary>
    public const string DefaultAuthority = "local-app-control";
    public const string OwnerApprovalPrefix = "owner-approval:";

    /// <summary>
    /// True when a turn runs on a connected agent's behalf, under any of the authorities this surface issues. Host tools
    /// that record the person's own decision (answering an approval, for one) refuse such turns, so an agent can never
    /// approve itself through the app's own task tools.
    /// </summary>
    public static bool IsConnectedAgentAuthority(string? authority)
        => authority is not null
           && (string.Equals(authority, DefaultAuthority, StringComparison.Ordinal)
               || authority.StartsWith(OwnerApprovalPrefix, StringComparison.Ordinal)
               || authority.StartsWith(ConnectedAgentSendScopeAuthorizer.AuthorityPrefix, StringComparison.Ordinal));

    /// <summary>Result <c>state</c> values a connected agent sees from call_tool for a guarded action.</summary>
    public const string ApprovalPendingState = "ApprovalPending";
    public const string DeclinedState = "Declined";
    public const string RefusedState = "Refused";

    public static string CallerRequestId(Guid operationId) => CallerRequestPrefix + operationId.ToString("D");

    /// <summary>The single-use authority an approved operation runs under.</summary>
    public static string OwnerApprovalAuthority(string interactionId) => OwnerApprovalPrefix + interactionId;

    public static bool IsApproved(InteractionRequestSnapshot snapshot)
        => snapshot.State == InteractionRequestState.Resolved && snapshot.Resolution?.Kind == InteractionResolutionKind.Approved;

    public static bool IsDeclined(InteractionRequestSnapshot snapshot)
        => snapshot.State is InteractionRequestState.Cancelled or InteractionRequestState.Superseded
           || (snapshot.State == InteractionRequestState.Resolved && snapshot.Resolution?.Kind != InteractionResolutionKind.Approved);

    /// <summary>True when the owner answered "approve and allow": the host may derive a standing scope from this card.</summary>
    public static bool GrantsStandingScope(InteractionRequestSnapshot snapshot)
        => IsApproved(snapshot) && string.Equals(snapshot.Resolution?.ChoiceId, AppControlApprovalChoice.ApproveAndAllowScope, StringComparison.Ordinal);
}
