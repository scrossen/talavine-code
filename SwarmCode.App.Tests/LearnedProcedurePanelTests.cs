using Bunit;
using SwarmCode.App.Components.Chat;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Procedures;

namespace SwarmCode.App.Tests;

public sealed class LearnedProcedurePanelTests : BunitContext
{
    [Fact]
    public void RendersEmptyStateAndInvokesSaveFromWorkingSet_AndPreservesInputUntilSuccess()
    {
        string? savedName = null;
        var closed = false;
        var cut = Render<LearnedProcedurePanel>(p => p
            .Add(x => x.Procedures, [])
            .Add(x => x.CanSaveCandidate, true)
            .Add(x => x.ErrorMessage, "Try again.")
            .Add(x => x.OnSave, name => savedName = name)
            .Add(x => x.OnClose, () => closed = true));

        Assert.Contains("No saved procedures", cut.Markup);
        Assert.Contains("Try again.", cut.Markup);
        var saveBtn = cut.Find("button[data-proc-save]");
        Assert.True(saveBtn.HasAttribute("disabled"));

        cut.Find("#proc-save-name").Input("context-tests");
        cut.Find("button[data-proc-save]").Click();
        Assert.Equal("context-tests", savedName);
        // Input is preserved until a successful save revision arrives
        Assert.Equal("context-tests", cut.Find("#proc-save-name").GetAttribute("value"));

        cut.Find("button[aria-label='Close procedures panel']").Click();
        Assert.True(closed);
    }

    [Fact]
    public void RendersSavedProceduresWithParams_ZeroTokensBadge_Stop_Repair_AndSafeRollback()
    {
        var rev1 = Guid.NewGuid();
        var rev2 = Guid.NewGuid();
        var revInspection = Guid.NewGuid();
        (string Slug, IReadOnlyDictionary<string, string>? Parameters)? replayArgs = null;
        string? repairPromptSent = null;
        var stopped = false;
        (string Slug, long ExpectedVersion, Guid TargetRevisionId)? rollbackArgs = null;

        var proc = new CodingSavedProcedureSummary(
            Slug: "context-tests",
            Name: "Context Tests",
            Description: "Runs context engine tests",
            Version: 3,
            ActiveRevisionId: rev2,
            ActiveSteps: [new CodingProcedureStepSpec("dotnet test SwarmCore.Coding.Tests --filter {{suite}}")],
            DefaultParameters: new Dictionary<string, string> { ["suite"] = "Smoke" },
            LastVerifiedAt: DateTimeOffset.UtcNow,
            Revisions:
            [
                new CodingSavedProcedureRevision(rev2, rev1, AgentProcedureRevisionState.Active, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, 1),
                new CodingSavedProcedureRevision(revInspection, rev1, AgentProcedureRevisionState.Rejected, DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddMinutes(-2), "outcome_inspected", StepCount: 0),
                new CodingSavedProcedureRevision(rev1, null, AgentProcedureRevisionState.Superseded, DateTimeOffset.UtcNow.AddMinutes(-10), DateTimeOffset.UtcNow.AddMinutes(-10), null, 1)
            ]);

        var passResult = new CodingProcedureReplayResult(
            "context-tests", "Context Tests", 3, rev2, IsReplay: true, Passed: true, NeedsRepair: false,
            "Replayed 'Context Tests' (1 step(s)) in 1.2s with 0 LLM tokens.", TimeSpan.FromSeconds(1.2),
            [new CodingProcedureStepOutcome("dotnet test SwarmCore.Coding.Tests --filter Billing", null, 0, false, "Passed", TimeSpan.FromSeconds(1.2), true)]);

        var cut = Render<LearnedProcedurePanel>(p => p
            .Add(x => x.Procedures, [proc])
            .Add(x => x.LastResult, passResult)
            .Add(x => x.OnReplay, args => replayArgs = args)
            .Add(x => x.OnRollback, args => rollbackArgs = args)
            .Add(x => x.OnRepairWithAi, prompt => repairPromptSent = prompt));

        Assert.Contains("0 LLM tokens", cut.Markup);
        Assert.Contains("v3", cut.Markup);

        // Parameter input is pre-filled from DefaultParameters and forwards edits on Replay
        var paramInput = cut.Find("#proc-param-context-tests-suite");
        Assert.Equal("Smoke", paramInput.GetAttribute("value"));
        paramInput.Input("Billing");
        cut.Find("button[data-proc-run='context-tests']").Click();
        Assert.NotNull(replayArgs);
        Assert.Equal("context-tests", replayArgs!.Value.Slug);
        Assert.Equal("Billing", replayArgs.Value.Parameters!["suite"]);

        // Only rev1 (StepCount > 0) renders a Roll back button; StepCount == 0 inspection revision is suppressed
        var rollbackButtons = cut.FindAll("button[data-proc-rollback]");
        Assert.Single(rollbackButtons);
        rollbackButtons[0].Click();
        Assert.NotNull(rollbackArgs);
        Assert.Equal(("context-tests", 3L, rev1), rollbackArgs!.Value);

        // Busy state renders Stop button and only marks the active procedure as Running…
        var busyCut = Render<LearnedProcedurePanel>(p => p
            .Add(x => x.Procedures, [proc])
            .Add(x => x.Busy, true)
            .Add(x => x.ActiveProcedureSlug, "context-tests")
            .Add(x => x.OnStop, () => stopped = true));
        Assert.Contains("Running…", busyCut.Find("button[data-proc-run='context-tests']").TextContent);
        busyCut.Find("button[data-proc-stop]").Click();
        Assert.True(stopped);

        // Render failure with Repair with AI button
        var failResult = new CodingProcedureReplayResult(
            "context-tests", "Context Tests", 4, rev2, IsReplay: true, Passed: false, NeedsRepair: true,
            "Precondition file missing", TimeSpan.FromMilliseconds(50), [],
            FailureReason: "precondition_failed", RepairPrompt: "Repair context-tests now.");

        var failCut = Render<LearnedProcedurePanel>(p => p
            .Add(x => x.Procedures, [proc with { ActiveRevisionId = null }])
            .Add(x => x.LastResult, failResult)
            .Add(x => x.OnRepairWithAi, prompt => repairPromptSent = prompt));

        Assert.Contains("Needs repair", failCut.Markup);
        failCut.Find("button[data-proc-repair]").Click();
        Assert.Equal("Repair context-tests now.", repairPromptSent);

        // Uncertain outcome renders Inspection required + Confirm inspected & unlock button
        (string Slug, long ExpectedVersion)? unlockArgs = null;
        var unlockCut = Render<LearnedProcedurePanel>(p => p
            .Add(x => x.Procedures, [proc with { ActiveRevisionId = null, HasUncertainOutcome = true }])
            .Add(x => x.OnResolveUncertainty, args => unlockArgs = args));
        Assert.Contains("Inspection required", unlockCut.Markup);
        unlockCut.Find("button[data-proc-unlock='context-tests']").Click();
        Assert.Equal(("context-tests", 3L), unlockArgs);
    }

