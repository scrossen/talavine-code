using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using SwarmCore.Abstractions.Scheduling;
using SwarmCore.Agent.AppControl;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Ide;

public sealed record IdeCompanionTask(string Id, string Title, string WorkingRoot, string BindingId, string State, bool IsLive);

/// <summary>Passive views of the host's own tasks. Resolving a view must not open a runner or start a turn.</summary>
public interface IIdeCompanionTasks
{
    Task<IReadOnlyList<IdeCompanionTask>> ListAsync(string workspace, CancellationToken ct);
    Task<IdeCompanionTask?> FindAsync(string workspace, string taskId, CancellationToken ct);
}

public sealed record IdeDocumentContext(string RelativePath, string LanguageId, string DocumentId, int DocumentVersion,
    string ContentSha256, bool IsDirty, int StartLine, int StartColumn, int EndLine, int EndColumn, string SelectionText);

/// <summary>Authenticated, passive local task attachment and an expiring buffer selection.</summary>
public sealed class IdeCompanionServer(
    string profileId, IIdeCompanionTasks tasks, ILogger logger, string? discoveryDirectory = null, TimeProvider? timeProvider = null,
    IIdeTaskCreation? creation = null)
    : IAsyncDisposable
{
    public const string DiscoveryName = "swarmcode-companion";
    public const string Route = "/ide/companion";
    public const int ProtocolVersion = 2;
    public const int MaxResponseBytes = 256 * 1024;
    public const int TaskLimit = 25;
    private const int AttachmentLimit = 32;
    private const int MaxSelectionChars = 16_000;
    private static readonly TimeSpan AttachmentLifetime = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions CreationJson = new(JsonSerializerDefaults.Web)
    { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };

    private readonly LoopbackDiscoveryDirectory _discovery = new(discoveryDirectory ?? IdeBridgeServer.DefaultDirectory);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly string _hostInstance = Guid.NewGuid().ToString("N");
    private readonly object _gate = new();
    private readonly Dictionary<string, Attachment> _attachments = new(StringComparer.Ordinal);
    private LoopbackJsonEndpoint? _endpoint;
    private IDisposable? _publicationLease;
    private ITimer? _expirationTimer;
    private bool _disposed;

    public async Task<bool> StartAsync()
    {
        if (_endpoint is not null) return true;
        System.IO.Directory.CreateDirectory(_discovery.Directory);
        // The one fixed lock file belongs to the discovery directory and serializes publishers.
        _publicationLease = ExclusiveFileLease.TryAcquire(_discovery.PathFor(DiscoveryName) + ".lock");
        if (_publicationLease is null) return false;
        var token = LoopbackMcpServer.NewToken();
        var endpoint = new LoopbackJsonEndpoint(Route, token, HandleAsync, logger, MaxResponseBytes);
        try
        {
            endpoint.Start();
            if (!_discovery.Publish(new(DiscoveryName, "Talavine Code", endpoint.Url, token, Environment.ProcessId,
                profileId, ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), _time.GetUtcNow())))
            {
                await endpoint.DisposeAsync().ConfigureAwait(false);
                _publicationLease.Dispose();
                _publicationLease = null;
                return false;
            }
            _endpoint = endpoint;
            _expirationTimer = _time.CreateTimer(_ => { lock (_gate) Expire(); }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
            return true;
        }
        catch
        {
            await endpoint.DisposeAsync().ConfigureAwait(false);
            if (_endpoint == endpoint) _discovery.Withdraw(DiscoveryName, Environment.ProcessId);
            _endpoint = null;
            _publicationLease.Dispose();
            _publicationLease = null;
            throw;
        }
    }

    private async Task<LoopbackJsonResult> HandleAsync(JsonObject body, CancellationToken ct)
    {
        if (Read<int>(body, "version") != ProtocolVersion)
            return LoopbackJsonResult.Fail(426, "The editor and Talavine Code use different companion protocol versions.");
        var operation = Text(body, "operation");
        if (operation == "hello")
            return Ok(new { version = ProtocolVersion, hostInstance = _hostInstance, profileId,
                capabilities = new[] { "task.list", "task.attach", "task.snapshot", "context.stage", "context.confirm", "context.invalidate" }
                    .Concat(creation is null ? [] : new[] { "task.create.preview", "task.create" }) });
        if (Text(body, "hostInstance") != _hostInstance || Text(body, "profileId") != profileId)
            return LoopbackJsonResult.Fail(409, "Talavine Code changed hosts or profiles. Attach again.");
        if (creation is not null && operation is ("task.create.preview" or "task.create"))
        {
            if (Text(body, "workspace") is not { Length: > 0 and <= IdeSelection.MaxPathChars } folder)
                return LoopbackJsonResult.Fail(422, "Select a local workspace folder.");
            try
            {
                if (operation == "task.create.preview")
                    return Ok(new { preview = await creation.PreviewAsync(folder, ct).ConfigureAwait(false) });
                TaskCreationSelection? selection;
                try { selection = body["selection"]?.Deserialize<TaskCreationSelection>(CreationJson); }
                catch (JsonException) { return LoopbackJsonResult.Fail(422, "The task workspace selection is invalid."); }
                if (!Guid.TryParseExact(Text(body, "operationId"), "D", out var operationId) || operationId == Guid.Empty
                    || selection is not { Valid: true })
                    return LoopbackJsonResult.Fail(422, "Select a checked task workspace and provide its operation ID.");
                return Ok(new { task = await creation.CreateAsync(folder, operationId, selection, ct).ConfigureAwait(false) });
            }
            catch (TaskCreationException ex)
            {
                var failure = LoopbackJsonResult.Fail(409, ex.Message);
                failure.Body["code"] = ex.Code;
                return failure;
            }
            catch (JsonException) { return LoopbackJsonResult.Fail(409, "The saved task state could not be read. Retry the original request after restoring it."); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
            { return LoopbackJsonResult.Fail(409, ex.Message); }
        }
        if (operation is "task.list" or "task.attach")
        {
            if (Text(body, "workspace") is not { Length: > 0 and <= IdeSelection.MaxPathChars } workspace)
                return LoopbackJsonResult.Fail(422, "Select a local workspace folder.");
            if (operation == "task.list")
                return Ok(new { tasks = await tasks.ListAsync(workspace, ct).ConfigureAwait(false) });
            if (Text(body, "taskId") is not { Length: > 0 and <= 128 } taskId)
                return LoopbackJsonResult.Fail(422, "Select an existing task.");
            var task = await tasks.FindAsync(workspace, taskId, ct).ConfigureAwait(false);
            if (task is null || Text(body, "bindingId") != task.BindingId) return Unavailable();
            lock (_gate)
            {
                Expire();
                if (_disposed) return Unavailable();
                if (Text(body, "previousAttachmentId") is { Length: 48 } previous)
                    _attachments.Remove(previous);
                if (_attachments.Count >= AttachmentLimit)
                    return LoopbackJsonResult.Fail(429, "Too many editor attachments. Try again after an attachment expires.");
                var attachmentId = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
                var expiresAt = _time.GetUtcNow() + AttachmentLifetime;
                _attachments.Add(attachmentId, new(workspace, task.Id, task.WorkingRoot, task.BindingId, expiresAt));
                return Ok(new { attachmentId, expiresAt, task });
            }
        }
        if (operation is not ("task.snapshot" or "context.stage" or "context.confirm" or "context.invalidate"))
            return LoopbackJsonResult.Fail(404, "This editor operation is unavailable.");
        if (Text(body, "attachmentId") is not { Length: 48 } id)
            return Unavailable();
        var sequence = Read<int>(body, "stageSequence").GetValueOrDefault();
        if (operation != "task.snapshot" && sequence <= 0)
            return LoopbackJsonResult.Fail(422, "A positive selection generation is required.");
        Attachment attached;
        lock (_gate)
        {
            Expire();
            if (!_attachments.TryGetValue(id, out var found)) return Unavailable();
            attached = found;
            if (operation == "context.invalidate")
            {
                // A cancellation may arrive before the stage or while its task lookup is running.
                // A late cancellation can clear only the selection it owns.
                if (sequence >= attached.StageSequence)
                    attached = attached with { StageSequence = sequence, StagePending = false, Prepared = null };
                if (sequence == attached.ContextSequence)
                    attached = attached with { Context = null, ContextSequence = 0 };
                _attachments[id] = attached;
                return LoopbackJsonResult.Ok();
            }
            if (operation == "context.stage")
            {
                if (sequence <= attached.StageSequence) return StaleSelection();
                attached = attached with { StageSequence = sequence, StagePending = true, Prepared = null };
                _attachments[id] = attached;
            }
            if (operation == "context.confirm" && (sequence != attached.StageSequence || attached.Prepared is null))
                return StaleSelection();
        }

        var current = await tasks.FindAsync(attached.Workspace, attached.TaskId, ct).ConfigureAwait(false);
        if (current is null || current.BindingId != attached.BindingId
            || !string.Equals(current.WorkingRoot, attached.WorkingRoot, StringComparison.Ordinal))
            return Unavailable();

        IdeDocumentContext? staged = null;
        if (operation == "context.stage" && !TryReadContext(body["document"] as JsonObject, current.WorkingRoot, out staged))
            return LoopbackJsonResult.Fail(422, "Select a short range in an existing file inside this task's checkout.");
        lock (_gate)
        {
            Expire();
            if (_disposed || !_attachments.TryGetValue(id, out var latest)) return Unavailable();
            if (staged is not null)
            {
                if (sequence != latest.StageSequence || !latest.StagePending
                    || latest.Context is { } earlier && earlier.DocumentId == staged.DocumentId
                    && (earlier.RelativePath != staged.RelativePath || staged.DocumentVersion < earlier.DocumentVersion
                        || (staged.DocumentVersion == earlier.DocumentVersion && staged.ContentSha256 != earlier.ContentSha256)))
                    return StaleSelection();
                _attachments[id] = latest with { Prepared = staged };
                return Ok(new { stageSequence = sequence });
            }
            if (operation == "context.confirm")
            {
                if (sequence != latest.StageSequence || latest.Prepared is not { } prepared) return StaleSelection();
                if (!IsConfinedFile(prepared.RelativePath, current.WorkingRoot))
                {
                    _attachments[id] = latest with { Prepared = null, StagePending = false };
                    return LoopbackJsonResult.Fail(409, "The staged file is unavailable in this task's checkout.");
                }
                // Stage merely prepares. A disconnected or timed-out client cannot publish without confirming.
                latest = latest with { Context = prepared, ContextSequence = sequence, Prepared = null, StagePending = false };
                _attachments[id] = latest;
            }
            var context = latest.Context;
            var showText = operation == "task.snapshot" && Read<bool>(body, "includeSelection") == true;
            if (!showText && context is not null) context = context with { SelectionText = "" };
            return Ok(new { task = current, latest.ExpiresAt, latest.ContextSequence, context });
        }
    }

    internal static bool TryReadContext(JsonObject? body, string root, out IdeDocumentContext? context)
    {
        context = null;
        if (body is null || Text(body, "relativePath") is not { Length: > 0 and <= IdeSelection.MaxPathChars } path
            || Text(body, "documentId") is not { } documentId || !Guid.TryParseExact(documentId, "D", out _)
            || Read<int>(body, "documentVersion") is not > 0
            || Text(body, "contentSha256") is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit)
            || Read<bool>(body, "isDirty") is not { } dirty
            || Text(body, "languageId") is not { Length: > 0 and <= 64 } language
            || !language.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '+' or '.' or '#')
            || Text(body, "selectionText") is not { Length: > 0 and <= MaxSelectionChars } text
            || Read<int>(body, "startLine") is not (>= 1 and <= 10_000_000)
            || Read<int>(body, "endLine") is not (>= 1 and <= 10_000_000)
            || Read<int>(body, "startColumn") is not (>= 1 and <= 10_000_000)
            || Read<int>(body, "endColumn") is not (>= 1 and <= 10_000_000))
            return false;
        var startLine = Read<int>(body, "startLine")!.Value;
        var endLine = Read<int>(body, "endLine")!.Value;
        var startColumn = Read<int>(body, "startColumn")!.Value;
        var endColumn = Read<int>(body, "endColumn")!.Value;
        if (endLine < startLine || (endLine == startLine && endColumn <= startColumn) || !IsConfinedFile(path, root))
            return false;
        context = new(path, language, documentId, Read<int>(body, "documentVersion")!.Value, hash.ToLowerInvariant(),
            dirty, startLine, startColumn, endLine, endColumn, text);
        return true;
    }

    internal static bool IsConfinedFile(string path, string root)
    {
        var parts = path.Split('/');
        if (parts.Any(segment => segment is "" or "." or ".." || segment.Contains('\\') || segment.Contains(':') || segment.Any(char.IsControl)))
            return false;
        try
        {
            var file = Path.Combine(root, Path.Combine(parts));
            if (!File.Exists(file)) return false;
            var resolved = SandboxPathResolver.ResolvePhysicalPath(file);
            var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
            return resolved.StartsWith(prefix, StringComparison.Ordinal)
                && !SandboxPathResolver.IsGitMetadata(resolved, root);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    private void Expire()
    {
        var now = _time.GetUtcNow();
        foreach (var id in _attachments.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
            _attachments.Remove(id);
    }

    private static T? Read<T>(JsonObject body, string key) where T : struct
        => body[key] is JsonValue value && value.TryGetValue<T>(out var result) ? result : null;

    private static string? Text(JsonObject body, string key)
        => body[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static LoopbackJsonResult Ok<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > MaxResponseBytes)
            return LoopbackJsonResult.Fail(413, "The editor result was too large.");
        var body = JsonNode.Parse(bytes)!.AsObject();
        body["ok"] = true;
        return LoopbackJsonResult.Ok(body);
    }

    private static LoopbackJsonResult Unavailable()
        => LoopbackJsonResult.Fail(409, "The attachment or task checkout is unavailable. Attach again.");

    private static LoopbackJsonResult StaleSelection()
        => LoopbackJsonResult.Fail(409, "The staged document changed. Select the context again.");

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            _attachments.Clear();
        }
        _expirationTimer?.Dispose();
        if (_endpoint is not null)
        {
            _discovery.Withdraw(DiscoveryName, Environment.ProcessId);
            await _endpoint.DisposeAsync().ConfigureAwait(false);
        }
        _publicationLease?.Dispose();
        _publicationLease = null;
        _endpoint = null;
    }

    private sealed record Attachment(string Workspace, string TaskId, string WorkingRoot, string BindingId, DateTimeOffset ExpiresAt,
        int StageSequence = 0, bool StagePending = false, IdeDocumentContext? Prepared = null,
        int ContextSequence = 0, IdeDocumentContext? Context = null);
}
