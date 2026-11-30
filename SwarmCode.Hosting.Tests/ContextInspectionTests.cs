using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Prompting;

namespace SwarmCode.Hosting.Tests;

public sealed class ContextInspectionTests : TempDirTest
{
    public class Transport : DispatchProxy
    {
        public List<ChatToolUseRequest> Requests { get; } = [];
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ILlmRouter.GetRouteContextWindowAsync)) return Task.FromResult<int?>(48_000);
            if (targetMethod?.Name != nameof(ILlmRouter.StreamChatWithToolsAsync)) throw new NotSupportedException(targetMethod?.Name);
            var request = (ChatToolUseRequest)args![1]!;
            Requests.Add(request);
            return Answer(request);
        }
        private static async IAsyncEnumerable<ToolUseStreamEvent> Answer(ChatToolUseRequest request)
        {
            await Task.Yield();
            yield return new TextDeltaEvent("Captured the fixture request.");
            yield return new MessageStoppedEvent(new() { Provider = request.Options!.OverrideProvider!,
                Model = request.Options.OverrideModel!, ToolCalls = [], Text = "Captured the fixture request.", StopReason = ChatStopReason.EndTurn });
        }
    }

    private ServiceProvider Host(string repo, out Transport capture)
    {
        var router = DispatchProxy.Create<ILlmRouter, Transport>();
        capture = (Transport)(object)router;
        var services = new ServiceCollection().AddLogging();
        services.AddSwarmCodeHost(new() { RepositoryRoot = repo, DataPaths = Paths });
        services.RemoveAll<ICodingFallbackDiscovery>();
        services.AddSingleton(router);
        services.AddSingleton<ICodingLaneSource>(new OptionsCodingLaneSource(Options.Create(new CodingLaneOptions
            { Lanes = [new("fixture", "Fixture", "fixture-model")] })));
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Captured_request_matches_the_frozen_attempt_and_retains_authenticated_text()
    {
        var repo = Directory.CreateDirectory(Path.Combine(Tmp, "repo")).FullName;
        await File.WriteAllTextAsync(Path.Combine(Tmp, "AGENTS.md"), "outer instruction");
        await File.WriteAllTextAsync(Path.Combine(repo, "AGENTS.md"), "inner instruction");
        await File.WriteAllTextAsync(Path.Combine(repo, "kept.txt"), "first\n" + new string('k', 21_000));
        await File.WriteAllTextAsync(Path.Combine(repo, "omit.txt"), "omission-sentinel");
        await File.WriteAllTextAsync(Path.Combine(repo, ".env.fixture"), "hidden-sentinel");
        await File.WriteAllTextAsync(Path.Combine(repo, "fixture-private.txt"), "api_key=\"fixture-credential-value\"");
        await File.WriteAllTextAsync(Path.Combine(repo, "gone.txt"), "deleted-sentinel");
        var outside = Directory.CreateDirectory(Path.Combine(Tmp, "private")).FullName;
        await File.WriteAllTextAsync(Path.Combine(outside, "outside.txt"), "escape-sentinel");
        SwarmCore.Testing.FileSystemLinks.CreateDirectoryLink(Path.Combine(repo, "linked"), outside);
        await using var provider = Host(repo, out var transport);
        var session = await provider.GetRequiredService<WorkspaceSessionCatalog>().CreateAsync(repo, laneName: "fixture",
            model: "fixture-model", userSelected: true);
        await using var runner = new ConversationRunner(provider, session.Id, false);
        const string original = "@kept.txt compare @omit.txt @.env.fixture @fixture-private.txt @linked/outside.txt @gone.txt  ";
        var previous = await runner.ReadContextDraftAsync(original);
        var draft = await runner.ReadContextDraftAsync(original);
        Assert.False(await runner.TrySendWithContextAsync(previous, [], original, "fixture"));
        Assert.False(await runner.TrySendWithContextAsync(draft, [], original.TrimEnd(), "fixture"));
        Assert.False(await runner.TrySendWithContextAsync(draft, ["File:forged"], original, "fixture"));
        Assert.False(await runner.TrySendWithContextAsync(draft with { TaskId = "other" }, [], original, "fixture"));
        var omittedKey = Assert.Single(draft.Sources, s => s.Label == "omit.txt").Key!;
        File.Delete(Path.Combine(repo, "gone.txt"));
        await File.WriteAllTextAsync(Path.Combine(repo, "kept.txt"), "fresh\n" + new string('v', 21_000));
        var done = new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.TurnFinished += result => done.TrySetResult(result);
        Assert.True(await runner.TrySendWithContextAsync(draft, [omittedKey], original, "fixture", allowHandOff: false));
        var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(35));
        Assert.True(result.Completed, result.Error);
        var attempt = Assert.Single(runner.ContextAttempts);
        var physical = Assert.Single(transport.Requests);
        var body = string.Join("\n", physical.Messages.SelectMany(m => m.Parts).OfType<TextPart>().Select(p => p.Text));
        var kept = Assert.Single(attempt.Sources, s => s.Label == "kept.txt");
        Assert.Equal(("Clipped", FileMentions.MaxFileCharacters, 1, 2), (kept.Decision, kept.Characters, kept.StartLine, kept.EndLine));
        Assert.Contains(original, body);
        Assert.Contains("fresh\n" + new string('v', kept.Characters - 6) + "\n[truncated]", body);
        Assert.DoesNotContain("omission-sentinel", body);
        Assert.DoesNotContain("fixture-credential-value", body);
        Assert.DoesNotContain("hidden-sentinel", body);
        Assert.DoesNotContain("escape-sentinel", body);
        Assert.DoesNotContain("deleted-sentinel", body);
        Assert.Equal("Excluded", Assert.Single(attempt.Sources, s => s.Label == "omit.txt").Decision);
        Assert.Equal("Unavailable", Assert.Single(attempt.Sources, s => s.Label == "gone.txt").Decision);
        Assert.Equal(3, attempt.Sources.Count(s => s.Decision == "Withheld" && s.Label is null && s.Key is null));
        var instructions = attempt.Sources.Where(s => s.Kind == "Instruction").ToArray();
        Assert.Equal(["Ancestor AGENTS.md", "AGENTS.md"], instructions.Select(s => s.Label));
        Assert.Equal([17, 17], instructions.Select(s => s.Characters));
        Assert.Contains("outer instruction", physical.SystemPrompt);
        Assert.True(physical.SystemPrompt!.IndexOf("outer instruction", StringComparison.Ordinal)
            < physical.SystemPrompt.IndexOf("inner instruction", StringComparison.Ordinal));
        Assert.Equal(original, Assert.Single(runner.Entries.OfType<UserEntry>()).Text);
        var preflight = Assert.Single(attempt.Preflights);
        Assert.Equal(48_000, preflight.WindowTokens);
        Assert.Equal(physical.Options!.OverrideModel, preflight.Model);
        Assert.True(preflight.EstimatedTokens > 0);
        var metadata = JsonSerializer.Serialize(attempt);
        foreach (var sentinel in new[] { ".env.fixture", "fixture-private.txt", "linked/outside.txt", "fixture-credential-value", "outer instruction", "omission-sentinel", "fresh" })
            Assert.DoesNotContain(sentinel, metadata);
        Assert.False(await runner.TrySendWithContextAsync(draft, [], original, "fixture"));
        runner.ClearTranscript();
        Assert.Empty(runner.ContextAttempts);
        Assert.Equal("Clipped", kept.Decision);
    }

    [Fact]
    public async Task Missing_catalog_task_cannot_preview_the_default_repository()
    {
        var repo = Directory.CreateDirectory(Path.Combine(Tmp, "host")).FullName;
        await File.WriteAllTextAsync(Path.Combine(repo, "host-sentinel.txt"), "host-only");
        await using var provider = Host(repo, out var capture);
        await using var runner = new ConversationRunner(provider, "absent-task", false);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.ReadContextDraftAsync("@host-sentinel.txt"));
        Assert.DoesNotContain("host-sentinel", error.Message);
        Assert.Empty(capture.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Newly_selectable_reference_requires_a_fresh_review_before_durable_intake(bool replaceFileWithFolder)
    {
        var repo = Directory.CreateDirectory(Path.Combine(Tmp, "repo")).FullName;
        var target = Path.Combine(repo, "source");
        if (replaceFileWithFolder) await File.WriteAllTextAsync(target, "previous file");
        await using var provider = Host(repo, out var transport);
        var session = await provider.GetRequiredService<WorkspaceSessionCatalog>().CreateAsync(repo);
        await using var runner = new ConversationRunner(provider, session.Id, false);
        const string message = "Read @source";
        var draft = await runner.ReadContextDraftAsync(message);
        var keys = draft.Sources.Where(row => row.Key is not null).Select(row => row.Key!).ToArray();
        if (replaceFileWithFolder)
        {
            File.Delete(target);
            Directory.CreateDirectory(target);
            await File.WriteAllTextAsync(Path.Combine(target, "unexpected.txt"), "new bytes");
        }
        else await File.WriteAllTextAsync(target, "newly available");
        Assert.False(await runner.TrySendWithContextAsync(draft, keys, message, "fixture"));
        Assert.Empty(transport.Requests);
        Assert.Empty(runner.Entries.OfType<UserEntry>());
    }

    [Fact]
    public async Task Cancel_and_replaced_checkout_reject_prior_selections_without_transport()
    {
        var repo = Directory.CreateDirectory(Path.Combine(Tmp, "repo")).FullName;
        await File.WriteAllTextAsync(Path.Combine(repo, "item.txt"), "old");
        await using var provider = Host(repo, out var transport);
        var session = await provider.GetRequiredService<WorkspaceSessionCatalog>().CreateAsync(repo);
        await using var runner = new ConversationRunner(provider, session.Id, false);
        const string message = "Read @item.txt";
        var saved = await runner.ReadContextDraftAsync(message);
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.ReadContextDraftAsync(message, stopped.Token));
        Assert.False(await runner.TrySendWithContextAsync(saved, [], message, "fixture"));
        var draft = await runner.ReadContextDraftAsync(message);
        Directory.Move(repo, Path.Combine(Tmp, "prior"));
        Directory.CreateDirectory(repo);
        await File.WriteAllTextAsync(Path.Combine(repo, "item.txt"), "unexpected");
        var ended = new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.TurnFinished += result => ended.TrySetResult(result);
        Assert.False(await runner.TrySendWithContextAsync(draft, [], message, "fixture"));
        var result = await ended.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Contains("context", result.Error);
        Assert.Empty(transport.Requests);
    }
}
