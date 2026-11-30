using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.Hosting.Apps;
using SwarmCode.Hosting.Mcp;
using SwarmCore.Agent.AppControl;
using SwarmCore.Mcp.Core;
using SwarmCore.Secrets;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace SwarmCode.Hosting.Tests;

public sealed class ConnectedAppsSessionTests : TempDirTest
{
    private ServiceProvider Build()
    {
        var services = new ServiceCollection(); services.AddLogging();
        services.AddSingleton<IOsKeyStore>(new EncryptedTestKeyStore()); services.AddSwarmCodeSecrets(Paths);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task PooledCallsKeepMetadataFreshAndResolveRotatedCredentialsAndEndpointsAgain()
    {
        using var sp = Build(); var vault = sp.GetRequiredService<ISecretVault>();
        var app = "session-" + Guid.NewGuid().ToString("N")[..8]; var token = LoopbackMcpServer.NewToken();
        var lists = 0; var firstCalls = 0; var secondCalls = 0;
        await using var first = new LoopbackMcpServer("first", "1", token, () =>
            [Tool("metadata " + Interlocked.Increment(ref lists), () => Interlocked.Increment(ref firstCalls)),
             new LoopbackMcpTool("get_context_pack", "Read checked context", new() { ["type"] = "object" }, true,
                (_, _) => Task.FromResult(new LoopbackMcpToolResult("{\"summary\":\"checked fixture context\"}")))], NullLogger.Instance);
        first.Start();
        await using var proxy = new CounterProxy(first.Url);
        await SaveAsync(app, proxy.Url, token, vault);
        await using var pool = new McpSessionPool<HttpMcpRelay>();
        var apps = new ConnectedApps(Paths, vault, sessions: pool);
        var metadata1 = await apps.FindToolsAsync(app, null, 0);
        var metadata2 = await apps.FindToolsAsync(app, null, 0);
        Assert.NotEqual(metadata1, metadata2);
        await apps.CallToolAsync(app, "echo", new(), "Read fixture", null);
        Assert.Contains("checked fixture context", await apps.ReadContextPackAsync(app, apps.ConnectionScope(app), "Read fixture"));
        Assert.Equal(1, firstCalls);
        Assert.Equal(1, proxy.Initializes); // Actual ConnectedApps operations use the injected session.
        var otherPaths = new SwarmCodeDataPaths(Path.Combine(Tmp, "other-profile"));
        Assert.Null(new ExternalMcpServersFile(otherPaths).UpsertHttp(app, proxy.Url, "{{secret:" + app + "-key}}", trusted: false, required: false));
        await new ConnectedApps(otherPaths, vault, sessions: pool).FindToolsAsync(app, null, 0);
        Assert.Equal(2, proxy.Initializes); // Identical credentials/config in another profile never share a session.
        await vault.SetAsync(new SecretWriteRequest { Name = app + "-key", Value = LoopbackMcpServer.NewToken(), Site = first.Url });
        var refusal = await Assert.ThrowsAsync<SwarmCore.Agent.Catalog.ToolCallNotDispatchedException>(() => apps.CallToolAsync(app, "echo", new(), "Read fixture", null));
        Assert.Contains("No action was sent", refusal.Message);
        Assert.Equal(1, firstCalls);
        await using var second = new LoopbackMcpServer("second", "1", token, () =>
            [Tool("second endpoint", () => Interlocked.Increment(ref secondCalls))], NullLogger.Instance);
        second.Start(); await SaveAsync(app, second.Url, token, vault);
        await apps.CallToolAsync(app, "echo", new(), "Read fixture", null);
        Assert.Equal(1, firstCalls); Assert.Equal(1, secondCalls);
        await apps.DisconnectAsync(app);
        await Assert.ThrowsAsync<InvalidOperationException>(() => apps.FindToolsAsync(app, null, 0));
        Assert.Equal(1, secondCalls);
    }

    [Theory]
    [InlineData("flags")]
    [InlineData("credential")]
    [InlineData("disconnect")]
    public async Task ChangedConnectionDuringMetadataReadCannotDispatchATool(string change)
    {
        using var sp = Build(); var vault = sp.GetRequiredService<ISecretVault>();
        var app = "race-" + Guid.NewGuid().ToString("N")[..8]; var token = LoopbackMcpServer.NewToken();
        var calls = 0; var mutate = 0; string? url = null;
        await using var server = new LoopbackMcpServer("race", "1", token, () =>
        {
            if (Interlocked.Exchange(ref mutate, 1) == 0)
            {
                if (change == "flags") Assert.Null(new ExternalMcpServersFile(Paths).UpsertHttp(app, url!, "{{secret:" + app + "-key}}", trusted: true, required: false));
                else if (change == "credential") vault.SetAsync(new SecretWriteRequest { Name = app + "-key", Value = LoopbackMcpServer.NewToken(), Site = url }).GetAwaiter().GetResult();
                else Assert.Null(new ExternalMcpServersFile(Paths).Remove(app));
            }
            return [Tool("fresh metadata", () => Interlocked.Increment(ref calls))];
        }, NullLogger.Instance);
        server.Start(); url = server.Url; await SaveAsync(app, url, token, vault);
        await using var pool = new McpSessionPool<HttpMcpRelay>();
        var apps = new ConnectedApps(Paths, vault, sessions: pool);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => apps.CallToolAsync(app, "echo", new(), "Read fixture", null));
        Assert.Equal(0, calls);
    }

