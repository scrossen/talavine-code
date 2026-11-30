using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.Budgets;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.AppControl;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.TaskControl;

namespace SwarmCode.Hosting.Tests;

public sealed partial class LocalTaskControlTests
{
    [Theory]
    [InlineData("ready", "ready", 1)]
    [InlineData("cancel", "cancelled", 1)]
    [InlineData("cancel first", "stale", 0)]
    [InlineData("selection changed", "stale", 1)]
    [InlineData("local only", "held", 0)]
    [InlineData("key file", "held", 0)]
    [InlineData("split secret", "held", 0)]
    [InlineData("split bearer", "held", 0)]
    [InlineData("embedded PEM", "held", 0)]
    [InlineData("vault reference", "ready", 1)]
    [InlineData("token comparison", "ready", 1)]
    [InlineData("token variable", "ready", 1)]
    [InlineData("password literal", "held", 0)]
    [InlineData("unknown override", "held", 0)]
    [InlineData("wrong generation", "conflict", 0)]
    public async Task Inline_completion_at_live_task_owner_preserves_chat_and_dirty_document(string scenario, string expected, int calls)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var model = DispatchProxy.Create<ILlmRouter, EditTransport>();
        ((EditTransport)(object)model).Reply = async (request, ct) =>
        {
            Interlocked.Increment(ref callCount);
            Assert.NotNull(TaskModelBudgetScope.Current);
            Assert.True(request.RequireInertTextTransport && request.DisableToolCalls && request.Options!.DisableFallback);
            Assert.Equal(192, request.Options.MaxTokens);
            Assert.Empty(request.Tools);
            var input = Assert.IsType<TextPart>(Assert.Single(Assert.Single(request.Messages).Parts)).Text;
            Assert.Contains("dirty_buffer", input);
            Assert.DoesNotContain("disk_marker", input);
            entered.TrySetResult();
            if (scenario == "cancel") await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            if (scenario == "selection changed") await release.Task.WaitAsync(ct);
            return new() { Provider = "fixture", Model = "exact", ToolCalls = [], Text = """{"replacement":"\n    return value;"}""", StopReason = ChatStopReason.EndTurn };
        };
        var (services, task, worker) = await PrepareAsync(s =>
        {
            s.AddSingleton(model);
            s.AddSingleton<ITaskModelBudgetStore>(sp => sp.GetRequiredService<WorkspaceSessionCatalog>());
            s.AddSingleton<ICodingLaneSource>(new OptionsCodingLaneSource(Options.Create(new CodingLaneOptions { Lanes = [new("synthetic", "fixture", "exact")] })));
        });
        await using var host = services;
        if (scenario == "local only")
            await services.GetRequiredService<WorkspaceSessionCatalog>().SetLocalInferenceOnlyAsync(task.Id, true, task.DestinationRevision, default);
        await using var runner = new ConversationRunner(services, task.Id, false);
        var owner = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        var dir = Path.Combine(Tmp, "inline-control");
        await using var server = new LocalTaskControlServer(owner, dir, NullLogger.Instance);
        await server.StartAsync();
        var endpoint = new LoopbackDiscoveryDirectory(dir).Find(LocalTaskControlServer.DiscoveryKey(owner.Binding.ProfileId, task.Id))!;
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);
        var binding = owner.Binding;
        var before = await owner.ReadAsync(0, default);
        using var opened = await client.PostAsJsonAsync(endpoint.Url, new { version = 2, operation = "completion.open", binding });
        opened.EnsureSuccessStatusCode();
        var lease = (await opened.Content.ReadFromJsonAsync<InlineLease>())!;
        var file = scenario == "key file" ? ".env" : "source.cs";
        var source = Path.Combine(task.RepositoryRoot, file);
        File.WriteAllText(source, "disk_marker");
        var (prefix, suffix) = scenario switch
        {
            "split secret" => ("api_key=sk-pro", "j-" + new string('x', 60)),
            "split bearer" => ("// dirty_buffer Authorization: Bearer " + new string('a', 12), new string('b', 16)),
            "embedded PEM" => ("// dirty_buffer", "\n/* -----BEGIN PRIVATE KEY-----\nfixture-only\n-----END PRIVATE KEY----- */"),
            "vault reference" => ("// dirty_buffer Authorization: Bearer {{secret:deploy-key}}", ""),
            "token comparison" => ("// dirty_buffer\nif (token == null) ", "{}"),
            "token variable" => ("// dirty_buffer\nvar token = ct;", ""),
            "password literal" => ("// dirty_buffer\nvar password = \"short", "pw\";"),
            _ => ("dirty_buffer", "}")
        };
        var doc = new InlineDocument(Guid.NewGuid(), file, "csharp", 7, new string('a', 64), new(3, 4), prefix, suffix);
        var requestId = Guid.NewGuid();
        Task<HttpResponseMessage> Request() => client.PostAsJsonAsync(endpoint.Url, new
        {
            version = 2, operation = "completion.request", binding = scenario == "wrong generation" ? binding with { OwnerGeneration = Guid.NewGuid() } : binding,
            lease.ClientId, sequence = 1, requestId, deadlineMs = 5000, document = doc,
            route = scenario == "unknown override" ? new InlineRoute("elsewhere", "fixture", "fiction") : null
        });
        async Task Cancel()
        {
            using var stopped = await client.PostAsJsonAsync(endpoint.Url, new { version = 2, operation = "completion.cancel", binding, lease.ClientId, throughSequence = 1 });
            stopped.EnsureSuccessStatusCode();
        }
        if (scenario == "cancel first") await Cancel();
        var pending = Request();
        if (scenario == "cancel") { await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); await Cancel(); }
        if (scenario == "selection changed")
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var current = await owner.ReadAsync(0, default);
            var change = Command(current, "route.setStarting", new(Lane: "synthetic", Provider: "fixture", Model: "exact"));
            Assert.Equal("Accepted", (await owner.ApplyAsync(change, default)).State);
            release.TrySetResult();
        }
        using var response = await pending;
        if (expected == "conflict") Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        else
        {
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(expected, result.GetProperty("state").GetString());
            Assert.Equal(doc.DocumentId, result.GetProperty("documentId").GetGuid());
            Assert.Equal(requestId, result.GetProperty("requestId").GetGuid());
            Assert.Equal(doc.ContentSha256, result.GetProperty("contentSha256").GetString());
            if (expected == "ready")
            {
                Assert.Equal("\n    return value;", result.GetProperty("insertText").GetString());
                Assert.Equal("unreported", result.GetProperty("costBasis").GetString());
            }
            using var replay = await Request();
            Assert.Equal("stale", (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());
        }
        Assert.Equal(calls, callCount);
        Assert.Equal(0, worker.Runs);
        var after = await owner.ReadAsync(0, default);
        var explicitChanges = scenario == "selection changed" ? 1 : 0;
        Assert.Equal(before.LastRunId, after.LastRunId);
        Assert.Equal(before.EntryCount, after.EntryCount);
        Assert.Equal(before.Receipts.Count + explicitChanges, after.Receipts.Count);
        if (explicitChanges == 0) Assert.Equal(before.Revision, after.Revision);
        Assert.Equal("disk_marker", File.ReadAllText(source));
    }

    [Theory]
    [InlineData("declined", "ready", 2)]
    [InlineData("second decline", "held", 2)]
    [InlineData("connection", "held", 1)]
    [InlineData("policy changed", "stale", 1)]
    public async Task Inline_refusal_handoff_uses_only_one_current_configured_destination(string scenario, string expected, int attempts)
    {
        var primary = new CodingLane("starting", "fixture", "start");
        var fallback = new CodingLane("chosen", "fixture", "next");
        var plan = new InlineGenerationPlan(primary, fallback, false, 1, 0, true);
        var calls = new List<string>();
        var model = DispatchProxy.Create<ILlmRouter, EditTransport>();
        ((EditTransport)(object)model).Reply = (request, _) =>
        {
            var exact = request.Options!.OverrideModel!;
            calls.Add(exact);
            Assert.NotNull(TaskModelBudgetScope.Current);
            if (scenario == "connection") throw new HttpRequestException();
            if (scenario == "policy changed") plan = plan with { RefusalFallback = null, HandOffEnabled = false };
            var rejected = exact == "start" || scenario == "second decline";
            return Task.FromResult(new ChatToolUseResponse { Provider = "fixture", Model = exact, ModelIdentity = new(exact + "-reported"),
                ToolCalls = [], FailureCategory = rejected ? LlmFailureCategory.ContentPolicy : null, Text = rejected ? null : """{"replacement":"ok"}""", StopReason = ChatStopReason.EndTurn });
        };
        var (services, task, _) = await PrepareAsync(s => s.AddSingleton(model).AddSingleton<ITaskModelBudgetStore>(sp => sp.GetRequiredService<WorkspaceSessionCatalog>()));
        await using var host = services;
        var result = await CodingInlineCompletion.GenerateAsync(services, task.Id,
            new(Guid.NewGuid(), "src.cs", "csharp", 1, new string('b', 64), new(0, 1), "a", ""), _ => Task.FromResult<InlineGenerationPlan?>(plan), default);
        Assert.Equal(expected, result.State);
        Assert.Equal(attempts == 1 ? ["start"] : new[] { "start", "next" }, calls);
        Assert.Equal(attempts == 2, result.UsedFallback);
        if (expected == "ready") Assert.Equal(("start", "next", "next-reported", "ok"),
            (result.Starting?.Model, result.Route?.Model, result.ReportedModel, result.InsertText));
        else Assert.Null(result.InsertText);
    }
}
