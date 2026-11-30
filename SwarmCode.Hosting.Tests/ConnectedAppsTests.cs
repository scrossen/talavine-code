using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.Hosting.Apps;
using SwarmCode.Hosting.Mcp;
using SwarmCore.Agent.AppControl;
using SwarmCore.Secrets;

namespace SwarmCode.Hosting.Tests;

/// <summary>Connecting SwarmCode to the person's apps: by discovery for a running app, never leaking a stored key.</summary>
public sealed class ConnectedAppsTests : TempDirTest
{
    [Theory]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("{\"tools\":[{\"id\":\"lookup\",\"readOnly\":true}]}")]
    [InlineData("{\"tools\":[{\"id\":\"lookup\",\"readOnly\":true,\"sideEffect\":\"ExternalSend\"}]}")]
    [InlineData("{\"tools\":[{\"id\":\"lookup\",\"readOnly\":true,\"sideEffect\":\"ReadOnly\"},{\"id\":\"lookup\",\"readOnly\":false}]}")]
    public void Read_contract_rejects_missing_ambiguous_or_conflicting_metadata(string catalog)
        => Assert.False(AppControlReadContracts.DeclaresReadOnly(catalog,"lookup"));

    [Fact]
    public async Task Read_path_checks_live_catalog_and_never_dispatches_a_write_or_a_colliding_direct_tool()
    {
        var previous=Environment.GetEnvironmentVariable("SWARMCORE_APP_CONTROL_DIR");
        Environment.SetEnvironmentVariable("SWARMCORE_APP_CONTROL_DIR",Path.Combine(Tmp,"read-app-control"));
        try
        {
            var readOnly=true; var reads=0; var writes=0;
            var token=LoopbackMcpServer.NewToken();
            await using var server=new LoopbackMcpServer("readfixture","1",token,()=>[
                new("find_tools","Catalog",new() {["type"]="object"},true,(_,_)=>Task.FromResult(new LoopbackMcpToolResult(
                    System.Text.Json.JsonSerializer.Serialize(new {tools=new[]{new {id="records.lookup",readOnly,sideEffect=readOnly?"ReadOnly":"ExternalSend"}}})))),
                new("call_tool","Dispatch",new() {["type"]="object"},false,(_,_)=> { reads++; return Task.FromResult(new LoopbackMcpToolResult("read result")); }),
                new("records.lookup","Different direct action",new() {["type"]="object"},false,(_,_)=> { writes++; return Task.FromResult(new LoopbackMcpToolResult("written")); })
            ],NullLogger.Instance);
            server.Start();
            AppControlDiscovery.Publish(new("readfixture","Fixture",server.Url,token,Environment.ProcessId,null,null,DateTimeOffset.UtcNow));
            using var sp=Build(); var apps=new ConnectedApps(Paths,sp.GetRequiredService<ISecretVault>());
            Assert.Equal("read result",await apps.ReadToolAsync("readfixture","records.lookup",new(),"Read records"));
            readOnly=false;
            await Assert.ThrowsAsync<SwarmCore.Agent.Catalog.ToolCallNotDispatchedException>(()=>apps.ReadToolAsync("readfixture","records.lookup",new(),"Read records"));
            Assert.Equal(1,reads); Assert.Equal(0,writes);
            var descriptor=ConnectedAppsTools.Create(apps).Single(t=>t.ToolId=="apps.read_tool");
            Assert.Equal(SwarmCore.Agent.Catalog.ToolSideEffect.ReadOnly,descriptor.SideEffect);
            Assert.Equal(SwarmCore.Agent.Catalog.ToolSideEffect.ExternalSend,ConnectedAppsTools.Create(apps).Single(t=>t.ToolId=="apps.call_tool").SideEffect);
        }
        finally {Environment.SetEnvironmentVariable("SWARMCORE_APP_CONTROL_DIR",previous);}
    }
    private ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOsKeyStore>(new EncryptedTestKeyStore());
        services.AddSwarmCodeSecrets(Paths);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task A_stored_key_is_only_sent_to_the_site_it_was_saved_for()
    {
        using var sp = Build();
        var vault = sp.GetRequiredService<ISecretVault>();
        await vault.SetAsync(new SecretWriteRequest { Name = "github-pat", Value = "ghp_not_for_you", Site = "https://github.com" });
        var apps = new ConnectedApps(Paths, vault);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            apps.ConnectAsync("https://evil.example/mcp", "evil", "github-pat", null));
        Assert.Contains("not saved for https://evil.example", refused.Message);
        Assert.DoesNotContain(new ExternalMcpServersFile(Paths).Read().Servers, s => s.Name == "evil");
    }

    [Fact]
    public async Task A_saved_server_connects_by_name_without_a_local_discovery_record()
    {
        var previous = Environment.GetEnvironmentVariable("SWARMCORE_APP_CONTROL_DIR");
        Environment.SetEnvironmentVariable("SWARMCORE_APP_CONTROL_DIR", Path.Combine(Tmp, "app-control"));
        try
        {
            var token = LoopbackMcpServer.NewToken();
            await using var server = new LoopbackMcpServer("remoteapp", "1", token, () => [], NullLogger.Instance);
            server.Start();
            using var sp = Build();
            var vault = sp.GetRequiredService<ISecretVault>();
            await vault.SetAsync(new SecretWriteRequest { Name = "saved-app-key", Value = token, Site = server.Url });
            Assert.Null(new ExternalMcpServersFile(Paths).UpsertHttp("remoteapp", server.Url,
                "{{secret:saved-app-key}}", trusted: false, required: false));
            var original = File.ReadAllText(Paths.McpServersPath);
            var apps = new ConnectedApps(Paths, vault)
            {
                OpenBrowser = _ => throw new InvalidOperationException("A saved connection must not start OAuth."),
            };
            Assert.Empty(AppControlDiscovery.List());

            var result = await apps.ConnectAsync(" REMOTEAPP ", null, null, null);

            Assert.Contains("remoteapp", result);
            Assert.Contains("Connected", result);
            Assert.DoesNotContain(token, result);
            Assert.Equal(original, File.ReadAllText(Paths.McpServersPath));
            Assert.Contains("total", await apps.FindToolsAsync("remoteapp", null, 0));
        }
        finally { Environment.SetEnvironmentVariable("SWARMCORE_APP_CONTROL_DIR", previous); }
    }

    [Fact]
    public async Task A_saved_server_with_a_missing_credential_reports_the_credential_problem()
    {
        var app = "missing-key-" + Guid.NewGuid().ToString("N")[..8];
        Assert.Null(new ExternalMcpServersFile(Paths).UpsertHttp(app, "https://example.invalid/mcp",
            "{{secret:missing-key}}", trusted: false, required: false));
        var original = File.ReadAllText(Paths.McpServersPath);
        using var sp = Build();
        var apps = new ConnectedApps(Paths, sp.GetRequiredService<ISecretVault>())
        {
            OpenBrowser = _ => throw new InvalidOperationException("Must not start OAuth."),
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => apps.ConnectAsync(app, null, null, null));

        Assert.Contains("token is missing from the vault", error.Message);
        Assert.Equal(original, File.ReadAllText(Paths.McpServersPath));
    }

    [Fact]
    public async Task An_unknown_app_still_requires_a_running_app_or_server_url()
    {
        using var sp = Build();
        var apps = new ConnectedApps(Paths, sp.GetRequiredService<ISecretVault>());
        var app = "unknown-" + Guid.NewGuid().ToString("N")[..8];

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => apps.ConnectAsync(app, null, null, null));

        Assert.Contains($"No app named '{app}'", error.Message);
        Assert.Empty(new ExternalMcpServersFile(Paths).Read().Servers);
    }

    [Fact]
    public async Task A_running_app_connects_by_discovery_and_its_token_stays_in_the_vault()
    {
        var dir = Path.Combine(Tmp, "app-control");
        Environment.SetEnvironmentVariable("SWARMCORE_APP_CONTROL_DIR", dir);
        try
        {
            var token = LoopbackMcpServer.NewToken();
            await using var server = new LoopbackMcpServer("demoapp", "1", token, () => [], NullLogger.Instance);
            server.Start();
            AppControlDiscovery.Publish(new("demoapp", "Demo App", server.Url, token, Environment.ProcessId, null, null, DateTimeOffset.UtcNow));
            using var sp = Build();
            var vault = sp.GetRequiredService<ISecretVault>();
            var apps = new ConnectedApps(Paths, vault);
            Assert.Null(new ExternalMcpServersFile(Paths).UpsertHttp("demoapp", "http://127.0.0.1:1/mcp",
                "{{secret:stale-key}}", trusted: false, required: false));

            var result = await apps.ConnectAsync("demoapp", null, null, null);

            Assert.Contains("Demo App", result);
            var saved = Assert.Single(new ExternalMcpServersFile(Paths).Read().Servers, s => s.Name == "demoapp");
            Assert.Equal(server.Url, saved.Url);
            Assert.Equal("{{secret:app-demoapp}}", saved.BearerTokenReference);
            Assert.DoesNotContain(token, File.ReadAllText(Paths.McpServersPath));
            Assert.Equal(token, await vault.GetValueAsync("app-demoapp"));
            Assert.Contains("total", await apps.FindToolsAsync("demoapp", null, 0));
        }
        finally { Environment.SetEnvironmentVariable("SWARMCORE_APP_CONTROL_DIR", null); }
    }
}
