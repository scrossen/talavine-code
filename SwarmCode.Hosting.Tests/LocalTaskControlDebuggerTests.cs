using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCore.Agent.AppControl;
using SwarmCore.Coding.TaskControl;

namespace SwarmCode.Hosting.Tests;

public sealed partial class LocalTaskControlTests
{
    [Fact]
    public async Task Debugger_endpoint_negotiates_with_the_current_owner_and_rechecks_live_read_policy()
    {
        var (services, task, worker) = await PrepareAsync();
        await using var host = services;
        await using var runner = new ConversationRunner(services, task.Id, false);
        var owner = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        var root = owner.Binding.Checkout;
        Directory.CreateDirectory(Path.Combine(root, ".vscode"));
        Directory.CreateDirectory(Path.Combine(root, ".claude"));
        string Save(string name, string text)
        {
            var file = Path.Combine(root, name);
            File.WriteAllText(file, text);
            return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        }
        var config = Save(".vscode/launch.json", """{"configurations":[{"type":"node","request":"launch","name":"Local","program":"${workspaceFolder}/target.js"}]}""");
        var bp = new TaskDebugBreakpoint("target.js", 2, Save("target.js", "// line one\nconst x = 1;"));
        var directory = Path.Combine(Tmp, "debug-control");
        await using var server = new LocalTaskControlServer(owner, directory, NullLogger.Instance);
        await server.StartAsync();
        var endpoint = new LoopbackDiscoveryDirectory(directory).Find(LocalTaskControlServer.DiscoveryKey(owner.Binding.ProfileId, task.Id))!;
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        var binding = owner.Binding;
        Task<HttpResponseMessage> Post(object body) => client.PostAsJsonAsync(endpoint.Url, body);
        var hello = new { version = 2, operation = "hello", binding.ProfileId, binding.TaskId, binding.Checkout };
        using (var anonymous = await Post(hello)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);
        using var negotiation = await Post(hello);
        var caps = (await negotiation.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("capabilities");
        Assert.Contains(caps.EnumerateArray(), c => c.GetString() == "debugger.v1");
        var begin = new TaskDebugBegin(2, "debug.begin", binding, 0, "Local", config, bp);
        using (var wrong = await Post(begin with { Binding = binding with { OwnerGeneration = Guid.NewGuid() } }))
            Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        using var admission = await Post(begin);
        admission.EnsureSuccessStatusCode();
        var launch = (await admission.Content.ReadFromJsonAsync<TaskDebugLaunch>())!;
        var start = new TaskDebugEvent(2, "debug.event", binding, launch.Epoch, launch.LaunchId, "VSCode-session-1", 1, "started");
        using (var started = await Post(start)) started.EnsureSuccessStatusCode();
        var pause = start with { Sequence = 2, Kind = "paused", Frames = [new(bp.Path, bp.Line, 1)], Reason = "breakpoint" };
        using (var paused = await Post(pause)) paused.EnsureSuccessStatusCode();
        var read = await owner.Debugger.InspectAsync(binding, () => true, default);
        Assert.Equal("target.js", Assert.Single(read.Frames).Path);
        Save(".claude/settings.json", """{"permissions":{"deny":["debugger.*"]}}""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => owner.Debugger.InspectAsync(binding, () => true, default));
        Save(".claude/settings.json", "{}");
        await Assert.ThrowsAsync<TaskControlConflictException>(() => owner.Debugger.InspectAsync(binding, () => true, default));
        await owner.StopAndDrainAsync();
        using var late = await Post(start with { Kind = "heartbeat", Sequence = 3, PausedSequence = 2 });
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Equal(0, worker.Runs);
    }
}
