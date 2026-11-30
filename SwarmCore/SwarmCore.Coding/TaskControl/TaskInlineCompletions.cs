using System.Text.Json.Serialization;
using SwarmCore.Abstractions.Security;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Projects;
using SwarmCore.Coding.RepositorySearch;
using SwarmCore.Coding.Secrets;

namespace SwarmCore.Coding.TaskControl;

public sealed record InlinePosition([property: JsonRequired] int Line, [property: JsonRequired] int Character);
public sealed record InlineDocument(Guid DocumentId, string RelativePath, string LanguageId, int Version,
    string ContentSha256, InlinePosition Position, string Prefix, string Suffix);
public sealed record InlineRoute(string Lane, string Provider, string Model);
public sealed record InlineRequest(int Version, string Operation, TaskControlBinding Binding, Guid ClientId, int Sequence, Guid RequestId, int DeadlineMs, InlineDocument Document, InlineRoute? Route);
public sealed record InlineOutcome(string State, string? InsertText = null, InlineRoute? Route = null, bool UsedFallback = false, string? Reason = null)
{
    public InlineRoute? Starting { get; init; }
    public string? ReportedModel { get; init; }
    public string? CostBasis { get; init; }
}
public sealed record InlineLease(Guid ClientId, DateTimeOffset ExpiresAt);
public interface ILocalInlineCompletion
{
    TaskInlineCompletions Completions { get; }
    Task<InlineOutcome> GenerateAsync(InlineRequest request, CancellationToken ct);
}
public sealed class InlineLeaseExpiredException() : InvalidOperationException("The completion lease expired. Open a new lease.");

/// <summary>Editor cancellation watermarks belong to one authenticated owner generation. No source or result is retained.</summary>
public sealed class TaskInlineCompletions(TimeProvider? clock = null)
{
    private sealed class Client(DateTimeOffset expiry) { public DateTimeOffset ExpiresAt => expiry; public int Sequence; }
    private sealed record Active(Guid ClientId, int Sequence, CancellationTokenSource Stop, TaskCompletionSource Ended)
    {
        public bool Invalidated;
        public void Invalidate()
        {
            Invalidated = true;
            _ = Stop.CancelAsync();
        }
    }
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Client> _clients = [];
    private Active? _active;
    private bool _closed;

    public InlineLease Open()
    {
        lock (_gate)
        {
            if (_closed) throw new InlineLeaseExpiredException();
            var now = _clock.GetUtcNow();
            foreach (var id in _clients.Where(p => p.Value.ExpiresAt <= now).Select(p => p.Key).ToArray()) _clients.Remove(id);
            if (_clients.Count >= 32) throw new TaskControlConflictException("Too many editor completion leases.");
            var lease = new InlineLease(Guid.NewGuid(), now.AddMinutes(15));
            _clients.Add(lease.ClientId, new(lease.ExpiresAt));
            return lease;
        }
    }

    private Client Current(Guid id) => !_closed && _clients.TryGetValue(id, out var client) && client.ExpiresAt > _clock.GetUtcNow()
        ? client : throw new InlineLeaseExpiredException();

    public void Cancel(Guid clientId, int through)
    {
        lock (_gate)
        {
            var client = Current(clientId);
            client.Sequence = Math.Max(through, client.Sequence);
            if (_active is { } active && active.ClientId == clientId && active.Sequence <= through) active.Invalidate();
        }
    }

    public Task CloseAsync()
    {
        lock (_gate)
        {
            _closed = true;
            _clients.Clear();
            if (_active is not { } active) return Task.CompletedTask;
            active.Invalidate();
            return active.Ended.Task;
        }
    }

    public async Task<InlineOutcome> RunAsync(InlineRequest request, Func<CancellationToken, Task<InlineOutcome>> generate, CancellationToken ct)
    {
        Active work;
        lock (_gate)
        {
            var client = Current(request.ClientId);
            if (request.Sequence <= client.Sequence) return new("stale");
            client.Sequence = request.Sequence;
            if (_active is { } previous)
            {
                if (previous.ClientId == request.ClientId) previous.Invalidate();
                return new("held", Reason: "Another completion is still finishing.");
            }
            var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var untilExpiry = client.ExpiresAt - _clock.GetUtcNow();
            stop.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(untilExpiry.TotalMilliseconds, 0, request.DeadlineMs)));
            work = _active = new(request.ClientId, request.Sequence, stop, new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        var token = work.Stop.Token;
        // The editor can leave promptly even if an already-posted transport is still settling.
        // Only that transport's completion releases owner admission and the physical charge.
        var running = Task.Run(ExecuteAsync, CancellationToken.None);
        try { return await running.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { lock (_gate) return Stopped(); }

        async Task<InlineOutcome> ExecuteAsync()
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var result = await generate(token).ConfigureAwait(false);
                lock (_gate)
                    return token.IsCancellationRequested ? Stopped() :
                        !_closed && Current(request.ClientId).Sequence == request.Sequence ? result : new("stale");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { lock (_gate) return Stopped(); }
            catch (Exception ex) when (ex is TaskControlConflictException or InlineLeaseExpiredException or ObjectDisposedException) { return new("stale"); }
            catch (Exception) { return new("held", Reason: "The completion owner could not verify or finish this request."); }
            finally
            {
                lock (_gate) _active = null;
                work.Stop.Dispose();
                work.Ended.TrySetResult();
            }
        }
        InlineOutcome Stopped() => work.Invalidated || ct.IsCancellationRequested ? new("cancelled") :
            new("held", Reason: "The completion timed out. Choose a longer completion timeout or another model.");
    }

    public static bool Valid(InlineRequest r) => r is { RequestId: var id, ClientId: var client, Sequence: > 0,
        DeadlineMs: > 0 and <= 15000, Document: { DocumentId: var doc, Version: > 0, RelativePath.Length: > 0 and <= 512,
            ContentSha256.Length: 64, LanguageId.Length: > 0 and <= 64, Position: { Line: >= 0 and < 10000000, Character: >= 0 and < 10000000 },
            Prefix.Length: <= 4096, Suffix.Length: <= 2048 } d }
        && id != Guid.Empty && client != Guid.Empty && doc != Guid.Empty && d.ContentSha256.All(char.IsAsciiHexDigit)
        && d.LanguageId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '+' or '.' or '#')
        && !d.Prefix.Contains('\0') && !d.Suffix.Contains('\0')
        && (r.Route is null || r.Route is { Lane.Length: > 0 and <= 160, Provider.Length: > 0 and <= 160, Model.Length: > 0 and <= 256 });

    public static async Task<bool> MayUseAsync(string root, InlineDocument d, CancellationToken ct)
    {
        if (RepositoryFileEvidence.PathExclusion(d.RelativePath) is not null
            || CodingAppFiles.Sensitive(d.RelativePath) || !IdeCompanionServer.IsConfinedFile(d.RelativePath, root)
            || RepositoryFileEvidence.AncestorExclusion(root, d.RelativePath) is not null
            || new FileInfo(Path.Combine(root, d.RelativePath)).Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        foreach (var text in new[] { d.Prefix, d.Suffix, d.Prefix + d.Suffix })
            if (SecretMessageScrubber.Redact(text, SecretScrubOptions.SwarmCodeIntake).Changed ||
                CredentialPatterns.ContainsSourceCredentialLiteral(text)) return false;
        return await RepositoryGitInventory.MayUseEditorFileAsync(root, d.RelativePath, ct).ConfigureAwait(false);
    }
}
