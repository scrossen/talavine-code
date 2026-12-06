using System.Runtime.CompilerServices;
using Bunit;
using SwarmCode.App.Components.Chat;
using SwarmCode.App.Components.Shared;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding;
using SwarmCore.Coding.Comparison;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Routing;

namespace SwarmCode.App.Tests;

public sealed class SideBySidePanelTests : BunitContext
{
    private static IReadOnlyList<CodingLane> SampleLanes =>
    [
        new("codex", "CodexNative", "codex-cli:gpt-5.6-terra") { Priority = 1 },
        new("gemini-cli", "GeminiCliNative", "gemini-cli:default") { Priority = 2 },
        new("codex-tools", "CodexCli", "codex-cli:gpt-5.6-terra") { Priority = 3 },
        new("gemini-tools", "GeminiCli", "gemini-cli:default") { Priority = 4 }
    ];

    [Fact]
    public async Task SideBySidePanel_StreamsBothPanes_ShowsBadgesToolsAndSummaryFooter()
    {
        var req = SideBySideComparisonParser.CreateContextEngineAbRequest(
            "How does the context engine work?",
            SampleLanes,
            "codex-tools",
            "codex-cli:gpt-5.6-terra");

        using var session = new SideBySideComparisonSession(req);
        var orchestrator = new FakeOrchestrator();
        var workspace = new CodingWorkspace { RepositoryRoot = Path.GetTempPath() };
        session.Start(orchestrator, workspace, permissions: null, localInferenceOnly: false);

        var cut = Render<SideBySidePanel>(p => p.Add(c => c.Comparison, session));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(2, cut.FindAll(".sess-split__pane").Count);
            Assert.Contains("Context Engine test · ON vs. OFF", cut.Markup);
            Assert.Contains("Left: Context Engine ON", cut.Markup);
            Assert.Contains("Right: Context Engine OFF", cut.Markup);
            Assert.Contains("Context Engine: ON", cut.Markup);
            Assert.Contains("Context Engine: OFF", cut.Markup);
            Assert.Contains("Answer with context engine ON.", cut.Markup);
            Assert.Contains("Answer with context engine OFF.", cut.Markup);
            Assert.Contains("context.search", cut.Markup);
            Assert.Contains("Comparison summary", cut.Markup);
            Assert.Contains("1,200", cut.Markup);
            Assert.Contains("3,000", cut.Markup);
        }, TimeSpan.FromSeconds(5));

        await Task.CompletedTask;
    }

    [Fact]
    public async Task SideBySideDialog_SubmitsModelVersusRequestWithSelectedLanes()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        SideBySideComparisonRequest? submitted = null;
        var cut = Render<SideBySideDialog>(p => p
            .Add(c => c.Lanes, SampleLanes)
            .Add(c => c.CurrentLane, "codex")
            .Add(c => c.DefaultContextEngineEnabled, true)
            .Add(c => c.OnStartComparison, req => { submitted = req; }));

        await cut.InvokeAsync(() => cut.Instance.Open("how does the context engine work?"));

        Assert.Contains("Side-by-side comparison", cut.Markup);
        Assert.Contains("Both sides use identical settings", cut.Markup);
        Assert.Empty(cut.FindAll(".sess-split-dialog__sides input[type='checkbox']"));
        Assert.NotNull(cut.Find("#sbs-blind-mode"));
        cut.Find("#sbs-left-lane").Change("gemini-tools");
        cut.Find("#sbs-right-lane").Change("codex-tools");
        cut.Find("button.sess-btn--primary").Click();

        Assert.NotNull(submitted);
        Assert.Equal(SideBySideComparisonMode.ModelVersus, submitted!.Mode);
        Assert.Equal("gemini-tools", submitted.Left.LaneName);
        Assert.Equal("codex-tools", submitted.Right.LaneName);
        Assert.True(submitted.Left.ContextEngineEnabled);
        Assert.True(submitted.Right.ContextEngineEnabled);
        Assert.Equal("how does the context engine work?", submitted.Prompt);
    }

    [Fact]
    public async Task CrystalDialogValidatesMarkdownFileAndPreservesModelAndQuestion()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        SideBySideComparisonRequest? submitted = null;
        var cut = Render<SideBySideDialog>(p => p.Add(c => c.Lanes, SampleLanes)
            .Add(c => c.OnStartComparison, request => { submitted = request; }));
        await cut.InvokeAsync(() => cut.Instance.Open("What is the window?", SideBySideComparisonMode.MarkdownCrystal));
        cut.Find("button.sess-btn--primary").Click();
        Assert.Contains("workspace .md", cut.Find("[role=alert]").TextContent);
        Assert.Null(submitted);
        cut.Find("#sbs-single-lane").Change("codex-tools");
        cut.Find("#sbs-single-model").Input("chosen-model");
        cut.Find("#sbs-markdown").Input("docs/field notes.md");
        cut.Find("button.sess-btn--primary").Click();
        Assert.Equal("docs/field notes.md", submitted!.MarkdownFile);
        Assert.Equal("What is the window?", submitted.Prompt);
        Assert.Equal("chosen-model", submitted.Left.ModelOverride);
        Assert.Equal(submitted.Left.ModelOverride, submitted.Right.ModelOverride);
        Assert.True(submitted.Left.UseCrystal);
        Assert.False(submitted.Right.UseCrystal);
    }

    [Fact]
    public async Task SideBySideDialog_CanCompareTwoModelsOnOneRoute()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        SideBySideComparisonRequest? submitted = null;
        var cut = Render<SideBySideDialog>(p => p
            .Add(c => c.Lanes, SampleLanes)
            .Add(c => c.CurrentLane, "codex")
            .Add(c => c.CurrentModel, "codex-cli:gpt-5.6-luna")
            .Add(c => c.OnStartComparison, request => { submitted = request; }));

        await cut.InvokeAsync(() => cut.Instance.Open("Compare a simple example", SideBySideComparisonMode.ModelVersus));
        cut.Find("#sbs-right-lane").Change("codex-tools");
        cut.Find("#sbs-right-model").Input("codex-cli:gpt-5.6-sol");
        cut.Find("button.sess-btn--primary").Click();

        Assert.NotNull(submitted);
        Assert.Equal("codex-tools", submitted.Left.LaneName);
        Assert.Equal("codex-tools", submitted.Right.LaneName);
        Assert.Equal("codex-cli:gpt-5.6-luna", submitted.Left.ModelOverride);
        Assert.Equal("codex-cli:gpt-5.6-sol", submitted.Right.ModelOverride);
        Assert.Equal(submitted.Left.ContextEngineEnabled, submitted.Right.ContextEngineEnabled);
    }

    [Fact]
    public void SideBySidePanel_ModelVersusShowsSharedContextEngineStateClearly()
    {
        var req = new SideBySideComparisonRequest(
            SideBySideComparisonMode.ModelVersus,
            "Explain locking",
            new("gemini-tools (gemini-cli:default)", "gemini-tools", "gemini-cli:default", ContextEngineEnabled: true),
            new("codex-tools (codex-cli:gpt-5.6-terra)", "codex-tools", "codex-cli:gpt-5.6-terra", ContextEngineEnabled: true));
        using var session = new SideBySideComparisonSession(req);

        var cut = Render<SideBySidePanel>(p => p
            .Add(c => c.Comparison, session)
            .Add(c => c.DefaultContextEngineEnabled, true));

        Assert.Contains("Model vs. Model", cut.Markup);
        Assert.Contains("Same settings · Context Engine: ON", cut.Markup);
        Assert.Equal(2, cut.FindAll(".sess-split__pane .sess-split__badge--ce-on").Count);
        Assert.DoesNotContain("Context Engine: OFF", cut.Markup);
    }

    [Fact]
    public void SideBySideResultsDialog_DisplaysBothFullPanelsAndRunStatistics_AndCloses()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var now = DateTimeOffset.UtcNow;
        var record = new SideBySideComparisonRecord(
            Id: "cmp123456789",
            Mode: SideBySideComparisonMode.ContextEngineAb,
            Prompt: "How does the context engine work and how would you improve it?",
            StartedUtc: now.AddSeconds(-25),
            CompletedUtc: now,
            Left: new SideBySidePaneSnapshot(
                Label: "Context Engine ON · codex-cli:gpt-5.6-luna",
                LaneName: "codex-tools",
                ModelDisplay: "codex-tools (codex-cli:gpt-5.6-luna)",
                ContextEngineEnabled: true,
                Status: SideBySidePaneStatus.Completed,
                Elapsed: TimeSpan.FromSeconds(12.4),
                Text: "### Architecture\nContext Engine fuses markdown, skills, and chats.",
                InputTokens: 900,
                OutputTokens: 300,
                ContextSourceCount: 6,
                ErrorMessage: null,
                Notice: null,
                Tools: [new SideBySideToolItem("t1", "context.search", "query=context engine", false, true, now.AddSeconds(-20), now.AddSeconds(-19))]),
            Right: new SideBySidePaneSnapshot(
                Label: "Context Engine OFF · codex-cli:gpt-5.6-luna",
                LaneName: "codex-tools",
                ModelDisplay: "codex-tools (codex-cli:gpt-5.6-luna)",
                ContextEngineEnabled: false,
                Status: SideBySidePaneStatus.Completed,
                Elapsed: TimeSpan.FromSeconds(24.8),
                Text: "### Manual Search\nHad to grep through many files manually.",
                InputTokens: 2400,
                OutputTokens: 600,
                ContextSourceCount: 0,
                ErrorMessage: null,
                Notice: null,
                Tools:
                [
                    new SideBySideToolItem("r1", "code.grep", "ContextPackEngine", false, true, now.AddSeconds(-22), now.AddSeconds(-21)),
                    new SideBySideToolItem("r2", "fs.read_file", "CodingContextPackEngine.cs", false, true, now.AddSeconds(-20), now.AddSeconds(-18))
                ]));

        var closed = false;
        var cut = Render<SideBySideResultsDialog>(p => p
            .Add(c => c.Record, record)
            .Add(c => c.OnClose, () => { closed = true; }));

        Assert.Contains("Side-by-side results &amp; statistics", cut.Markup);
        Assert.Contains("Context Engine test · ON vs. OFF", cut.Markup);
        Assert.Contains("How does the context engine work and how would you improve it?", cut.Markup);
        Assert.Contains("12.4s", cut.Markup);
        Assert.Contains("24.8s", cut.Markup);
        Assert.Contains("1,200 (900 in · 300 out)", cut.Markup);
        Assert.Contains("3,000 (2,400 in · 600 out)", cut.Markup);
        Assert.Contains("-60.0%", cut.Markup);
        Assert.Contains("Context Engine fuses markdown, skills, and chats.", cut.Markup);
        Assert.Contains("Had to grep through many files manually.", cut.Markup);
        Assert.Contains("context.search", cut.Markup);
        Assert.Contains("code.grep", cut.Markup);
        Assert.Equal(2, cut.FindAll(".sess-sbs-results__grid .sess-split__pane").Count);

        cut.Find("button.sess-btn--primary").Click();
        Assert.True(closed);
    }

    [Fact]
    public async Task SideBySidePanel_ExposesContinueButtonsAfterCompletion_AndInvokesChoice()
    {
        var req = SideBySideComparisonParser.CreateContextEngineAbRequest(
            "How does the context engine work?",
            SampleLanes,
            "codex-tools",
            "codex-cli:gpt-5.6-terra");

        using var session = new SideBySideComparisonSession(req);
        session.Start(new FakeOrchestrator(), new CodingWorkspace { RepositoryRoot = Path.GetTempPath() }, permissions: null, localInferenceOnly: false);

        var choices = new List<SideBySideContinueChoice>();
        var cut = Render<SideBySidePanel>(p => p
            .Add(c => c.Comparison, session)
            .Add(c => c.CanContinue, true)
            .Add(c => c.OnContinue, choice => { choices.Add(choice); }));

        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(cut.Find("button[data-sbs-continue='left']"));
            Assert.NotNull(cut.Find("button[data-sbs-continue='right']"));
            Assert.NotNull(cut.Find("button[data-sbs-continue='combine']"));
        }, TimeSpan.FromSeconds(5));

        await cut.Find("button[data-sbs-continue='left']").ClickAsync(new());
        await cut.Find("button[data-sbs-continue='right']").ClickAsync(new());
        await cut.Find("button[data-sbs-continue='combine']").ClickAsync(new());

        Assert.Equal([SideBySideContinueChoice.Left, SideBySideContinueChoice.Right, SideBySideContinueChoice.Combine], choices);
        await Task.CompletedTask;
    }

    [Fact]
    public void SideBySideResultsDialog_DisablesUnavailableContinueChoices_AndInvokesSelectedChoice()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var now = DateTimeOffset.UtcNow;
        var record = new SideBySideComparisonRecord(
            "cmp-partial",
            SideBySideComparisonMode.ModelVersus,
            "Compare routes",
            now.AddSeconds(-10),
            now,
            new SideBySidePaneSnapshot("claude", "claude-tools", "claude-tools (claude-opus-4-6)", true, SideBySidePaneStatus.Completed, TimeSpan.FromSeconds(5), "Left solution", 500, 200, 3, null, null, [], "claude-opus-4-6"),
            new SideBySidePaneSnapshot("codex", "codex-tools", "codex-tools (gpt-5.4)", true, SideBySidePaneStatus.Failed, TimeSpan.FromSeconds(4), "", 0, 0, null, "Timed out", null, [], "gpt-5.4"));

        (SideBySideComparisonRecord Record, SideBySideContinueChoice Choice)? chosen = null;
        var cut = Render<SideBySideResultsDialog>(p => p
            .Add(c => c.Record, record)
            .Add(c => c.CanContinue, true)
            .Add(c => c.OnContinue, args => { chosen = args; }));

        var leftBtn = cut.Find("button[data-sbs-continue='left']");
        var rightBtn = cut.Find("button[data-sbs-continue='right']");
        var combineBtn = cut.Find("button[data-sbs-continue='combine']");

        Assert.False(leftBtn.HasAttribute("disabled"));
        Assert.True(rightBtn.HasAttribute("disabled"));
        Assert.True(combineBtn.HasAttribute("disabled"));

        leftBtn.Click();
        Assert.NotNull(chosen);
        Assert.Equal("cmp-partial", chosen!.Value.Record.Id);
        Assert.Equal(SideBySideContinueChoice.Left, chosen.Value.Choice);
    }

    [Fact]
    public void SideBySideComparisonEntry_PersistsInTranscriptJournalAndUpsertsById()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "swarmcode-sbs-journal-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new SwarmCode.Hosting.SwarmCodeDataPaths(tempRoot);
            var journal = new SwarmCode.Hosting.FileTranscriptJournal(paths);
            var now = DateTimeOffset.UtcNow;

            var initial = new SideBySideComparisonRecord(
                "abc123",
                SideBySideComparisonMode.ModelVersus,
                "Compare gemini-cli and codex",
                now,
                now,
                new SideBySidePaneSnapshot("gemini-tools", "gemini-tools", "gemini-tools (gemini-cli:default)", true, SideBySidePaneStatus.Running, TimeSpan.FromSeconds(5), "Partial left", 0, 0, null, null, null, []),
                new SideBySidePaneSnapshot("codex-tools", "codex-tools", "codex-tools (codex-cli:gpt-5.6-luna)", true, SideBySidePaneStatus.Running, TimeSpan.FromSeconds(5), "Partial right", 0, 0, null, null, null, []));

            var final = initial with
            {
                CompletedUtc = now.AddSeconds(15),
                Left = initial.Left with { Status = SideBySidePaneStatus.Completed, Elapsed = TimeSpan.FromSeconds(11.2), Text = "Full Gemini answer.", InputTokens = 800, OutputTokens = 400, ContextSourceCount = 4 },
                Right = initial.Right with { Status = SideBySidePaneStatus.Completed, Elapsed = TimeSpan.FromSeconds(14.5), Text = "Full Codex answer.", InputTokens = 1000, OutputTokens = 500, ContextSourceCount = 4 }
            };

            journal.Append("conv-1", new SwarmCode.Hosting.SideBySideComparisonEntry { Id = "sbs-abc123", AtUtc = now.UtcDateTime, Comparison = initial });
            journal.Append("conv-1", new SwarmCode.Hosting.SideBySideComparisonEntry { Id = "sbs-abc123", AtUtc = now.UtcDateTime, Comparison = final });

            var loaded = journal.Load("conv-1");
            var entry = Assert.Single(loaded.Entries.OfType<SwarmCode.Hosting.SideBySideComparisonEntry>());
            Assert.Equal("Full Gemini answer.", entry.Comparison.Left.Text);
            Assert.Equal("Full Codex answer.", entry.Comparison.Right.Text);
            Assert.Equal(1200, entry.Comparison.Left.TotalTokens);
            Assert.Equal(1500, entry.Comparison.Right.TotalTokens);
            Assert.Equal(4, entry.Comparison.Left.ContextSourceCount);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SideBySidePanel_BlindMode_MasksLabelsUntilRevealed_AndInvokesImplement()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var req = SideBySideComparisonParser.CreateContextEngineAbRequest(
            "Fix the retry cap", SampleLanes, "codex-tools", "codex-cli:gpt-5.6-terra") with { BlindMode = true };

        using var session = new SideBySideComparisonSession(req);
        var workspace = new CodingWorkspace { RepositoryRoot = Path.GetTempPath() };
        session.Start(new FakeOrchestrator(), workspace, permissions: null, localInferenceOnly: false);

        var implemented = new List<SideBySideContinueChoice>();
        var cut = Render<SideBySidePanel>(p => p
            .Add(c => c.Comparison, session)
            .Add(c => c.CanContinue, true)
            .Add(c => c.OnImplement, choice => { implemented.Add(choice); }));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Blind mode", cut.Markup);
            Assert.Contains("Option A", cut.Markup);
            Assert.Contains("Option B", cut.Markup);
            Assert.DoesNotContain("Context Engine: ON", cut.Markup);
            Assert.NotNull(cut.Find("button[data-sbs-implement='left']"));
        }, TimeSpan.FromSeconds(5));

        await cut.Find("button[data-sbs-implement='left']").ClickAsync(new());
        Assert.Equal([SideBySideContinueChoice.Left], implemented);

        await cut.Find("button[data-sbs-reveal]").ClickAsync(new());
        Assert.Contains("Context Engine: ON", cut.Markup);
        Assert.Contains("Context Engine: OFF", cut.Markup);
        await Task.CompletedTask;
    }

    [Fact]
    public void SideBySideResultsDialog_ShowsWinnerBadge_InvokesImplement_AndPersistsWinStore()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var now = DateTimeOffset.UtcNow;
        var record = new SideBySideComparisonRecord(
            "cmp-win",
            SideBySideComparisonMode.ContextEngineAb,
            "Fix retry policy",
            now.AddSeconds(-15),
            now,
            new SideBySidePaneSnapshot("Context Engine ON", "codex-tools", "codex-tools (gpt-5.4)", true, SideBySidePaneStatus.Completed, TimeSpan.FromSeconds(6), "ON answer", 900, 200, 4, null, null, [], "gpt-5.4"),
            new SideBySidePaneSnapshot("Context Engine OFF", "codex-tools", "codex-tools (gpt-5.4)", false, SideBySidePaneStatus.Completed, TimeSpan.FromSeconds(11), "OFF answer", 2000, 300, 0, null, null, [], "gpt-5.4"))
            .WithWinner(SideBySideContinueChoice.Left, SideBySideContinueAction.Implement);

        (SideBySideComparisonRecord Record, SideBySideContinueChoice Choice)? impl = null;
        var cut = Render<SideBySideResultsDialog>(p => p
            .Add(c => c.Record, record)
            .Add(c => c.CanContinue, true)
            .Add(c => c.OnImplement, args => { impl = args; }));

        Assert.Contains("Winner", cut.Markup);
        Assert.Contains("Implemented", cut.Markup);
        cut.Find("button[data-sbs-implement='right']").Click();
        Assert.NotNull(impl);
        Assert.Equal(SideBySideContinueChoice.Right, impl!.Value.Choice);

        var tempRoot = Path.Combine(Path.GetTempPath(), "swarmcode-sbs-wins-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SwarmCode.Hosting.Comparison.FileSideBySideWinStore(new SwarmCode.Hosting.SwarmCodeDataPaths(tempRoot));
            store.Record(SideBySideWinEntry.FromRecord(record, SideBySideContinueChoice.Left, SideBySideContinueAction.Implement));
            var summary = store.ReadSummary();
            Assert.Equal(1, summary.TotalPicks);
            Assert.Equal(1, summary.ContextEngineOnWins);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class FakeOrchestrator : ICodingTurnOrchestrator
    {
        public IReadOnlyList<CodingLane> Lanes => SampleLanes;
        public CodingLane? ResolveLane(string? name) => SampleLanes.FirstOrDefault(l => l.Name == name);

        public async IAsyncEnumerable<TurnEvent> RunAsync(
            CodingTurnRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var turnId = "turn-" + request.ConversationId;
            var on = request.ContextEngineEnabledOverride == true;
            yield return new CodingLaneSelected(turnId, new("codex-tools", "CodexCli", "codex-cli:gpt-5.6-terra"), 1);
            yield return new ToolCallStarted(turnId, "c1", on ? "context.search" : "fs.grep", new System.Text.Json.Nodes.JsonObject());
            await Task.Delay(10, ct);
            yield return new ToolCallCompleted(turnId, "c1", on ? "context.search" : "fs.grep", "ok", false, TimeSpan.FromMilliseconds(10));
            yield return new TextChunk(turnId, on ? "Answer with context engine ON." : "Answer with context engine OFF.");
            yield return new TurnUsageReported(turnId, "CodexCli", request.ModelOverride ?? "codex-cli:gpt-5.6-terra", on ? 1000 : 2500, on ? 200 : 500);
            yield return new TurnCompleted(turnId, on ? "Answer with context engine ON." : "Answer with context engine OFF.", TimeSpan.FromMilliseconds(20));
        }
    }
}
