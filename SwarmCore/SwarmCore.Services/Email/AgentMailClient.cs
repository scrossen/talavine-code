using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SwarmCore.Services.Email;

public interface IAgentMailClient
{
    Task<AgentMailInbox> CreateInboxAsync(string managementKey, AgentMailAddress address, string displayName, CancellationToken ct);
    Task<AgentMailMailboxKey> CreateMailboxKeyAsync(string managementKey, string inboxId, string name, CancellationToken ct);
    Task<AgentMailInbox> GetInboxAsync(string mailboxKey, string inboxId, CancellationToken ct)
        => throw new NotSupportedException();
    Task<AgentMailSendReceipt> SendMessageAsync(string mailboxKey, string inboxId, AgentMailMessageSend message, string idempotencyKey, CancellationToken ct)
        => throw new NotSupportedException();
    Task<AgentMailSendReceipt> ReplyAsync(string mailboxKey, string inboxId, string messageId, AgentMailMessageSend message, string idempotencyKey, CancellationToken ct)
        => throw new NotSupportedException();
    Task<AgentMailMessage> GetMessageAsync(string mailboxKey, string inboxId, string messageId, CancellationToken ct)
        => throw new NotSupportedException();
    Task<AgentMailMessagePage> ListSentMessagesAsync(string mailboxKey, string inboxId, DateTime afterUtc, CancellationToken ct)
        => throw new NotSupportedException();
}

public sealed record AgentMailSendReceipt(string MessageId, string ThreadId);
public sealed record AgentMailAttachment(string FileName, string ContentType, string Disposition, string? ContentId, byte[] Bytes);
public sealed record AgentMailMessageSend(string Recipient, string Subject, string Body, bool Html,
    IReadOnlyDictionary<string, string> Headers, IReadOnlyList<AgentMailAttachment>? Attachments = null);
public sealed record AgentMailMessage(string InboxId, string MessageId, string ThreadId, string From, IReadOnlyList<string> To,
    string Subject, string? Text, string? Html, IReadOnlyDictionary<string, string> Headers,
    string? InReplyTo, IReadOnlyList<string> References, int AttachmentCount);
public sealed record AgentMailMessagePage(IReadOnlyList<AgentMailMessage> Messages, bool HasMore);

/// <summary>Canonical requested address and a deterministic, organization-scoped provider operation ID.</summary>
public sealed record AgentMailAddress
{
    public string Username { get; }
    public string Domain { get; }
    public string Email => Username + "@" + Domain;
    public string ClientId => "talavine-mailbox-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Email)));

    public AgentMailAddress(string username, string? domain = null)
    {
        Username = (username ?? "").Trim().ToLowerInvariant();
        Domain = string.IsNullOrWhiteSpace(domain) ? "agentmail.to" : domain.Trim().ToLowerInvariant();
        if (!Regex.IsMatch(Username, @"^[a-z0-9](?:[a-z0-9._-]{0,62}[a-z0-9])?$", RegexOptions.CultureInvariant)
            || Username.Contains("..", StringComparison.Ordinal)
            || Domain.Length > 253 || Uri.CheckHostName(Domain) != UriHostNameType.Dns || !Domain.Contains('.'))
            throw new ArgumentException("Choose a mailbox name using letters, numbers, dots, hyphens or underscores and a valid domain.");
    }
}

public sealed record AgentMailInbox(string InboxId, string Email);

/// <summary>Host-only credential. Never serialize or include in a model/tool result.</summary>
public sealed class AgentMailMailboxKey(string id, string secret)
{
    public string Id { get; } = id;
    [JsonIgnore] public string Secret { get; } = secret;
    public override string ToString() => "AgentMail mailbox credential (redacted)";
}

public sealed class AgentMailException(string message, bool definitiveRejection = false) : Exception(message)
{
    public bool DefinitiveRejection { get; } = definitiveRejection;
}

/// <summary>
/// Deterministic provider protocol. Hosts own credentials, durable claims, persistence and authority.
/// No retry middleware: inbox creation uses client_id; key creation must have a durable host claim.
/// </summary>
public sealed class AgentMailClient(HttpClient http) : IAgentMailClient
{
    public const string HttpClientName = "AgentMail";
    private static readonly Uri Api = new("https://api.agentmail.to/v0/");
    private static readonly string[] MailPermissions =
    [
        "inbox_read", "message_read", "message_update", "message_send", "message_delete",
        "label_spam_read", "label_trash_read", "label_blocked_read", "label_unauthenticated_read"
    ];

    public async Task<AgentMailInbox> GetInboxAsync(string mailboxKey, string inboxId, CancellationToken ct)
    {
        using var json = await MessageRequestAsync(HttpMethod.Get, InboxPath(inboxId), mailboxKey, null, null, ct).ConfigureAwait(false);
        var root = json.RootElement;
        if (Required(root, "inbox_id") != inboxId || Optional(root, "status") == "paused")
            throw new AgentMailException("The configured AgentMail inbox is unavailable.", true);
        return new(inboxId, Required(root, "email"));
    }

