using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCode.Hosting.Tests;

public sealed class ActiveRouteSwitchTests : TempDirTest
{
    public class Model : DispatchProxy
    {
        public List<ChatToolUseRequest> Physical { get; } = [];
        public List<string?> ArtifactEvidence { get; } = [];
        public string Scenario { get; set; } = "";
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(ILlmRouter.GetRouteContextWindowAsync)) return Task.FromResult<int?>(
                Scenario == "inspect-window" && (string?)args![0] == "ProviderTwo" ? 8_192 : 64_000);
            if (method?.Name != nameof(ILlmRouter.StreamChatWithToolsAsync)) throw new NotSupportedException(method?.Name);
            var request = (ChatToolUseRequest)args![1]!;
            Physical.Add(request);
            if (Scenario == "unconfirmed" && request.Options?.OverrideProvider == "ProviderTwo")
                throw new InvalidOperationException("No such model at the selected endpoint.");
            return Respond(request, Physical.Count == 1 && Scenario != "native-continuation", Scenario == "refused" && request.Options?.OverrideProvider == "ProviderTwo");
        }

        private async IAsyncEnumerable<ToolUseStreamEvent> Respond(ChatToolUseRequest request, bool edit, bool refuse)
        {
            await Task.Yield();
            if (Scenario == "managed-artifact")
                ArtifactEvidence.Add(await Task.Run(() => OllamaArtifactSnapshot.Digest("http://localhost:11434", request.Options!.OverrideModel!)));
            var call = new ToolUsePart("edit-one", "code.edit_file", new());
            if (edit)
            {
                yield return new ToolUseStartedEvent(call.Id, call.Name);
                yield return new ToolUseFinishedEvent(call);
            }
            yield return new MessageStoppedEvent(new() { Provider = Scenario == "foreign-provider" && !edit ? "ForeignProvider" : request.Options!.OverrideProvider!,
                Model = Scenario == "foreign-model" && !edit ? "foreign-model" : request.Options!.OverrideModel!, ModelIdentity = edit ? null : Scenario switch
                {
                    "unreported-model" => new(null),
                    "reported-mismatch" => new("different-model"),
                    _ => null
                }, ToolCalls = edit ? [call] : [],
                StopReason = edit ? ChatStopReason.ToolUse : ChatStopReason.EndTurn, Text = edit ? null : refuse ? "I cannot help with this request." : "Verified the saved change." });
        }
    }

    [Theory]
    [InlineData("inspect-window")]
    [InlineData("apply")]
    [InlineData("stop")]
    [InlineData("budget")]
    [InlineData("private")]
    [InlineData("unknown-result")]
    [InlineData("native")]
    [InlineData("denied")]
    [InlineData("unconfirmed")]
    [InlineData("unreported-model")]
    [InlineData("reported-mismatch")]
    [InlineData("foreign-model")]
    [InlineData("foreign-provider")]
    [InlineData("refused")]
    [InlineData("local-to-local")]
    [InlineData("local-to-cloud")]
    [InlineData("managed-artifact")]
    public async Task Switch_after_a_dispatched_edit_preserves_its_single_receipt(string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var repo = Directory.CreateDirectory(Path.Combine(Tmp, "repo")).FullName;
        var router = DispatchProxy.Create<ILlmRouter, Model>();
        var model = (Model)(object)router;
        model.Scenario = scenario;
        var services = new ServiceCollection().AddLogging();
        services.AddSwarmCodeHost(new() { DataPaths = Paths, RepositoryRoot = repo });
        services.RemoveAll<ICodingFallbackDiscovery>();
        services.RemoveAll<INativeLaneRunner>();
        services.AddSingleton(router);
        var broker = new UiPermissionBroker();
        if (scenario == "denied") services.AddSingleton<IPermissionBroker>(broker);
        var native = new CodingLane("native", SwarmCore.Coding.Native.CodexNativeLaneRunner.ProviderId, "native-model");
        var local = scenario.StartsWith("local-", StringComparison.Ordinal);
        var lanes = new List<CodingLane> { new("first", local ? "Ollama" : "ProviderOne", "model-one"),
            new("target", scenario == "local-to-local" ? "Ollama" : "ProviderTwo", "model-two"),
            new("recovery", "ProviderThree", "recovery-model") { PreferOnDecline = true } };
        if (scenario == "native") lanes.Add(native);
        if (local) lanes = OllamaCodingLanes.Merge(lanes, "http://127.0.0.1:11434",
            [new SwarmCore.LlmRouting.LocalRuntime.OllamaInstalledModel("model-one", "one-digest", 100, ["tools"], true) { HasInstalledWeights = true },
             new SwarmCore.LlmRouting.LocalRuntime.OllamaInstalledModel("model-two", "two-digest", 100, ["tools"], true) { HasInstalledWeights = true }], [], false).ToList();
        if (scenario == "managed-artifact")
        {
            lanes = OllamaCodingLanes.Merge([new("first", "Ollama", "model-one"), new("target", "Ollama", "model-two")],
                "http://localhost:11434", [new("model-one", "original-first", 10, ["tools"], true),
                new("model-two", "original-second", 10, ["tools"], true)], [], false).ToList();
            services.AddSingleton<ICodingLaneSource>(new ActivatedSource(lanes));
        }
        else services.AddSingleton<ICodingLaneSource>(new OptionsCodingLaneSource(Options.Create(new CodingLaneOptions { Lanes = lanes })));
        await using var provider = services.BuildServiceProvider();
        var sessions = provider.GetRequiredService<WorkspaceSessionCatalog>();
        var session = await sessions.CreateAsync(repo);
        var observations = new List<ContextAttemptView>();
        if (scenario == "inspect-window")
        {
            await provider.GetRequiredService<IAgentSessionStore>().AppendRangeAsync(session.Id,
                [ChatMessage.Text(ChatRole.User, "Summarize earlier observations."),
                 ChatMessage.Text(ChatRole.Assistant, new string('z', 65_000)),
                 ChatMessage.Text(ChatRole.User, "Keep that summary concise."),
                 ChatMessage.Text(ChatRole.Assistant, "Recorded.")]);
        }
        if (local) await sessions.SetLocalInferenceOnlyAsync(session.Id, true, 0);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = broker.Subscribe(_ => entered.TrySetResult());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var evidence = Path.Combine(repo, "change.txt");
        provider.GetRequiredService<ICapabilityCatalog>().Register(ToolDescriptor.Create<object, string>("code.edit_file", "fixture",
            "Make the requested edit.", ToolCostClass.Trivial, ToolSideEffect.WritesLocal, async (_, ct) =>
            {
                await File.AppendAllLinesAsync(evidence, ["edit-one"], ct);
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                if (scenario == "unknown-result") throw new IOException("The result after writing is unknown.");
                return "saved-edit-receipt";
            }));
        var switches = new AgentRouteSwitch("test-turn", () => Task.CompletedTask);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var orchestrator = provider.GetRequiredService<ICodingTurnOrchestrator>();
        async Task<List<TurnEvent>> Run()
        {
            var events = new List<TurnEvent>();
            await foreach (var evt in orchestrator.RunAsync(new() { ConversationId = session.Id, LaneName = "first",
                ContextObservation = scenario == "inspect-window" ? new(session.Id, 1, observations.Add) : null,
                UserMessage = "Edit the file once and confirm the result.", RouteSwitch = switches, LocalInferenceOnly = local, AllowHandOff = scenario is "unconfirmed" or "unreported-model" or "reported-mismatch" or "foreign-model" or "foreign-provider" or "refused",
                Permissions = scenario == "denied" ? new() { Mode = SwarmCore.Coding.Permissions.CodingPermissionMode.Ask } : null,
                ExecutionLimits = new() { MaxToolCalls = scenario == "budget" ? 1 : 0 }, Workspace = new() { RepositoryRoot = repo },
                CommunicationScope = AgentCommunicationScope.UserRequested("switch-fixture") }, stop.Token))
                events.Add(evt);
            return events;
        }
        var work = Run();
        var first = await Task.WhenAny(entered.Task, work).WaitAsync(timeout.Token);
        Assert.True(first == entered.Task, work.IsCompletedSuccessfully ? string.Join("\n", work.Result) : "The tool did not start.");
        var pending = new RouteSwitchReceipt("test-turn", "switch", "target", lanes.Single(l => l.Name == "target").Provider, "model-two", RouteSwitchStatus.Queued);
        if (scenario == "native") pending = pending with { LaneName = native.Name, Provider = native.Provider, Model = native.Model };
        try
        {
            Assert.Equal(RouteSwitchStatus.Queued, (await switches.QueueAsync(pending, timeout.Token)).Status);
            Assert.Single(model.Physical);
            if (scenario == "private") await sessions.SetLocalInferenceOnlyAsync(session.Id, true, 0);
            if (scenario == "stop") { switches.Close(true); stop.Cancel(); }
            if (scenario == "denied") broker.Respond(Assert.Single(broker.PendingRequestIds), false, SwarmCore.Skills.Models.PermissionGrantScope.Once);
        }
        finally { release.TrySetResult(); }
        List<TurnEvent> events;
        try { events = await work.WaitAsync(timeout.Token); }
        catch (OperationCanceledException) when (scenario == "stop") { events = []; }
        switches.Close(scenario == "stop");
        if (scenario == "denied")
        {
            Assert.False(File.Exists(evidence));
            Assert.True(Assert.Single(events.OfType<ToolCallCompleted>()).PermissionDeniedByUser);
        }
        else Assert.Equal(["edit-one"], await File.ReadAllLinesAsync(evidence));
        var final = Assert.Single(switches.Snapshot());
        if (scenario is "inspect-window" or "apply" or "unreported-model" or "reported-mismatch" or "refused" or "local-to-local" or "managed-artifact")
        {
            if (scenario == "managed-artifact") Assert.Equal(["original-first", "activated-second"], model.ArtifactEvidence);
            Assert.True(final.Status == RouteSwitchStatus.Applied, final + "\n" + string.Join("\n", events));
            var receipt = Assert.Single(events.OfType<ToolCallCompleted>());
            Assert.True(receipt.WasDispatched);
            Assert.Equal(scenario == "refused" ? 3 : 2, model.Physical.Count);
            if (scenario == "reported-mismatch") Assert.Contains("provider reported different-model", final.Reason);
            if (scenario == "unreported-model") Assert.Contains("did not report a model", final.Reason);
            var target = model.Physical[1];
            Assert.Equal(pending.Provider, target.Options!.OverrideProvider);
            if (local) Assert.Equal("two-digest", target.Options.LocalInferenceRoute?.ArtifactDigest);
            Assert.Equal("model-two", target.Options.OverrideModel);
            if (scenario == "inspect-window")
            {
                var firstView = observations.Last(v => v.Attempt == 1);
                var targetView = observations.Last(v => v.Attempt == 2);
                Assert.NotEqual(firstView.Id, targetView.Id);
                Assert.Equal(64_000, Assert.Single(firstView.Preflights).WindowTokens);
                Assert.Equal("target", targetView.Lane);
                Assert.All(targetView.Preflights, p => { Assert.Equal(8_192, p.WindowTokens); Assert.Equal("model-two", p.Model); });
                Assert.Contains(targetView.Preflights, p => p.Decision == "Size pressure");
                Assert.Contains(targetView.Compactions, c => c.Applied && c.AfterCharacters < c.BeforeCharacters);
                Assert.Contains(target.Messages.SelectMany(m => m.Parts).OfType<TextPart>(), p => p.Text.Contains("Edit the file once and confirm the result."));
                Assert.DoesNotContain(target.Messages.SelectMany(m => m.Parts).OfType<TextPart>(), p => p.Text.Contains(new string('z', 60_000)));
            }
            Assert.True(target.Options.DisableFallback);
            Assert.Contains(target.Messages.SelectMany(m => m.Parts).OfType<ToolResultPart>(), p => p.ToolUseId == "edit-one" && p.Content.Contains("saved-edit-receipt"));
            if (scenario == "refused")
            {
                Assert.Equal("ProviderThree", model.Physical.Last().Options?.OverrideProvider);
                var handoff = Assert.Single(events.OfType<CodingLaneHandOff>());
                Assert.Equal("target", handoff.From.Name);
                Assert.Equal("recovery", handoff.To.Name);
            }
        }
        else if (scenario is "unconfirmed" or "foreign-provider" or "foreign-model")
        {
            Assert.Equal(RouteSwitchStatus.Held, final.Status);
            Assert.Contains(model.Physical, r => r.Options?.OverrideProvider == "ProviderTwo");
            Assert.DoesNotContain(model.Physical, r => r.Options?.OverrideProvider == "ProviderThree");
            Assert.Empty(events.OfType<CodingLaneHandOff>());
        }
        else
        {
            Assert.DoesNotContain(model.Physical, p => p.Options?.OverrideProvider == "ProviderTwo" || p.Options?.OverrideProvider == native.Provider);
            if (scenario is "denied" or "private" or "unknown-result") Assert.Single(model.Physical);
            Assert.Equal(scenario == "stop" ? RouteSwitchStatus.Cancelled : RouteSwitchStatus.Held, final.Status);
        }
    }

    [Fact]
    public async Task Failed_switch_replacement_preserves_prior_acknowledged_request()
    {
        var fail = false;
        var switches = new AgentRouteSwitch("run", () => fail ? Task.FromException(new IOException("Store unavailable")) : Task.CompletedTask);
        var first = new RouteSwitchReceipt("run", "A", "first", "provider", "one", RouteSwitchStatus.Queued);
        Assert.Equal(first, await switches.QueueAsync(first, default));
        fail = true;
        await Assert.ThrowsAsync<IOException>(() => switches.QueueAsync(first with { RequestId = "B", Model = "two" }, default));
        Assert.Equal(first, switches.Pending);
        Assert.Equal(RouteSwitchStatus.Held, switches.Snapshot().Last().Status);
    }

    private sealed class ActivatedSource(List<CodingLane> lanes) : ICodingLaneSource, ICodingArtifactSwitchSource
    {
        public CodingLaneSet GetLanes() => new() { Lanes = lanes };
        public Task<CodingLane?> GetExplicitArtifactLaneAsync(string session, string name, string provider, string model, CancellationToken ct)
            => Task.FromResult<CodingLane?>(Assert.Single(OllamaCodingLanes.Merge([new(name, provider, model)], "http://localhost:11434",
                [new(model, "activated-second", 10, ["tools"], true)], [], false)));
    }

    private sealed class NativeBoundary(IAgentSessionStore store, bool fail, bool retainReceipt, string receipt) : INativeLaneRunner
    {
        public int UnconfirmedRuns { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Supports(CodingLane lane) => lane.IsNative;
        public async IAsyncEnumerable<TurnEvent> RunAsync(NativeLaneTurn turn, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            if (turn.Lane.Name == "unconfirmed-native")
            {
                UnconfirmedRuns++;
                yield return new TurnCompleted("target-native", "I cannot help with this request.", TimeSpan.Zero);
                yield break;
            }
            yield return new ToolCallStarted("native", "native-edit", "code.edit_file", new());
            await File.AppendAllLinesAsync(Path.Combine(turn.RepositoryRoot, "native.txt"), ["saved"], ct);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            if (retainReceipt)
                await store.AppendRangeAsync(turn.ConversationId, [
                    ChatMessage.Text(ChatRole.User, turn.UserMessage),
                    new(ChatRole.Assistant, [new ToolUsePart("native-edit", "code.edit_file", new())]),
                    new(ChatRole.Tool, [new ToolResultPart("native-edit", receipt)])], ct);
            yield return new ToolCallCompleted("native", "native-edit", "code.edit_file", receipt, false, TimeSpan.Zero);
            if (fail) yield return new TurnErrored("native", "HTTP 503 Service Unavailable");
            else yield return new TurnCompleted("native", "Verified the saved edit.", TimeSpan.Zero);
        }
    }

    [Theory]
    [InlineData(false, true, "api")]
    [InlineData(true, true, "api")]
    [InlineData(true, false, "api")]
    [InlineData(true, true, "unconfirmed-native")]
    [InlineData(true, true, "truncated-native")]
    [InlineData(true, true, "private-native")]
    public async Task Native_switch_waits_for_an_independent_continuation_and_portable_result(bool needsContinuation, bool retained, string targetKind)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var router = DispatchProxy.Create<ILlmRouter, Model>();
        var model = (Model)(object)router;
        model.Scenario = "native-continuation";
        var services = new ServiceCollection().AddLogging();
        services.AddSwarmCodeHost(new() { DataPaths = Paths, RepositoryRoot = Tmp });
        services.RemoveAll<ICodingFallbackDiscovery>();
        services.AddSingleton(router);
        services.RemoveAll<INativeLaneRunner>();
        var receipt = targetKind == "truncated-native" ? new string('x', 20_000) : "native-saved-receipt";
        services.AddSingleton<INativeLaneRunner>(sp => new NativeBoundary(sp.GetRequiredService<IAgentSessionStore>(), needsContinuation, retained, receipt));
        var lanes = new CodingLaneOptions { Lanes = [new("native", SwarmCore.Coding.Native.CodexNativeLaneRunner.ProviderId, "native-model"),
            new("usual", "Other", "other-model"), new("target", "ProviderTwo", "model-two"),
            new("unconfirmed-native", SwarmCore.Coding.Native.CodexNativeLaneRunner.ProviderId, "different-native")] };
        services.AddSingleton<ICodingLaneSource>(new OptionsCodingLaneSource(Options.Create(lanes)));
        await using var provider = services.BuildServiceProvider();
        var native = (NativeBoundary)provider.GetRequiredService<INativeLaneRunner>();
        var task = await provider.GetRequiredService<WorkspaceSessionCatalog>().CreateAsync(Tmp);
        if (!retained)
            await provider.GetRequiredService<IAgentSessionStore>().AppendRangeAsync(task.Id, [
                ChatMessage.Text(ChatRole.User, "Previous task."),
                new(ChatRole.Assistant, [new ToolUsePart("native-edit", "code.edit_file", new())]),
                new(ChatRole.Tool, [new ToolResultPart("native-edit", "native-saved-receipt")])], timeout.Token);
        var control = new AgentRouteSwitch("native-turn", () => Task.CompletedTask);
        async Task<List<TurnEvent>> Run()
        {
            var evidence = new List<TurnEvent>();
            await foreach (var evt in provider.GetRequiredService<ICodingTurnOrchestrator>().RunAsync(new() {
                ConversationId = task.Id, LaneName = "native", UserMessage = "Save the edit and verify it.",
                RouteSwitch = control, AllowNativeLanes = true, AllowHandOff = true, Workspace = new() { RepositoryRoot = Tmp },
                CommunicationScope = AgentCommunicationScope.UserRequested("native-fixture") }, timeout.Token))
            {
                evidence.Add(evt);
                if (targetKind == "private-native" && evt is CodingLaneSelected { AwaitingSwitchConfirmation: true })
                    await provider.GetRequiredService<WorkspaceSessionCatalog>().SetLocalInferenceOnlyAsync(task.Id, true, 0, timeout.Token);
            }
            return evidence;
        }
        var work = Run();
        Assert.Same(native.Entered.Task, await Task.WhenAny(native.Entered.Task, work).WaitAsync(timeout.Token));
        var targetLane = lanes.Lanes.Single(l => l.Name == (targetKind == "api" ? "target" : "unconfirmed-native"));
        await control.QueueAsync(new("native-turn", "switch", targetLane.Name, targetLane.Provider, targetLane.Model, RouteSwitchStatus.Queued), timeout.Token);
        Assert.Empty(model.Physical);
        native.Release.TrySetResult();
        var events = await work;
        control.Close(false);
        Assert.Equal(["saved"], await File.ReadAllLinesAsync(Path.Combine(Tmp, "native.txt")));
        if (needsContinuation && retained && targetKind == "api")
        {
            var target = Assert.Single(model.Physical);
            Assert.Equal("ProviderTwo", target.Options?.OverrideProvider);
            Assert.Contains(target.Messages.SelectMany(m => m.Parts).OfType<ToolResultPart>(), p => p.Content == "native-saved-receipt");
            Assert.Equal(RouteSwitchStatus.Applied, Assert.Single(control.Snapshot()).Status);
        }
        else
        {
            Assert.Empty(model.Physical);
            Assert.Equal(RouteSwitchStatus.Held, Assert.Single(control.Snapshot()).Status);
            if (needsContinuation) Assert.Contains(events.OfType<TurnErrored>(), e => e.ErrorKind == TurnErrorKind.RecoveryUnavailable);
            if (targetKind != "api")
            {
                Assert.Equal(targetKind == "unconfirmed-native" ? 1 : 0, native.UnconfirmedRuns);
                Assert.Empty(events.OfType<CodingAcceptanceEvaluated>());
                Assert.DoesNotContain(events.OfType<TurnCompleted>(), t => t.TurnId == "target-native");
            }
        }
    }
}