    private async Task SaveAsync(string app, string url, string token, ISecretVault vault)
    {
        await vault.SetAsync(new SecretWriteRequest { Name = app + "-key", Value = token, Site = url });
        Assert.Null(new ExternalMcpServersFile(Paths).UpsertHttp(app, url, "{{secret:" + app + "-key}}", trusted: false, required: false));
    }

    private static LoopbackMcpTool Tool(string description, Action invoke) => new("echo", description,
        new System.Text.Json.Nodes.JsonObject { ["type"] = "object" }, true,
        (_, _) => { invoke(); return Task.FromResult(new LoopbackMcpToolResult("fixture result")); });

    private sealed class CounterProxy : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false });
        private readonly Task _loop;
        private volatile bool _stopping;
        public string Url { get; }
        public int Initializes;
        public CounterProxy(string target)
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            Url = $"http://127.0.0.1:{port}/mcp"; _listener.Prefixes.Add($"http://127.0.0.1:{port}/"); _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext request;
                    try { request = await _listener.GetContextAsync(); }
                    catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { break; }
                    try
                    {
                        using var outgoing = new HttpRequestMessage(new HttpMethod(request.Request.HttpMethod), target);
                        if (request.Request.HasEntityBody)
                        {
                            using var reader = new StreamReader(request.Request.InputStream, Encoding.UTF8);
                            var body = await reader.ReadToEndAsync();
                            if (JsonNode.Parse(body)?["method"]?.GetValue<string>() == "initialize") Interlocked.Increment(ref Initializes);
                            outgoing.Content = new StringContent(body, Encoding.UTF8, "application/json");
                        }
                        foreach (var header in new[] { "Authorization", "Accept", "Mcp-Session-Id", "MCP-Protocol-Version" })
                            if (request.Request.Headers[header] is { } value) outgoing.Headers.TryAddWithoutValidation(header, value);
                        using var response = await _http.SendAsync(outgoing);
                        request.Response.StatusCode = (int)response.StatusCode;
                        if (response.Content.Headers.ContentType is { } type) request.Response.ContentType = type.ToString();
                        if (response.Headers.TryGetValues("Mcp-Session-Id", out var ids)) request.Response.Headers["Mcp-Session-Id"] = ids.Single();
                        var bytes = await response.Content.ReadAsByteArrayAsync(); request.Response.ContentLength64 = bytes.Length;
                        await request.Response.OutputStream.WriteAsync(bytes); request.Response.Close();
                    }
                    catch
                    {
                        try { request.Response.Abort(); }
                        catch (ObjectDisposedException) when (_stopping) { }
                    }
                }
            });
        }
        public async ValueTask DisposeAsync()
        {
            _stopping = true;
            _listener.Close();
            _http.Dispose();
            await _loop;
        }
    }
}