    [Fact]
    public void RendersSuggestedCrystalProposals_AndInvokesAcceptAndDismiss()
    {
        CrystalProposal? accepted = null;
        string? dismissedId = null;

        var doc = new CrystalDocument
        {
            Slug = "smoke-suite",
            Name = "Smoke Suite",
            Description = "Auto-crystallized 2-step verified workflow (fs.read_file -> shell.exec).",
            Mode = CrystalMode.VerifiedCompletion,
            Parameters = new Dictionary<string, CrystalParamSpec>
            {
                ["suite"] = new CrystalParamSpec
                {
                    Type = CrystalParamType.String,
                    Default = System.Text.Json.Nodes.JsonValue.Create("smoke"),
                    SafetyClass = CrystalStringSafetyClass.StrictToken,
                },
            },
            Steps =
            [
                new CrystalStep
                {
                    Id = "step-1",
                    ToolId = "fs.read_file",
                    SideEffect = CrystalSideEffect.ReadOnly,
                    Arguments = new System.Text.Json.Nodes.JsonObject { ["path"] = null },
                    Bindings =
                    [
                        CrystalBinding.CreateTemplate(
                            "/path",
                            "configs/{{suite}}.json",
                            new Dictionary<string, CrystalValueRef>
                            {
                                ["suite"] = new CrystalValueRef
                                {
                                    Source = CrystalValueSource.Input,
                                    SourcePointer = "/suite",
                                    SafetyClass = CrystalSlotSafetyClass.StrictToken,
                                },
                            }),
                    ],
                },
                new CrystalStep
                {
                    Id = "step-2",
                    ToolId = "shell.exec",
                    SideEffect = CrystalSideEffect.Exec,
                    Arguments = new System.Text.Json.Nodes.JsonObject { ["command"] = null },
                    Bindings =
                    [
                        CrystalBinding.CreateTemplate(
                            "/command",
                            "dotnet test --filter {{suite}}",
                            new Dictionary<string, CrystalValueRef>
                            {
                                ["suite"] = new CrystalValueRef
                                {
                                    Source = CrystalValueSource.Input,
                                    SourcePointer = "/suite",
                                    SafetyClass = CrystalSlotSafetyClass.StrictToken,
                                },
                            }),
                    ],
                },
            ],
        };

        var proposal = new CrystalProposal(
            ProposalId: "prop-abc123",
            Document: doc,
            SampleInputs: new System.Text.Json.Nodes.JsonObject { ["suite"] = "smoke" },
            ObservedCount: 3,
            AverageElapsedMs: 4200,
            AverageTokens: 15_000,
            LastObservedAt: DateTimeOffset.UtcNow, Trigger: "Run the {{suite}} tests");

        var cut = Render<LearnedProcedurePanel>(p => p
            .Add(x => x.Procedures, [])
            .Add(x => x.Proposals, [proposal])
            .Add(x => x.OnAcceptProposal, prop => accepted = prop)
            .Add(x => x.OnDismissProposal, id => dismissedId = id));

        Assert.Contains("Suggested Crystals", cut.Markup);
        Assert.Contains("Seen in 3 turns", cut.Markup);
        Assert.Contains("Run the {{suite}} tests", cut.Markup);
        Assert.Contains("dotnet test --filter {{suite}}", cut.Markup);
        Assert.Contains("suite", cut.Markup);

        cut.Find("button[data-crystal-accept='prop-abc123']").Click();
        Assert.Same(proposal, accepted);

        cut.Find("button[data-crystal-dismiss='prop-abc123']").Click();
        Assert.Equal("prop-abc123", dismissedId);
    }

