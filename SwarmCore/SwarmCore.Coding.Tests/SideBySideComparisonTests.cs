using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.Options;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Comparison;
using SwarmCore.Coding.Context;
using SwarmCore.Coding.Crystals;
using SwarmCore.Coding.Routing;

namespace SwarmCore.Coding.Tests;

public sealed class SideBySideComparisonTests : IDisposable
{
    private readonly string _root;

    public SideBySideComparisonTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "swarmcode-sbs-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static IReadOnlyList<CodingLane> SampleLanes =>
    [
        new("codex", "CodexNative", "codex-cli:gpt-5.6-terra") { Priority = 1 },
        new("gemini-cli", "GeminiCliNative", "gemini-cli:default") { Priority = 2 },
        new("codex-tools", "CodexCli", "codex-cli:gpt-5.6-terra") { Priority = 3 },
        new("gemini-tools", "GeminiCli", "gemini-cli:default") { Priority = 4 },
        new("claude-tools", "ClaudeCode", "claude-code:sonnet") { Priority = 5 }
    ];

    [Fact]
    public void NaturalLanguageParser_MatchesUsersExactSideBySidePrompt_AndPrefersToolLoopLanes()
    {
        var input = """
            i want to see a side by side comparision between gemini-cli and codex on this prompt:
            how does the context engine work and how would you improve it
            """;

        var matched = SideBySideComparisonParser.TryParseNaturalLanguage(
            input, SampleLanes, "codex-tools", "codex-cli:gpt-5.6-terra", out var req, out var error);

        Assert.True(matched);
        Assert.Null(error);
        Assert.NotNull(req);
        Assert.Equal(SideBySideComparisonMode.ModelVersus, req!.Mode);
        Assert.Equal("how does the context engine work and how would you improve it", req.Prompt);
        Assert.Equal("gemini-tools", req.Left.LaneName);
        Assert.Equal("codex-tools", req.Right.LaneName);
    }

    [Fact]
    public void NaturalLanguageParser_MatchesContextEngineOnVsOff_AndSlashCommands()
    {
        var matched = SideBySideComparisonParser.TryParseNaturalLanguage(
            "show me a side by side with and without the context engine:\nexplain retry backoff",
            SampleLanes, "codex-tools", "codex-cli:gpt-5.6-terra", out var nlReq, out var nlErr);

        Assert.True(matched);
        Assert.Null(nlErr);
        Assert.Equal(SideBySideComparisonMode.ContextEngineAb, nlReq!.Mode);
        Assert.Equal("explain retry backoff", nlReq.Prompt);
        Assert.True(nlReq.Left.ContextEngineEnabled);
        Assert.False(nlReq.Right.ContextEngineEnabled);

        Assert.True(SideBySideComparisonParser.TryParseSlashCommand(
            "versus", "gemini-cli vs codex: review the trimmer", SampleLanes, "codex-tools", null, out var slashReq, out var slashErr));
        Assert.Null(slashErr);
        Assert.Equal("gemini-tools", slashReq!.Left.LaneName);
        Assert.Equal("codex-tools", slashReq.Right.LaneName);
        Assert.Equal("review the trimmer", slashReq.Prompt);

        Assert.True(SideBySideComparisonParser.TryParseSlashCommand(
            "context-engine-test", "explain SQLite locking", SampleLanes, "codex-tools", null, out var abReq, out var abErr));
        Assert.Null(abErr);
        Assert.Equal(SideBySideComparisonMode.ContextEngineAb, abReq!.Mode);
        Assert.True(abReq.Left.ContextEngineEnabled);
        Assert.False(abReq.Right.ContextEngineEnabled);
        Assert.Equal(abReq.Left.LaneName, abReq.Right.LaneName);
        Assert.Equal(abReq.Left.ModelOverride, abReq.Right.ModelOverride);

        // Plain `/versus <prompt>` without two models must not silently run a Context Engine ON/OFF test.
        Assert.True(SideBySideComparisonParser.TryParseSlashCommand(
            "versus", "explain SQLite locking", SampleLanes, "codex-tools", null, out var badVersusReq, out var badVersusErr));
        Assert.Null(badVersusReq);
        Assert.Contains("/context-engine-test", badVersusErr, StringComparison.Ordinal);
    }

