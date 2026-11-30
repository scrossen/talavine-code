using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;

namespace SwarmCore.Coding.Computer;

// Optional internal test evidence: protocol identities and lifecycle flags only, never URLs,
// scripts, request parameters, page content or error messages.
internal sealed record ChromeProtocolTrace(long Id, string Method, string Stage, string? SessionId,
    DateTimeOffset At, string? TargetId = null, string? AttachedSession = null,
    bool? WaitForDebuggerOnStart = null, bool? WaitingForDebugger = null,
    long? ContextId = null, string? ExceptionType = null)
{
    public string ConnectionId { get; init; } = "";
    public long WireSequence { get; init; }
}

/// <summary>A browser-level connection. Listing targets never initializes or wakes their renderers.</summary>
internal sealed class ChromeDevToolsConnection : IDisposable, IAsyncDisposable
{
    internal Action<string>? CommandSent { get; init; }
    internal Action<ChromeProtocolTrace>? ProtocolTrace { get; init; }
    internal static readonly JsonSerializerOptions JsonOptions = new()
        { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private readonly ClientWebSocket socket = new();
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private sealed record PendingRequest(string Method, TaskCompletionSource<JsonElement> Completion,
        Action<JsonElement, IOException?>? Response);
    private readonly ConcurrentDictionary<long, PendingRequest> pending = new();
    private readonly string traceId = Guid.NewGuid().ToString("N");
    private long nextId;
    private int disposed;
    private Task receive = Task.CompletedTask;
    public bool Connected => socket.State == WebSocketState.Open && !lifetime.IsCancellationRequested;
    internal string EndpointIdentity { get; private set; } = "";
    public event Action<JsonElement>? Notification;

    public async Task ConnectAsync(string endpoint, CancellationToken ct)
    {
        ChromeComputerSession.ValidateEndpoint(endpoint);
        var uri = new Uri(endpoint);
        if (uri.Scheme is "http" or "https")
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            using var response = await http.GetAsync(endpoint.TrimEnd('/') + "/json/version", ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var version = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            endpoint = version.RootElement.GetProperty("webSocketDebuggerUrl").GetString()!;
            ChromeComputerSession.ValidateEndpoint(endpoint);
            uri = new(endpoint);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        EndpointIdentity = uri.AbsoluteUri;
        deadline.CancelAfter(TimeSpan.FromSeconds(60)); // Includes Chrome's explicit consent prompt.
        await socket.ConnectAsync(uri, deadline.Token).ConfigureAwait(false);
        receive = ReceiveAsync();
        await SendAsync("Browser.getVersion", null, null, deadline.Token).ConfigureAwait(false);
    }

    public async Task<JsonElement> SendAsync(string method, object? parameters, string? sessionId, CancellationToken ct,
        Action<JsonElement, IOException?>? response = null)
    {
        var id = Interlocked.Increment(ref nextId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = new(method, completion, response);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        JsonElement? targetParameters = method.StartsWith("Target.", StringComparison.Ordinal)
            ? JsonSerializer.SerializeToElement(parameters ?? new { }) : null;
        string? target = targetParameters is { } tp && tp.TryGetProperty("targetId", out var targetValue) ? targetValue.GetString() : null;
        bool? wait = targetParameters is { } wp && wp.TryGetProperty("waitForDebuggerOnStart", out var waitValue) ? waitValue.GetBoolean() : null;
        try
        {
            var message = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters ?? new { }, sessionId }, JsonOptions);
            await sendGate.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                await socket.SendAsync(message, WebSocketMessageType.Text, true, deadline.Token).ConfigureAwait(false);
                try { CommandSent?.Invoke(method); } catch { }
                Trace(new(id, method, "sent", sessionId, DateTimeOffset.UtcNow, target, WaitForDebuggerOnStart: wait));
            }
            finally { sendGate.Release(); }
            var result = await completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            Trace(new(id, method, "completed", sessionId, DateTimeOffset.UtcNow, target,
                result.TryGetProperty("sessionId", out var attached) ? attached.GetString() : null));
            return result;
        }
        catch (Exception ex)
        { Trace(new(id, method, "failed", sessionId, DateTimeOffset.UtcNow, target, ExceptionType: ex.GetType().Name)); throw; }
        finally { pending.TryRemove(id, out _); }
    }

    private async Task ReceiveAsync()
    {
        Exception failure = new IOException("Chrome disconnected. Connect again before continuing.");
        try
        {
            var buffer = new byte[64 * 1024];
            long sequence = 0;
            while (!lifetime.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(buffer, lifetime.Token).ConfigureAwait(false);
                    if (part.MessageType == WebSocketMessageType.Close) return;
                    if (message.Length + part.Count > 64 * 1024 * 1024) throw new IOException("Chrome response exceeded the connection limit.");
                    message.Write(buffer, 0, part.Count);
                } while (!part.EndOfMessage);
                using var json = JsonDocument.Parse(message.ToArray());
                var data = json.RootElement;
                sequence++;
                if (data.TryGetProperty("id", out var id) && pending.TryRemove(id.GetInt64(), out var request))
                {
                    Trace(new(id.GetInt64(), request.Method, "received", data.TryGetProperty("sessionId", out var responseSession) ? responseSession.GetString() : null,
                        DateTimeOffset.UtcNow) { WireSequence = sequence });
                    IOException? protocolError = null;
                    JsonElement result = default;
                    if (data.TryGetProperty("error", out var error))
                        protocolError = new IOException("Chrome protocol error: " + error.GetProperty("message").GetString());
                    else result = data.GetProperty("result").Clone();
                    // The selected-tab proxy must enqueue the response in wire order before
                    // later notifications. Async continuations otherwise lose context/lifecycle
                    // events while Playwright is still waiting to install its frame listeners.
                    try { request.Response?.Invoke(result, protocolError); } catch { }
                    if (protocolError is not null) request.Completion.TrySetException(protocolError);
                    else request.Completion.TrySetResult(result);
                }
                else if (data.TryGetProperty("method", out var methodValue))
                {
                    var method = methodValue.GetString()!;
                    if (method is "Target.attachedToTarget" or "Target.detachedFromTarget" or "Runtime.executionContextCreated" or "Runtime.executionContextDestroyed")
                    {
                        var p = data.GetProperty("params");
                        Trace(new(0, method, "notification", data.TryGetProperty("sessionId", out var parent) ? parent.GetString() : null,
                            DateTimeOffset.UtcNow,
                            p.TryGetProperty("targetInfo", out var info) ? info.GetProperty("targetId").GetString() : null,
                            p.TryGetProperty("sessionId", out var attached) ? attached.GetString() : null,
                            WaitingForDebugger: p.TryGetProperty("waitingForDebugger", out var waiting) ? waiting.GetBoolean() : null,
                            ContextId: p.TryGetProperty("context", out var context) ? context.GetProperty("id").GetInt64() : null)
                            { WireSequence = sequence });
                    }
                    Notification?.Invoke(data.Clone());
                }
            }
        }
        catch (Exception ex) { failure = ex; }
        finally
        {
            lifetime.Cancel();
            foreach (var entry in pending.Values) entry.Completion.TrySetException(failure);
        }
    }

    private void Trace(ChromeProtocolTrace evidence)
    { try { ProtocolTrace?.Invoke(evidence with { ConnectionId = traceId }); } catch { } }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        socket.Abort();
        socket.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await receive.ConfigureAwait(false);
    }
}
