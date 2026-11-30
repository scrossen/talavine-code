using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.Hosting.Apps;
using SwarmCore.Agent.AppControl;
using SwarmCore.Secrets;

namespace SwarmCode.Hosting.Tests;

[CollectionDefinition("GoalKnowledgeConnections", DisableParallelization = true)]
public sealed class GoalKnowledgeConnectionsCollection;

[Collection("GoalKnowledgeConnections")]
public sealed class GoalKnowledgeConnectionTests : TempDirTest
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fixed_context_pack_read_checks_descriptor_and_profile_before_export(bool readOnly)
    {
        var app = "goal-context-" + Guid.NewGuid().ToString("N")[..8]; var calls = 0;
        LoopbackMcpTool[] tools = [new("get_context_pack","Source pack",new JsonObject { ["type"]="object" },readOnly,
            (_,_)=> { calls++;return Task.FromResult(new LoopbackMcpToolResult("{\"items\":[{\"text\":\"Project evidence\",\"sourceIds\":[\"source-1\"]}]}")); })];
        var token=LoopbackMcpServer.NewToken();
        await using var server=new LoopbackMcpServer(app,"1",token,()=>tools,NullLogger.Instance);server.Start();
        Assert.True(AppControlDiscovery.Publish(new(app,app,server.Url,token,Environment.ProcessId,"profile-one",null,DateTimeOffset.UtcNow)));
        try
        {
            var services=new ServiceCollection();services.AddLogging();services.AddSingleton<IOsKeyStore>(new EncryptedTestKeyStore());services.AddSwarmCodeSecrets(Paths);
            await using var provider=services.BuildServiceProvider();
            var apps=new ConnectedApps(Paths,provider.GetRequiredService<ISecretVault>());var scope=apps.ConnectionScope(app);
            if(readOnly)
            {
                var evidence=await apps.ReadContextPackAsync(app,scope,"What is the project?");Assert.Contains("source-1",evidence);Assert.Equal(1,calls);
            }
            else { await Assert.ThrowsAsync<InvalidOperationException>(()=>apps.ReadContextPackAsync(app,scope,"Project"));Assert.Equal(0,calls); }
            AppControlDiscovery.Withdraw(app,Environment.ProcessId);
            Assert.True(AppControlDiscovery.Publish(new(app,app,server.Url,token,Environment.ProcessId,"profile-two",null,DateTimeOffset.UtcNow)));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>apps.ReadContextPackAsync(app,scope,"Project"));
            Assert.Equal(readOnly?1:0,calls);
        }
        finally {AppControlDiscovery.Withdraw(app,Environment.ProcessId);}
    }
}