    public Task<AgentMailSendReceipt> SendMessageAsync(string mailboxKey, string inboxId, AgentMailMessageSend message,
        string idempotencyKey, CancellationToken ct)
        => SendAsync(mailboxKey, InboxPath(inboxId) + "/messages/send", message, idempotencyKey, false, ct);

    public Task<AgentMailSendReceipt> ReplyAsync(string mailboxKey, string inboxId, string messageId, AgentMailMessageSend message,
        string idempotencyKey, CancellationToken ct)
        => SendAsync(mailboxKey, InboxPath(inboxId) + "/messages/" + Segment(messageId) + "/reply", message, idempotencyKey, true, ct);

    private async Task<AgentMailSendReceipt> SendAsync(string key, string path, AgentMailMessageSend message,
        string idempotencyKey, bool reply, CancellationToken ct)
    {
        // The host persists this exact key and request before dispatch. Keys expire after 24h:
        // this client never retries; an uncertain host operation must reconcile through reads.
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 256 || idempotencyKey.Any(char.IsWhiteSpace)
            || string.IsNullOrWhiteSpace(message.Recipient) || message.Recipient.IndexOfAny(['\r', '\n']) >= 0
            || message.Subject.IndexOfAny(['\r', '\n']) >= 0
            || message.Headers.Any(h => h.Key.IndexOfAny(['\r', '\n', ':']) >= 0 || h.Value.IndexOfAny(['\r', '\n']) >= 0))
            throw new AgentMailException("An exact recipient, content and idempotency key are required.", true);
        var body = new Dictionary<string, object?>
        {
            ["to"] = new[] { message.Recipient }, [message.Html ? "html" : "text"] = message.Body,
            ["headers"] = message.Headers, ["track_opens"] = false
        };
        if (reply) body["reply_all"] = false; else body["subject"] = message.Subject;
        if (message.Attachments is { Count: > 0 }) body["attachments"] = message.Attachments.Select(a => new
        {
            filename = a.FileName, content_type = a.ContentType, content_disposition = a.Disposition,
            content_id = a.ContentId, content = Convert.ToBase64String(a.Bytes)
        }).ToArray();
        using var json = await MessageRequestAsync(HttpMethod.Post, path, key, body, idempotencyKey, ct).ConfigureAwait(false);
        return new(Required(json.RootElement, "message_id"), Required(json.RootElement, "thread_id"));
    }

    public async Task<AgentMailMessage> GetMessageAsync(string mailboxKey, string inboxId, string messageId, CancellationToken ct)
    {
        using var json = await MessageRequestAsync(HttpMethod.Get, InboxPath(inboxId) + "/messages/" + Segment(messageId), mailboxKey, null, null, ct).ConfigureAwait(false);
        var message = ReadMessage(json.RootElement, inboxId);
        if (message.MessageId != messageId) throw new AgentMailException("AgentMail returned a different message.");
        return message;
    }

    public async Task<AgentMailMessagePage> ListSentMessagesAsync(string mailboxKey, string inboxId, DateTime afterUtc, CancellationToken ct)
    {
        using var json = await MessageRequestAsync(HttpMethod.Get, InboxPath(inboxId) + "/messages?labels=sent&limit=50&include_trash=true&after="
            + Uri.EscapeDataString(afterUtc.ToUniversalTime().ToString("O")), mailboxKey, null, null, ct).ConfigureAwait(false);
        var root = json.RootElement;
        if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() > 50)
            throw new AgentMailException("AgentMail returned an invalid message window.");
        return new(messages.EnumerateArray().Select(x => ReadMessage(x, inboxId)).ToArray(), !string.IsNullOrEmpty(Optional(root, "next_page_token")));
    }

    private static AgentMailMessage ReadMessage(JsonElement root, string inboxId)
    {
        if (Required(root, "inbox_id") != inboxId) throw new AgentMailException("AgentMail returned a different inbox.");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("headers", out var values))
            foreach (var item in values.EnumerateObject()) headers.Add(item.Name, item.Value.GetString() ?? "");
        return new(inboxId, Required(root, "message_id"), Required(root, "thread_id"), Required(root, "from"), Strings(root, "to"),
            Optional(root, "subject") ?? "", Optional(root, "text"), Optional(root, "html"), headers,
            Optional(root, "in_reply_to"), Strings(root, "references"), root.TryGetProperty("attachments", out var parts) ? parts.GetArrayLength() : 0);
    }
    private static string[] Strings(JsonElement root, string name) => root.TryGetProperty(name, out var items)
        ? items.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : [];
    private static string? Optional(JsonElement root, string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string Segment(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 320 && !value.Any(char.IsControl)
        ? Uri.EscapeDataString(value) : throw new AgentMailException("An exact bounded AgentMail identity is required.", true);
    private static string InboxPath(string inboxId) => "inboxes/" + Segment(inboxId);

    private async Task<JsonDocument> MessageRequestAsync(HttpMethod method, string path, string key, object? body, string? operationKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsWhiteSpace)) throw new AgentMailException("The configured AgentMail mailbox credential is unavailable.", true);
        using var request = new HttpRequestMessage(method, new Uri(Api, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (operationKey is not null) request.Headers.Add("Idempotency-Key", operationKey);
        if (body is not null)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
            if (bytes.Length > 6_000_000) throw new AgentMailException("The approved AgentMail message exceeds the provider request limit.", true);
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new("application/json");
        }
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new AgentMailException(response.StatusCode == HttpStatusCode.Conflict
                ? "AgentMail refused a conflicting idempotency key. Preserve the original operation and reconcile it."
                : "AgentMail could not complete the mailbox operation. Verify the exact account and mailbox permissions.",
                (int)response.StatusCode is 400 or 401 or 403 or 404 or 409 or 422);
            // Bound the stream before buffering; provider error bodies are never read or exposed.
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var block = new byte[8192]; int read;
            while ((read = await stream.ReadAsync(block, ct).ConfigureAwait(false)) != 0)
            {
                if (buffer.Length + read > 2_000_000) throw new AgentMailException("AgentMail returned an unexpectedly large message response.");
                buffer.Write(block, 0, read);
            }
            return JsonDocument.Parse(buffer.ToArray());
        }
        catch (HttpRequestException) { throw new AgentMailException("AgentMail could not be reached. The request outcome may be unknown."); }
        catch (JsonException) { throw new AgentMailException("AgentMail returned an invalid message response."); }
    }

    public async Task<AgentMailInbox> CreateInboxAsync(string managementKey, AgentMailAddress address, string displayName, CancellationToken ct)
    {
        using var json = await PostAsync("inboxes", managementKey, new
        {
            username = address.Username, domain = address.Domain, display_name = displayName,
            client_id = address.ClientId
        }, ct).ConfigureAwait(false);
        var root = json.RootElement;
        var inboxId = Required(root, "inbox_id");
        var email = Required(root, "email");
        if (!string.Equals(email, address.Email, StringComparison.OrdinalIgnoreCase)
            || (root.TryGetProperty("status", out var status) && status.GetString() == "paused"))
            throw new AgentMailException("AgentMail returned a different or paused mailbox. Review the inbox in AgentMail before continuing.");
        return new(inboxId, email);
    }

    public async Task<AgentMailMailboxKey> CreateMailboxKeyAsync(string managementKey, string inboxId, string name, CancellationToken ct)
    {
        using var json = await PostAsync("inboxes/" + Uri.EscapeDataString(inboxId) + "/api-keys", managementKey,
            new { name, permissions = MailPermissions.ToDictionary(p => p, _ => true) }, ct).ConfigureAwait(false);
        var root = json.RootElement;
        if (Required(root, "inbox_id") != inboxId || !root.TryGetProperty("permissions", out var permissions)
            || MailPermissions.Any(p => !permissions.TryGetProperty(p, out var granted) || granted.ValueKind != JsonValueKind.True)
            || permissions.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.True && !MailPermissions.Contains(p.Name)))
            throw new AgentMailException("AgentMail did not return the requested mailbox-only permissions. Review the new key in AgentMail.");
        return new(Required(root, "api_key_id"), Required(root, "api_key"));
    }

    private async Task<JsonDocument> PostAsync(string path, string key, object body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsWhiteSpace))
            throw new AgentMailException("Enter a valid AgentMail management API key.", true);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Api, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = JsonContent.Create(body);
        try
        {
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var message = response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "AgentMail rejected the API key or permissions. Verify the organization and allow inbox and mailbox-key creation.",
                    HttpStatusCode.Conflict => "That AgentMail address is already in use. Choose another name or connect the existing mailbox.",
                    HttpStatusCode.TooManyRequests => "AgentMail's rate or plan limit was reached. Check your plan and retry later.",
                    _ => "AgentMail could not complete mailbox setup. Check your domain and account in the AgentMail console."
                };
                // Do not return provider response bodies, URLs, headers or exception text: they may contain credentials.
                throw new AgentMailException(message, (int)response.StatusCode is 400 or 401 or 403 or 404 or 409 or 422 or 429);
            }
            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length > 64 * 1024) throw new AgentMailException("AgentMail returned an unexpectedly large setup response.");
            return JsonDocument.Parse(bytes);
        }
        catch (HttpRequestException) { throw new AgentMailException("AgentMail could not be reached. The request outcome may be unknown."); }
        catch (JsonException) { throw new AgentMailException("AgentMail returned an invalid setup response."); }
    }

    private static string Required(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()! : throw new AgentMailException("AgentMail returned an incomplete setup response.");
}