    [Fact]
    public void RendersSavedCrystals_RunExportRollbackVerifyImportedWithEnvVars_AndUnlock_WhileLegacyHidesExport()
    {
        var rev1 = Guid.NewGuid();
        var rev2 = Guid.NewGuid();
        (string Slug, IReadOnlyDictionary<string, string>? Parameters)? replayCrystalArgs = null;
        string? exportedSlug = null;
        CodingCrystalSummary? pinnedCrystal = null;
        string? verifiedImportSlug = null;
        (string Slug, long ExpectedVersion, Guid TargetRevisionId)? rollbackCrystalArgs = null;
        (string Slug, long ExpectedVersion)? unlockCrystalArgs = null;

        var activeDoc = new CrystalDocument
        {
            Slug = "suite-check-a1b2",
            Name = "Suite Check",
            Description = "Runs suite tests",
            Mode = CrystalMode.VerifiedCompletion,
            Parameters = new Dictionary<string, CrystalParamSpec>
            {
                ["suite"] = new CrystalParamSpec
                {
                    Type = CrystalParamType.String,
                    Default = System.Text.Json.Nodes.JsonValue.Create("smoke"),
                    SafetyClass = CrystalStringSafetyClass.StrictToken,
                },
            },
            Steps =
            [
                new CrystalStep
                {
                    Id = "step-1",
                    ToolId = "shell.exec",
                    SideEffect = CrystalSideEffect.Exec,
                    Arguments = new System.Text.Json.Nodes.JsonObject { ["command"] = null },
                    Bindings =
                    [
                        CrystalBinding.CreateTemplate(
                            "/command",
                            "dotnet test --filter {{suite}}",
                            new Dictionary<string, CrystalValueRef>
                            {
                                ["suite"] = new CrystalValueRef
                                {
                                    Source = CrystalValueSource.Input,
                                    SourcePointer = "/suite",
                                    SafetyClass = CrystalSlotSafetyClass.StrictToken,
                                },
                            }),
                    ],
                },
            ],
        };

        var activeCrystal = new CodingCrystalSummary(
            Slug: activeDoc.Slug,
            Name: activeDoc.Name,
            Description: activeDoc.Description,
            Mode: CrystalMode.VerifiedCompletion,
            Version: 2,
            ActiveRevisionId: rev2,
            IsUnverifiedImport: false,
            HasUncertainOutcome: false,
            Document: activeDoc,
            LastVerifiedAt: DateTimeOffset.UtcNow,
            QueriedEnvVars: [],
            Revisions:
            [
                new CodingSavedProcedureRevision(rev2, rev1, AgentProcedureRevisionState.Active, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, 1),
                new CodingSavedProcedureRevision(rev1, null, AgentProcedureRevisionState.Superseded, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(-5), null, 1),
            ]);

        var unverifiedCrystal = new CodingCrystalSummary(
            Slug: "imported-env-check",
            Name: "Imported Env Check",
            Description: "Imported from repo",
            Mode: CrystalMode.VerifiedCompletion,
            Version: 1,
            ActiveRevisionId: null,
            IsUnverifiedImport: true,
            HasUncertainOutcome: false,
            Document: activeDoc with { Slug = "imported-env-check", Name = "Imported Env Check" },
            LastVerifiedAt: null,
            QueriedEnvVars: ["BUILD_TOKEN", "CI_ENV"],
            Revisions: [new CodingSavedProcedureRevision(Guid.NewGuid(), null, AgentProcedureRevisionState.Candidate, DateTimeOffset.UtcNow, null, "unverified", 1)]);

        var uncertainCrystal = new CodingCrystalSummary(
            Slug: "timed-out-crystal",
            Name: "Timed Out Crystal",
            Description: "Needs inspection",
            Mode: CrystalMode.VerifiedCompletion,
            Version: 3,
            ActiveRevisionId: null,
            IsUnverifiedImport: false,
            HasUncertainOutcome: true,
            Document: activeDoc with { Slug = "timed-out-crystal", Name = "Timed Out Crystal" },
            LastVerifiedAt: null,
            QueriedEnvVars: [],
            Revisions: [new CodingSavedProcedureRevision(Guid.NewGuid(), null, AgentProcedureRevisionState.Rejected, DateTimeOffset.UtcNow, null, "outcome_uncertain", 1)]);

        var legacyProc = new CodingSavedProcedureSummary(
            Slug: "legacy-proc",
            Name: "Legacy Proc",
            Description: "Legacy single-tool proc",
            Version: 1,
            ActiveRevisionId: Guid.NewGuid(),
            ActiveSteps: [new CodingProcedureStepSpec("echo hi")],
            DefaultParameters: new Dictionary<string, string>(),
            LastVerifiedAt: DateTimeOffset.UtcNow,
            Revisions: []);

        var cut = Render<LearnedProcedurePanel>(p => p
            .Add(x => x.Procedures, [legacyProc])
            .Add(x => x.Crystals, [activeCrystal, unverifiedCrystal, uncertainCrystal])
            .Add(x => x.OnReplayCrystal, args => replayCrystalArgs = args)
            .Add(x => x.OnExportCrystal, slug => exportedSlug = slug)
            .Add(x => x.OnPinCrystalAsAction, crystal => pinnedCrystal = crystal)
            .Add(x => x.OnVerifyImportedCrystal, slug => verifiedImportSlug = slug)
            .Add(x => x.OnRollbackCrystal, args => rollbackCrystalArgs = args)
            .Add(x => x.OnUnlockCrystal, args => unlockCrystalArgs = args));

        // Legacy procedure row must NOT show an Export button
        Assert.Empty(cut.FindAll("button[data-proc-export]"));

        // Active Crystal: param input prefilled, forwards edit on Run (0 tokens), Export works, Roll back works
        var paramInput = cut.Find("#crystal-param-suite-check-a1b2-suite");
        Assert.Equal("smoke", paramInput.GetAttribute("value"));
        paramInput.Input("billing");
        cut.Find("button[data-crystal-run='suite-check-a1b2']").Click();
        Assert.NotNull(replayCrystalArgs);
        Assert.Equal("suite-check-a1b2", replayCrystalArgs!.Value.Slug);
        Assert.Equal("billing", replayCrystalArgs.Value.Parameters!["suite"]);

        cut.Find("button[data-crystal-export='suite-check-a1b2']").Click();
        Assert.Equal("suite-check-a1b2", exportedSlug);

        // Active verified Crystal renders Pin as Action; unverified & uncertain Crystals do NOT
        cut.Find("button[data-crystal-pin-action='suite-check-a1b2']").Click();
        Assert.Same(activeCrystal, pinnedCrystal);
        Assert.Empty(cut.FindAll("button[data-crystal-pin-action='imported-env-check']"));
        Assert.Empty(cut.FindAll("button[data-crystal-pin-action='timed-out-crystal']"));

        cut.Find($"button[data-crystal-rollback='{rev1:N}']").Click();
        Assert.Equal(("suite-check-a1b2", 2L, rev1), rollbackCrystalArgs);

        // Unverified imported Crystal displays QueriedEnvVars prominently and invokes Verify & approve
        Assert.Contains("Unverified import", cut.Markup);
        var envWarn = cut.Find("[data-crystal-env-vars='imported-env-check']").TextContent;
        Assert.Contains("BUILD_TOKEN", envWarn);
        Assert.Contains("CI_ENV", envWarn);
        cut.Find("button[data-crystal-verify='imported-env-check']").Click();
        Assert.Equal("imported-env-check", verifiedImportSlug);

        // Uncertain Crystal invokes Unlock
        cut.Find("button[data-crystal-unlock='timed-out-crystal']").Click();
        Assert.Equal(("timed-out-crystal", 3L), unlockCrystalArgs);
    }
}
