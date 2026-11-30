using System.Text.Json;

namespace SwarmCore.Coding.Computer;

public sealed partial class ChromeComputerSession
{
    private ChromeDevToolsConnection? _previewGuard;
    // Chrome pauses document requests and redirect responses here. Page.RouteAsync sees only the
    // first URL of a redirect chain. Ordinary script/image/API requests keep their normal browser policy.
    private async Task GuardPreviewNavigationAsync(ChromeDevToolsConnection transport, string target, string origin, CancellationToken ct)
    {
        var attached = await transport.SendAsync("Target.attachToTarget", new { targetId = target, flatten = true }, null, ct).ConfigureAwait(false);
        var session = attached.GetProperty("sessionId").GetString()!;
        var tree = await transport.SendAsync("Page.getFrameTree", null, session, ct).ConfigureAwait(false);
        var mainFrame = tree.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
        transport.Notification += OnNotification;
        await transport.SendAsync("Fetch.enable", new { patterns = new[] {
            new { resourceType = "Document", requestStage = "Request" },
            new { resourceType = "Document", requestStage = "Response" }
        } }, session, ct).ConfigureAwait(false);

        void OnNotification(JsonElement message)
        {
            var method = message.GetProperty("method").GetString();
            if (method == "Target.detachedFromTarget" && message.GetProperty("params").GetProperty("sessionId").GetString() == session)
            {
                Interlocked.Exchange(ref _previewDeparted, 1);
                transport.Dispose();
            }
            else if (method == "Fetch.requestPaused"
                && message.TryGetProperty("sessionId", out var source) && source.GetString() == session)
                _ = ResolveAsync(message.GetProperty("params"));
        }

        async Task ResolveAsync(JsonElement paused)
        {
            try
            {
                var requestId = paused.GetProperty("requestId").GetString();
                var blocked = false;
                if (paused.GetProperty("frameId").GetString() == mainFrame)
                {
                    var url = paused.GetProperty("request").GetProperty("url").GetString()!;
                    blocked = !SameOrigin(url, origin);
                    if (!blocked && paused.TryGetProperty("responseStatusCode", out var status)
                        && status.GetInt32() is 301 or 302 or 303 or 307 or 308
                        && paused.TryGetProperty("responseHeaders", out var headers))
                    {
                        foreach (var header in headers.EnumerateArray())
                        {
                            if (!string.Equals(header.GetProperty("name").GetString(), "Location", StringComparison.OrdinalIgnoreCase)) continue;
                            if (!Uri.TryCreate(new Uri(url), header.GetProperty("value").GetString(), out var destination)
                                || !SameOrigin(destination.AbsoluteUri, origin)) blocked = true;
                        }
                    }
                }
                if (blocked)
                {
                    Interlocked.Exchange(ref _previewDeparted, 1);
                    await transport.SendAsync("Fetch.failRequest", new { requestId, errorReason = "BlockedByClient" }, session, CancellationToken.None).ConfigureAwait(false);
                }
                else await transport.SendAsync("Fetch.continueRequest", new { requestId }, session, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                Interlocked.Exchange(ref _previewDeparted, 1);
                transport.Dispose(); // This dedicated context is revoked if its navigation guard is lost.
            }
        }
    }
}