    [Fact]
    public void OrdinaryCodingPrompt_IsNotHijackedBySideBySideParser()
    {
        Assert.False(SideBySideComparisonParser.TryParseNaturalLanguage(
            "Fix the null reference bug in InvoiceExportFormatter.cs and add unit tests.",
            SampleLanes, "codex-tools", null, out var req, out var error));
        Assert.Null(req);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("crystal-test", "--blind docs/my guide.MD: Which harbor?", true)]
    [InlineData("versus", "crystal: docs/my guide.MD: Which harbor?", false)]
    public async Task CrystalComparisonDispatchesOneFreshEvidencePair(string command, string args, bool blind)
    {
        Assert.True(SideBySideComparisonParser.TryParseSlashCommand(command, args, SampleLanes,
            "codex-tools", "exact-model", out var request, out var error));
        Assert.Null(error);
        Assert.Equal("docs/my guide.MD", request!.MarkdownFile);
        Assert.Equal(blind, request.BlindMode);
        Directory.CreateDirectory(Path.Combine(_root, "docs"));
        var archive = string.Join('\n', Enumerable.Range(1, 100).Select(i => $"- Archived equipment bin {i} stores purple washers."));
        var raw = $"# Operations\n\n- Harbor: NEPTUNE-47\n\n## Inventory\n\n{archive}";
        await File.WriteAllTextAsync(Path.Combine(_root, request.MarkdownFile!), raw);
        var policy = new DefaultMarkdownCrystalPolicyProvider(true);
        var runner = new MarkdownCrystalRunner(new InMemoryMarkdownCrystalStore(), policy);
        using var both = new CountdownEvent(2);
        var calls = new ConcurrentBag<CodingTurnRequest>();
        using var split = new SideBySideComparisonSession(request, swapBlindSides: true);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        split.Changed += () => { if (!split.IsRunning) done.TrySetResult(); };
        split.Start(new ConcurrentFakeOrchestrator(both, calls), new CodingWorkspace { RepositoryRoot = _root },
            null, true, crystalBenchmark: new(runner, policy));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, calls.Count);
        Assert.All(calls, turn =>
        {
            Assert.Equal("Which harbor?", turn.AuthenticatedOriginalUserMessage);
            Assert.Equal("exact-model", turn.ModelOverride);
            Assert.True(turn.HostToolsWithheld && turn.ReadOnlyInspection && turn.LocalInferenceOnly);
            Assert.False(turn.ContextEngineEnabledOverride);
            Assert.Contains("NEPTUNE-47", turn.UserMessage);
        });
        var compact = Assert.Single(calls, c => !c.UserMessage.Contains(raw, StringComparison.Ordinal));
        var baseline = Assert.Single(calls, c => c.UserMessage.Contains(raw, StringComparison.Ordinal));
        Assert.Contains("\"CompiledOnFirstUse\":true", compact.UserMessage);
        Assert.DoesNotContain("purple washers", compact.UserMessage);
        Assert.True(compact.UserMessage.Length < baseline.UserMessage.Length);
        Assert.Equal(blind, compact.ConversationId.EndsWith("-R", StringComparison.Ordinal));
        var record = split.ToRecord();
        Assert.Equal(request.MarkdownFile, record.MarkdownFile);
        var winner = blind ? SideBySideContinueChoice.Right : SideBySideContinueChoice.Left;
        var summary = SideBySideWinSummary.Summarize([SideBySideWinEntry.FromRecord(record, winner, SideBySideContinueAction.Continue)]);
        Assert.Equal(1, summary.CrystalWins);
        Assert.Equal(0, summary.MarkdownWins);
        Assert.Empty(summary.ModelRecords);
    }

    [Theory]
    [InlineData("fs.read_file", "guide.md")]
    [InlineData("crystals.query_md", "guide.md")]
    [InlineData("", "../guide.md")]
    [InlineData("", "missing.md")]
    public async Task CrystalComparisonStopsBothArmsWhenSourceIsUnavailable(string denied, string file)
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "guide.md"), "# Handbook\n\n- Harbor: NEPTUNE-47");
        var policy = new DefaultMarkdownCrystalPolicyProvider(true);
        var runner = new MarkdownCrystalRunner(new InMemoryMarkdownCrystalStore(), policy);
        var orchestrator = new IncompleteOrchestrator();
        using var split = new SideBySideComparisonSession(
            SideBySideComparisonParser.CreateCrystalRequest(file, "Which harbor?", "codex-tools", "model", false));
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        split.Changed += () => { if (!split.IsRunning) done.TrySetResult(); };
        split.Start(orchestrator, new CodingWorkspace { RepositoryRoot = _root },
            new Permissions.CodingPermissionPolicy { Deny = [denied] }, false, crystalBenchmark: new(runner, policy));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(orchestrator.Requests);
        Assert.Equal(SideBySidePaneStatus.Failed, split.ToRecord().Left.Status);
        Assert.Equal(SideBySidePaneStatus.Failed, split.ToRecord().Right.Status);
    }

    [Theory]
    [InlineData("guide.md")]
    [InlineData("guide.md: ")]
    [InlineData("file.txt: what changed?")]
    public void CrystalCommandExplainsMissingFileOrQuestion(string arguments)
    {
        Assert.True(SideBySideComparisonParser.TryParseSlashCommand("crystal-test", arguments, SampleLanes,
            null, null, out var request, out var error));
        Assert.Null(request);
        Assert.Contains("/crystal-test", error);
    }

    [Fact]
    public async Task SideBySideSession_StreamsBothPanesConcurrently_WithPerPaneContextOverrideAndMarkdownReport()
    {
        using var bothStarted = new CountdownEvent(2);
        var capturedRequests = new ConcurrentBag<CodingTurnRequest>();
        var orchestrator = new ConcurrentFakeOrchestrator(bothStarted, capturedRequests);

        var req = SideBySideComparisonParser.CreateContextEngineAbRequest(
            "How does the context engine work?", SampleLanes, "codex-tools", "codex-cli:gpt-5.6-terra");

        using var session = new SideBySideComparisonSession(req);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Changed += () => { if (!session.IsRunning) done.TrySetResult(); };

        session.Start(orchestrator, new CodingWorkspace { RepositoryRoot = _root }, permissions: null, localInferenceOnly: false);

        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(bothStarted.IsSet, "Both panes must execute concurrently.");

        var (left, right) = session.Snapshot();
        Assert.Equal(SideBySidePaneStatus.Completed, left.Status);
        Assert.Equal(SideBySidePaneStatus.Completed, right.Status);
        Assert.Contains("Context Engine ON", left.Text);
        Assert.Contains("Context Engine OFF", right.Text);
        Assert.Equal(1, left.CompletedToolCalls);
        Assert.Equal(1, right.CompletedToolCalls);
        Assert.Equal(1200, left.TotalTokens);
        Assert.Equal(2400, right.TotalTokens);

        Assert.Contains(capturedRequests, r => r.ContextEngineEnabledOverride == true);
        Assert.Contains(capturedRequests, r => r.ContextEngineEnabledOverride == false);
        Assert.All(capturedRequests, r =>
        {
            Assert.True(r.PlanMode);
            Assert.True(r.ReviewOnly);
            Assert.True(r.SelectionPinned);
            Assert.False(r.AllowHandOff);
            Assert.Equal(req.Prompt, r.UserMessage);
        });

        var md = session.ToMarkdownReport();
        Assert.Contains("Context Engine test · ON vs. OFF", md);
        Assert.Contains("1,200", md);
        Assert.Contains("2,400", md);
    }

    [Fact]
    public async Task SideBySideSession_NativeRoutesStayReadOnly_AndIncompleteStreamsFail()
    {
        var request = new SideBySideComparisonRequest(SideBySideComparisonMode.ModelVersus, "Inspect README.md",
            new("Codex", "codex", null, null), new("Gemini", "gemini-cli", null, null));
        var orchestrator = new IncompleteOrchestrator();
        using var session = new SideBySideComparisonSession(request);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Changed += () => { if (!session.IsRunning) done.TrySetResult(); };

        session.Start(orchestrator, new CodingWorkspace { RepositoryRoot = _root }, null, false);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var (left, right) = session.Snapshot();
        Assert.Equal(SideBySidePaneStatus.Failed, left.Status);
        Assert.Equal(SideBySidePaneStatus.Failed, right.Status);
        Assert.Equal(2, orchestrator.Requests.Count);
        Assert.All(orchestrator.Requests, pane => Assert.True(pane.PlanMode && pane.ReviewOnly));
    }

    private sealed class IncompleteOrchestrator : ICodingTurnOrchestrator
    {
        public ConcurrentBag<CodingTurnRequest> Requests { get; } = [];
        public IReadOnlyList<CodingLane> Lanes => SampleLanes;
        public CodingLane? ResolveLane(string? name) => SampleLanes.FirstOrDefault(l => l.Name == name);

        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Requests.Add(request);
            await Task.Yield();
            yield return new TextChunk(request.ConversationId, "Partial output");
        }
    }

    [Fact]
    public async Task CodingContextTurnOverrides_IsolatesConcurrentOnAndOffTurnsInSameProcess()
    {
        var docPath = Path.Combine(_root, "docs", "policy.md");
        Directory.CreateDirectory(Path.GetDirectoryName(docPath)!);
        await File.WriteAllTextAsync(docPath, "# Policy\nAlways use `SwarmKnowledgeTest_` prefix for test SQL runs.", Encoding.UTF8);

        var overrides = new CodingContextTurnOverrides();
        var options = Options.Create(new CodingOptions { RepositoryRoot = _root });
        var engine = new CodingContextPackEngine(new CodingMarkdownCache(), options);
        var injector = new CodingContextEngineInjector(engine, options, turnOverrides: overrides);

        using var onScope = overrides.Enter("split-on", enabled: true);
        using var offScope = overrides.Enter("split-off", enabled: false);

        var onTask = injector.BuildAsync(new ContextInjectionRequest("split-on", "What SQL test prefix is required?", Guid.NewGuid(), WorkspaceRoot: _root));
        var offTask = injector.BuildAsync(new ContextInjectionRequest("split-off", "What SQL test prefix is required?", Guid.NewGuid(), WorkspaceRoot: _root));
        var results = await Task.WhenAll(onTask, offTask);

        Assert.NotNull(results[0]);
        Assert.Contains("SwarmKnowledgeTest_", results[0], StringComparison.Ordinal);
        Assert.Null(results[1]);
    }

    [Fact]
    public void BuildContinuation_SupportsLeftRightAndCombine_AndGuardsEmptyPanes()
    {
        var now = DateTimeOffset.UtcNow;
        var left = new SideBySidePaneSnapshot(
            Label: "claude (claude-opus-4-6)",
            LaneName: "claude-tools",
            ModelDisplay: "claude-tools (claude-opus-4-6)",
            ContextEngineEnabled: true,
            Status: SideBySidePaneStatus.Completed,
            Elapsed: TimeSpan.FromSeconds(5.8),
            Text: "Use UNIQUE(invoice_id) before calling the gateway.",
            InputTokens: 1800,
            OutputTokens: 610,
            ContextSourceCount: 4,
            ErrorMessage: null,
            Notice: null,
            Tools: [],
            ModelOverride: "claude-opus-4-6");
        var right = new SideBySidePaneSnapshot(
            Label: "codex (gpt-5.4)",
            LaneName: "codex-tools",
            ModelDisplay: "codex-tools (gpt-5.4)",
            ContextEngineEnabled: true,
            Status: SideBySidePaneStatus.Completed,
            Elapsed: TimeSpan.FromSeconds(6.4),
            Text: "Also replace the 15-minute in-memory TTL with a durable key.",
            InputTokens: 2100,
            OutputTokens: 880,
            ContextSourceCount: 4,
            ErrorMessage: null,
            Notice: null,
            Tools: []); // intentionally null ModelOverride to test ModelDisplay extraction fallback

        var record = new SideBySideComparisonRecord(
            "cmp99",
            SideBySideComparisonMode.ModelVersus,
            "Fix webhook double-charge",
            now.AddSeconds(-7),
            now,
            left,
            right);

        Assert.True(record.CanContinue(SideBySideContinueChoice.Left));
        Assert.True(record.CanContinue(SideBySideContinueChoice.Right));
        Assert.True(record.CanContinue(SideBySideContinueChoice.Combine));

        var leftPlan = record.BuildContinuation(SideBySideContinueChoice.Left);
        Assert.Equal("claude-tools", leftPlan.TargetLaneName);
        Assert.Equal("claude-opus-4-6", leftPlan.TargetModelOverride);
        Assert.Contains("Fix webhook double-charge", leftPlan.Prompt, StringComparison.Ordinal);
        Assert.Contains("UNIQUE(invoice_id)", leftPlan.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("15-minute in-memory TTL", leftPlan.Prompt, StringComparison.Ordinal);

        var rightPlan = record.BuildContinuation(SideBySideContinueChoice.Right);
        Assert.Equal("codex-tools", rightPlan.TargetLaneName);
        Assert.Equal("gpt-5.4", rightPlan.TargetModelOverride);
        Assert.Contains("15-minute in-memory TTL", rightPlan.Prompt, StringComparison.Ordinal);

        var combinePlan = record.BuildContinuation(SideBySideContinueChoice.Combine);
        Assert.Null(combinePlan.TargetLaneName);
        Assert.Null(combinePlan.TargetModelOverride);
        Assert.Contains("UNIQUE(invoice_id)", combinePlan.Prompt, StringComparison.Ordinal);
        Assert.Contains("15-minute in-memory TTL", combinePlan.Prompt, StringComparison.Ordinal);

        var failedRightRecord = record with
        {
            Right = right with { Status = SideBySidePaneStatus.Failed, Text = "", ErrorMessage = "timeout" }
        };
        Assert.True(failedRightRecord.CanContinue(SideBySideContinueChoice.Left));
        Assert.False(failedRightRecord.CanContinue(SideBySideContinueChoice.Right));
        Assert.False(failedRightRecord.CanContinue(SideBySideContinueChoice.Combine));
        Assert.Throws<InvalidOperationException>(() => failedRightRecord.BuildContinuation(SideBySideContinueChoice.Combine));

        var hugeRecord = record with
        {
            Left = left with { Text = new string('x', SideBySideComparisonRecord.MaxContinuationAnswerChars + 250) }
        };
        var boundedPlan = hugeRecord.BuildContinuation(SideBySideContinueChoice.Left);
        Assert.Contains("[truncated]", boundedPlan.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void ComparisonRecord_ImplementAction_BlindReveal_AndWinSummary_WorkAcrossModes()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.True(SideBySideComparisonParser.TryParseSlashCommand(
            SideBySideComparisonParser.ContextEngineCommandName, "--blind fix retry cap", SampleLanes, "codex-tools", "gpt-5.4", out var blindCe, out var ceErr));
        Assert.Null(ceErr);
        Assert.True(blindCe!.BlindMode);
        Assert.Equal("fix retry cap", blindCe.Prompt);

        Assert.True(SideBySideComparisonParser.TryParseSlashCommand(
            "versus", "--blind gemini-cli vs codex: refactor cache", SampleLanes, "codex-tools", null, out var blindVs, out var vsErr));
        Assert.Null(vsErr);
        Assert.True(blindVs!.BlindMode);
        Assert.Equal("refactor cache", blindVs.Prompt);

        var left = new SideBySidePaneSnapshot("Context Engine ON", "codex-tools", "codex-tools (gpt-5.4)", true, SideBySidePaneStatus.Completed, TimeSpan.FromSeconds(8), "Use Math.Min(exp, 5).", 1000, 200, 4, null, null, [], "gpt-5.4");
        var right = new SideBySidePaneSnapshot("Context Engine OFF", "codex-tools", "codex-tools (gpt-5.4)", false, SideBySidePaneStatus.Completed, TimeSpan.FromSeconds(14), "Loop and double delay.", 2400, 400, 0, null, null, [], "gpt-5.4");
        var blindRecord = new SideBySideComparisonRecord("blind-1", SideBySideComparisonMode.ContextEngineAb, "fix retry cap", now, now, left, right, BlindMode: true, LabelsRevealed: false);

        Assert.True(blindRecord.LabelsHidden);
        var blindMarkdown = blindRecord.ToMarkdownReport();
        Assert.Contains("Option A", blindMarkdown, StringComparison.Ordinal);
        Assert.Contains("Option B", blindMarkdown, StringComparison.Ordinal);
        Assert.DoesNotContain("codex-tools", blindMarkdown, StringComparison.Ordinal);
        Assert.DoesNotContain("Context Engine ON", blindMarkdown, StringComparison.Ordinal);

        using var swappedSession = new SideBySideComparisonSession(blindCe!, swapBlindSides: true);
        Assert.False(swappedSession.Request.Left.ContextEngineEnabled);
        Assert.True(swappedSession.Request.Right.ContextEngineEnabled);
        Assert.True(swappedSession.LabelsHidden);
        swappedSession.RevealLabels();
        Assert.False(swappedSession.LabelsHidden);
        Assert.Contains("Context Engine OFF", swappedSession.ToMarkdownReport(), StringComparison.Ordinal);
        var winEntry = SideBySideWinEntry.FromRecord(blindRecord, SideBySideContinueChoice.Left, SideBySideContinueAction.Implement);
        Assert.True(winEntry.DecidedWhileBlind);

        var decided = blindRecord.WithWinner(SideBySideContinueChoice.Left, SideBySideContinueAction.Implement);
        Assert.False(decided.LabelsHidden);
        Assert.Equal(SideBySideContinueChoice.Left, decided.SelectedWinner);
        Assert.Equal(SideBySideContinueAction.Implement, decided.SelectedAction);
        Assert.Contains("Implemented", decided.WinnerSummaryLabel);

        var implPlan = decided.BuildContinuation(SideBySideContinueChoice.Left, SideBySideContinueAction.Implement);
        Assert.Equal(SideBySideContinueAction.Implement, implPlan.Action);
        Assert.Contains("Implement this selected solution directly", implPlan.Prompt, StringComparison.Ordinal);

        var combineImpl = decided.BuildContinuation(SideBySideContinueChoice.Combine, SideBySideContinueAction.Implement);
        Assert.Equal(SideBySideContinueAction.Implement, combineImpl.Action);
        Assert.Contains("implement the unified solution directly", combineImpl.Prompt, StringComparison.Ordinal);

        var vsWin = new SideBySideWinEntry("vs-1", now, SideBySideComparisonMode.ModelVersus, false, false, "codex-tools (gpt-5.4)", "gemini-tools (gemini-cli:default)", true, true, SideBySideContinueChoice.Left, SideBySideContinueAction.Implement, 10, 12, 2, 3, 1200, 1800);
        var summary = SideBySideWinSummary.Summarize([winEntry, winEntry with { RecordedUtc = now.AddSeconds(5) }, vsWin]);
        Assert.Equal(2, summary.TotalPicks);
        Assert.Equal(1, summary.BlindPicks);
        Assert.Equal(1, summary.ContextEngineOnWins);
        Assert.Equal(0, summary.ContextEngineOffWins);
        Assert.Contains("Context Engine ON 1–0 OFF", summary.FormatBriefLine());
        Assert.Contains("1 blind", summary.FormatBriefLine());
    }

    private sealed class ConcurrentFakeOrchestrator(
        CountdownEvent bothStarted,
        ConcurrentBag<CodingTurnRequest> captured) : ICodingTurnOrchestrator
    {
        public IReadOnlyList<CodingLane> Lanes => SampleLanes;
        public CodingLane? ResolveLane(string? name) => SampleLanes.FirstOrDefault(l => l.Name == name);

        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            captured.Add(request);
            bothStarted.Signal();
            bothStarted.Wait(TimeSpan.FromSeconds(3), ct);

            var turnId = "turn-" + request.ConversationId;
            var isOn = request.ContextEngineEnabledOverride == true;
            yield return new CodingLaneSelected(turnId, new("codex-tools", "CodexCli", "codex-cli:gpt-5.6-terra"), 1);
            yield return new ToolCallStarted(turnId, "call-1", "fs.read_file", new System.Text.Json.Nodes.JsonObject { ["path"] = "README.md" });
            await Task.Delay(10, ct);
            yield return new ToolCallCompleted(turnId, "call-1", "fs.read_file", "ok", false, TimeSpan.FromMilliseconds(10));
            yield return new TextChunk(turnId, isOn ? "Answer with Context Engine ON." : "Answer with Context Engine OFF.");
            yield return new TurnUsageReported(turnId, "CodexCli", "codex-cli:gpt-5.6-terra", isOn ? 1000 : 2000, isOn ? 200 : 400);
            yield return new TurnCompleted(turnId, isOn ? "Answer with Context Engine ON." : "Answer with Context Engine OFF.", TimeSpan.FromMilliseconds(20));
        }
    }
}
