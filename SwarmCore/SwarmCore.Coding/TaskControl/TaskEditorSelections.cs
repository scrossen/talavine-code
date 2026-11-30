using SwarmCore.Coding.Ide;

namespace SwarmCore.Coding.TaskControl;

/// <summary>One editor panel owns an expiring sequence of immutable selections. Send confirms only an exact snapshot.</summary>
public sealed class TaskEditorSelections(string checkout, TimeProvider? clock = null)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Client> _clients = [];
    public event Action<string>? TokenRetired;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private sealed record Client(DateTimeOffset Expires, int Sequence = 0, bool Pending = false, IdeDocumentContext? Document = null, string? Token = null, DateTimeOffset? SelectionExpires = null, ITimer? Expiry = null);
    public sealed record Opened(string ContextClientId, DateTimeOffset ExpiresAt);
    public sealed record Staged(string Token, string DocumentId, int DocumentVersion, string ContentSha256, DateTimeOffset ExpiresAt);

    public Opened Open()
    {
        lock (_gate)
        {
            foreach (var expired in _clients.Where(p => p.Value.Expires <= _clock.GetUtcNow()).Select(p => p.Key).ToArray()) _clients.Remove(expired);
            if (_clients.Count >= 32) throw new TaskControlConflictException("Too many open selections. Reopen the editor panel later.");
            var id = Guid.NewGuid().ToString("D");
            var expires = _clock.GetUtcNow().AddMinutes(15);
            _clients.Add(id, new(expires));
            return new(id, expires);
        }
    }

    private Client Get(string id) => _clients.TryGetValue(id, out var client) && client.Expires > _clock.GetUtcNow()
        ? client : throw new TaskControlConflictException("Reopen the expired editor selection.");
    private static TaskControlConflictException Stale() => new("The staged selection changed or expired. Include it again.");

    public void Begin(string id, int sequence)
    {
        string? retired;
        lock (_gate)
        {
            var client = Get(id);
            if (sequence <= client.Sequence) throw Stale();
            retired = client.Token;
            client.Expiry?.Dispose();
            _clients[id] = client with { Sequence = sequence, Pending = true, Token = null, Expiry = null,
                Document = client.Document is { } old ? old with { SelectionText = "" } : null };
        }
        if (retired is not null) TokenRetired?.Invoke(retired);
    }
    public Staged Stage(string id, int sequence, IdeDocumentContext document)
    {
        lock (_gate)
        {
            var client = Get(id);
            if (!client.Pending || client.Sequence != sequence || client.Document is { } old && old.DocumentId == document.DocumentId &&
                (old.RelativePath != document.RelativePath || old.DocumentVersion > document.DocumentVersion ||
                 old.DocumentVersion == document.DocumentVersion && old.ContentSha256 != document.ContentSha256)) throw Stale();
            var token = Guid.NewGuid().ToString("N");
            var expires = _clock.GetUtcNow().AddMinutes(5);
            if (expires > client.Expires) expires = client.Expires;
            var expiry = _clock.CreateTimer(_ => Expire(id, sequence, token), null,
                expires - _clock.GetUtcNow(), Timeout.InfiniteTimeSpan);
            _clients[id] = client with { Document = document, Token = token, Pending = false, SelectionExpires = expires, Expiry = expiry };
            return new(token, document.DocumentId, document.DocumentVersion, document.ContentSha256, expires);
        }
    }

    private void Expire(string id, int sequence, string token)
    {
        lock (_gate)
        {
            if (!_clients.TryGetValue(id, out var client) || client.Sequence != sequence || client.Token != token) return;
            client.Expiry?.Dispose();
            _clients[id] = client with { Token = null, Expiry = null, Document = client.Document! with { SelectionText = "" } };
        }
        TokenRetired?.Invoke(token);
    }

    public void Invalidate(string id, int sequence)
    {
        string? retired;
        lock (_gate)
        {
            var client = Get(id);
            if (sequence < client.Sequence) return;
            retired = client.Token;
            client.Expiry?.Dispose();
            _clients[id] = client with { Sequence = sequence, Pending = false, Token = null, Expiry = null,
                Document = client.Document is { } old ? old with { SelectionText = "" } : null };
        }
        if (retired is not null) TokenRetired?.Invoke(retired);
    }

    public IdeDocumentContext Confirm(TaskEditorContextRef selection, Action claim)
    {
        lock (_gate)
        {
            var document = Resolve(selection);
            claim();
            return document;
        }
    }

    public TimeSpan Remaining(TaskEditorContextRef selection)
    {
        lock (_gate)
        {
            Resolve(selection);
            return _clients.Values.Single(c => c.Token == selection.Token).SelectionExpires!.Value - _clock.GetUtcNow();
        }
    }

    public IdeDocumentContext Resolve(TaskEditorContextRef selection)
    {
        lock (_gate)
        {
            if (!Guid.TryParseExact(selection.Token, "N", out _) || !Guid.TryParseExact(selection.DocumentId, "D", out _)
                || selection.DocumentVersion <= 0 || selection.ContentSha256 is not { Length: 64 } || !selection.ContentSha256.All(char.IsAsciiHexDigit))
                throw Stale();
            var client = _clients.Values.FirstOrDefault(c => c.Token is not null && c.Token == selection.Token && c.SelectionExpires > _clock.GetUtcNow());
            if (client?.Document is not { } document || document.DocumentId != selection.DocumentId || document.DocumentVersion != selection.DocumentVersion
                || document.ContentSha256 != selection.ContentSha256 || !IdeCompanionServer.IsConfinedFile(document.RelativePath, checkout))
                throw Stale();
            return document;
        }
    }
}
