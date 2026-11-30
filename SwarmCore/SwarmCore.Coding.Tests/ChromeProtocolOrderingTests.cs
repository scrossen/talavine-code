using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SwarmCore.Coding.Computer;

namespace SwarmCore.Coding.Tests;

public sealed class ChromeProtocolOrderingTests
{
    [Fact]
    public async Task Selected_tab_proxy_delivers_frame_responses_before_later_context_notifications_in_wire_order()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var stop = new CancellationTokenSource();
        var backend = Task.Run(async () =>
        {
            var request = await listener.GetContextAsync();
            using var socket = (await request.AcceptWebSocketAsync(null)).WebSocket;
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var command = JsonDocument.Parse(await ReadAsync(socket, stop.Token));
                    var id = command.RootElement.GetProperty("id").GetInt64();
                    var method = command.RootElement.GetProperty("method").GetString();
                    if (method == "Target.attachToTarget")
                    {
                        await SendAsync(socket, new { method = "Target.attachedToTarget", @params = new
                        { sessionId = "owned-session", targetInfo = new { targetId = "owned-target", type = "page" }, waitingForDebugger = false } });
                        await SendAsync(socket, new { id, result = new { sessionId = "owned-session" } });
                    }
                    else if (method == "Runtime.fixtureFailure")
                        await SendAsync(socket, new { id, error = new { code = -32000, message = "fixture protocol failure" }, sessionId = "owned-session" });
                    else
                    {
                        await SendAsync(socket, new { id, result = new { } });
                        if (method == "Page.getFrameTree")
                            await SendAsync(socket, new { method = "Runtime.executionContextCreated", sessionId = "owned-session",
                                @params = new { context = new { id } } });
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException) { }
        });
        try
        {
            await using var connection = new ChromeDevToolsConnection();
            await connection.ConnectAsync($"ws://127.0.0.1:{port}/", stop.Token);
            await using var proxy = new ChromeTabConnection(connection, "owned-target");
            using var client = new ClientWebSocket();
            await client.ConnectAsync(new Uri(proxy.Endpoint), stop.Token);
            await SendAsync(client, new { id = 1, method = "Target.setAutoAttach", @params = new { autoAttach = true } });
            while (true)
            {
                using var next = JsonDocument.Parse(await ReadAsync(client, stop.Token).WaitAsync(TimeSpan.FromSeconds(3)));
                if (next.RootElement.TryGetProperty("id", out var id) && id.GetInt64() == 1) break;
            }
            for (var id = 2; id < 18; id++)
            {
                await SendAsync(client, new { id, method = "Page.getFrameTree", sessionId = "owned-session" });
                using var response = JsonDocument.Parse(await ReadAsync(client, stop.Token).WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.Equal(id, response.RootElement.GetProperty("id").GetInt64());
                using var notification = JsonDocument.Parse(await ReadAsync(client, stop.Token).WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.Equal("Runtime.executionContextCreated", notification.RootElement.GetProperty("method").GetString());
            }
            await SendAsync(client, new { id = 18, method = "Runtime.fixtureFailure", sessionId = "owned-session" });
            using var failed = JsonDocument.Parse(await ReadAsync(client, stop.Token).WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(18, failed.RootElement.GetProperty("id").GetInt64());
            Assert.Equal("owned-session", failed.RootElement.GetProperty("sessionId").GetString());
            Assert.Contains("fixture protocol failure", failed.RootElement.GetProperty("error").GetProperty("message").GetString());
            client.Abort();
        }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            await backend.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    private static Task SendAsync(WebSocket socket, object value) => socket.SendAsync(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<string> ReadAsync(WebSocket socket, CancellationToken ct)
    {
        using var stream = new MemoryStream();
        var bytes = new byte[4096];
        WebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(bytes, ct);
            if (part.MessageType == WebSocketMessageType.Close) throw new IOException("Owned socket closed.");
            stream.Write(bytes, 0, part.Count);
        } while (!part.EndOfMessage);
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
