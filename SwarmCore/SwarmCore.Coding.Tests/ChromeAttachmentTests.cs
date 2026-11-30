using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using SwarmCore.Coding.Computer;

namespace SwarmCore.Coding.Tests;

public sealed class ChromeAttachmentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tab_removed_after_metadata_check_reports_closed_tab(bool rejectAttachment)
    {
        await using var fixture = new AttachmentFixture(rejectAttachment, targetRemains: false);
        await using var browser = fixture.CreateSession();
        Assert.Equal("selected", Assert.Single(await browser.ListAsync(fixture.Token)).Id);

        var error = await Assert.ThrowsAsync<ArgumentException>(() => browser.ObserveAsync("selected", fixture.Token));

        Assert.True(fixture.AttachmentAttempted); // The metadata pre-check must not be the path under test.
        Assert.Equal("Tab is closed or unknown; call browser.tabs first.", error.Message);
    }

    [Fact]
    public async Task Attachment_failure_for_a_tab_that_still_exists_preserves_the_protocol_error()
    {
        await using var fixture = new AttachmentFixture(rejectAttachment: true, targetRemains: true);
        await using var browser = fixture.CreateSession();

        var error = await Assert.ThrowsAsync<IOException>(() => browser.ObserveAsync("selected", fixture.Token));

        Assert.True(fixture.AttachmentAttempted);
        Assert.Contains("operation was not retried", error.Message);
        Assert.DoesNotContain("Fixture attachment rejected", error.Message);
        Assert.Contains("Fixture attachment rejected", Assert.IsType<PlaywrightException>(error.InnerException).Message);
    }

    /// <summary>Runs the real selected-tab adapter and Playwright handshake against loopback CDP.
    /// The target disappears only after attachment starts, so no timing or installed Chrome is needed.</summary>
    private sealed class AttachmentFixture : IAsyncDisposable
    {
        private readonly HttpListener listener = new();
        private readonly CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        private readonly Task server;
        private readonly bool rejectAttachment;
        private readonly bool targetRemains;
        private readonly string endpoint;
        public bool AttachmentAttempted { get; private set; }
        public CancellationToken Token => deadline.Token;

        public AttachmentFixture(bool rejectAttachment, bool targetRemains)
        {
            this.rejectAttachment = rejectAttachment;
            this.targetRemains = targetRemains;
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            endpoint = $"ws://127.0.0.1:{port}/browser";
            server = RunAsync();
        }

        public ChromeComputerSession CreateSession() => new(Options.Create(new CodingComputerOptions
            { ChromeCdpEndpoint = endpoint }));

        private async Task RunAsync()
        {
            try
            {
                var request = await listener.GetContextAsync().WaitAsync(Token);
                using var socket = (await request.AcceptWebSocketAsync(null)).WebSocket;
                var buffer = new byte[4096];
                while (!Token.IsCancellationRequested)
                {
                    using var payload = new MemoryStream();
                    WebSocketReceiveResult part;
                    do
                    {
                        part = await socket.ReceiveAsync(buffer, Token);
                        if (part.MessageType == WebSocketMessageType.Close) return;
                        payload.Write(buffer, 0, part.Count);
                    } while (!part.EndOfMessage);
                    using var message = JsonDocument.Parse(payload.ToArray());
                    var root = message.RootElement;
                    var id = root.GetProperty("id").GetInt64();
                    var method = root.GetProperty("method").GetString();
                    object response;
                    if (method == "Target.attachToTarget")
                    {
                        AttachmentAttempted = true;
                        response = rejectAttachment
                            ? new { id, error = new { code = -32000, message = "Fixture attachment rejected" } }
                            : (object)new { id, result = new { sessionId = "departed-session" } };
                        // A successful attach can race renderer teardown and emit no attached-target event.
                        // Playwright then connects with zero pages, reproducing the original Single() failure.
                    }
                    else
                    {
                        object result = method switch
                        {
                            "Browser.getVersion" => new { product = "Chrome/154", userAgent = "HeadlessChrome/154" },
                            "Target.getTargets" => new { targetInfos = (!AttachmentAttempted || targetRemains)
                                ? new[] { new { targetId = "selected", type = "page", title = "Fixture", url = "https://example.test/" } }
                                : [] },
                            _ => new { },
                        };
                        response = new { id, result };
                    }
                    await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(response), WebSocketMessageType.Text, true, Token);
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
            catch (Exception ex) when (deadline.IsCancellationRequested && ex is HttpListenerException or ObjectDisposedException) { }
        }

        public async ValueTask DisposeAsync()
        {
            deadline.Cancel();
            listener.Close();
            await server;
            deadline.Dispose();
        }
    }
}
