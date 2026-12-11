using System.Text.Json.Nodes;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Components.Chat;
using SwarmCode.App.Components.Pages;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Tests;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Actions;
using SwarmCore.Coding.Procedures;

namespace SwarmCode.App.Tests;

public sealed class ActionsCrystalUiTests : BunitContext
{
    [Fact]
    public void ActionRunCard_renders_crystal_chip_and_failure_code_and_BuildFailureHandoffPrompt_includes_RepairPacket()
    {
        var doc = new CrystalDocument
        {
            SpecVersion = CrystalDocument.CurrentSpecVersion,
            Slug = "check-env",
            Name = "Check Env",
            Description = "Checks marker file",
            Mode = CrystalMode.EvidencePreparation,
            Steps =
            [
                new CrystalStep
                {
                    Id = "list",
                    ToolId = "fs.list_files",
                    SideEffect = CrystalSideEffect.ReadOnly,
                    Arguments = new JsonObject { ["path"] = "." },
                },
            ],
        };

        var packet = new CrystalRepairPacket(
            Slug: "check-env",
            Name: "Check Env",
            Description: "Checks marker file",
            FailedRevisionId: Guid.NewGuid(),
            FailureCode: "precondition_failed",
            FailedStepIndex: null,
            FailedStepId: null,
            ObservedOutcomes: [],
            PreviousDefinition: doc);

        var run = new CodingActionRunProgress
        {
            RunId = "run-crystal-1",
            ActionId = "check-env",
            ActionName = "Check Env",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.Crystal,
            Status = CodingActionRunStatus.Failed,
            Error = "Precondition file_exists failed: 'marker.txt' was not found.",
            FailureCode = "precondition_failed",
            RepairPacket = packet,
            LlmCalls = 0,
            StartedUtc = DateTimeOffset.UtcNow,
            EndedUtc = DateTimeOffset.UtcNow,
        };

        var cut = Render<CrystalRunCard>(p => p.Add(x => x.Run, run));
        Assert.Contains("crystal/0.1", cut.Markup);
        Assert.Contains("precondition_failed", cut.Markup);
        Assert.Contains("0 tokens", cut.Markup);

        var handoff = AppState.BuildFailureHandoffPrompt(run);
        Assert.Contains("Crystal FailureCode: `precondition_failed`", handoff);
        Assert.Contains("Scrubbed CrystalRepairPacket", handoff);
        Assert.Contains("\"slug\": \"check-env\"", handoff);

        // C1 UI: per-invocation confirmation prompt renders Confirm & run button
        var confirmRun = run with
        {
            Status = CodingActionRunStatus.NeedsApproval,
            NeedsConfirmation = true,
            ApprovalSha256 = null,
            FailureCode = "confirmation_required",
            Error = "Crystal 'Check Env' requires explicit confirmation before running.",
        };
        CodingActionRunProgress? confirmedArg = null;
        var confirmCut = Render<CrystalRunCard>(p => p
            .Add(x => x.Run, confirmRun)
            .Add(x => x.OnApproveAndRun, r => confirmedArg = r));
        confirmCut.Find("button[data-action-confirm-run]").Click();
        Assert.Same(confirmRun, confirmedArg);

        // M2: BuildFailureHandoffPrompt scrubs raw credentials out of Error and Output
        var fakeToken = "ghp_" + new string('Q', 36);
        var leakyRun = run with { Error = $"Failed using {fakeToken}", Output = $"Bearer {fakeToken}" };
        var scrubbedHandoff = AppState.BuildFailureHandoffPrompt(leakyRun);
        Assert.DoesNotContain(fakeToken, scrubbedHandoff);
        Assert.Contains("[redacted]", scrubbedHandoff);
    }

    [Fact]
    public async Task Actions_page_imports_and_exports_portable_crystal_json_and_AppState_promotes_verified_crystal()
    {
        var tempRoot = Directory.CreateTempSubdirectory("actions-ui-crystal-").FullName;
        try
        {
            var paths = new SwarmCodeDataPaths(tempRoot);
            await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
            Services.AddSingleton(state);

            // Seed a Commands action so we can verify Export Crystal works on Commands too
            await state.ActionStore.SaveAsync(new CodingActionDefinition
            {
                Id = "echo-cmd",
                Name = "Echo Cmd",
                Description = "Runs echo",
                Scope = CodingActionScope.Global,
                Kind = CodingActionKind.Commands,
                Steps = [new CodingActionCommandStep("echo", ["hello"])],
                Placements = [new CodingActionPlacement(CodingActionPlacementSurface.Sidebar)],
            }, repositoryRoot: null);

            var cut = Render<SwarmCode.App.Tests.Components.Crystals>();
            cut.WaitForAssertion(() => Assert.Contains("Echo Cmd", cut.Markup));

            // 1. Export Commands action -> shows portable crystal/0.1 JSON panel
            await cut.InvokeAsync(() => cut.Find("button[data-action-export='echo-cmd']").Click());
            cut.WaitForAssertion(() =>
            {
                var exported = cut.Find("[data-actions-export-json]").TextContent;
                Assert.Contains("\"specVersion\": \"crystal/0.1\"", exported);
                Assert.Contains("\"slug\": \"echo-cmd\"", exported);
            });

            // 2. Open Import panel and import a portable crystal/0.1 JSON
            await cut.InvokeAsync(() => cut.Find("button[data-actions-import-toggle]").Click());
            cut.WaitForElement("textarea[data-actions-import-json]");
            var crystalJson = """
                {
                  "specVersion": "crystal/0.1",
                  "slug": "ui-imported-list",
                  "name": "UI Imported List",
                  "description": "Lists files cleanly",
                  "mode": "evidence_preparation",
                  "steps": [
                    { "id": "list", "toolId": "fs.list_files", "sideEffect": "read_only", "arguments": { "path": "." } }
                  ]
                }
                """;
            cut.Find("textarea[data-actions-import-json]").Input(crystalJson);
            cut.Find("button[data-actions-import-submit]").Click();

            cut.WaitForAssertion(() =>
            {
                Assert.Contains("UI Imported List", cut.Markup);
                Assert.Contains("crystal/0.1", cut.Markup);
            });

            // 3. Promote an active verified CodingCrystalSummary via AppState.PromoteProcedureToActionAsync
            var doc = CrystalCodec.ParseAndValidate(crystalJson) with { Slug = "promoted-crystal", Name = "Promoted Crystal" };
            var summary = new CodingCrystalSummary(
                Slug: doc.Slug,
                Name: doc.Name,
                Description: doc.Description,
                Mode: doc.Mode,
                Version: 1,
                ActiveRevisionId: Guid.NewGuid(),
                IsUnverifiedImport: false,
                HasUncertainOutcome: false,
                Document: doc,
                LastVerifiedAt: DateTimeOffset.UtcNow);

            var promoted = await state.PromoteProcedureToActionAsync(summary, CodingActionScope.Global);
            Assert.Equal("promoted-crystal", promoted.Id);
            Assert.Equal(CodingActionKind.Crystal, promoted.Kind);
            Assert.Contains(promoted.EffectivePlacements, p => p.Surface == CodingActionPlacementSurface.Sidebar);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Actions_page_confirm_and_run_preserves_submitted_parameters_for_parameterized_crystal()
    {
        var tempRoot = Directory.CreateTempSubdirectory("actions-confirm-ui-").FullName;
        var repoRoot = Path.Combine(tempRoot, "repo");
        Directory.CreateDirectory(repoRoot);
        try
        {
            var paths = new SwarmCodeDataPaths(tempRoot);
            await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
            await state.OpenWorkspaceAsync(repoRoot);
            Services.AddSingleton(state);

            var crystalJson = """
                {
                  "specVersion": "crystal/0.1",
                  "slug": "confirm-ref",
                  "name": "Confirm Ref",
                  "description": "Normalizes a branch name after confirmation",
                  "mode": "verified_completion",
                  "parameters": {
                    "branch": {
                      "type": "string",
                      "required": true,
                      "safetyClass": "strict_token"
                    }
                  },
                  "steps": [
                    {
                      "id": "check",
                      "toolId": "shell.exec",
                      "sideEffect": "exec",
                      "arguments": {
                        "fileName": "git",
                        "argumentList": ["check-ref-format", "--normalize", null]
                      },
                      "bindings": [
                        {
                          "targetPointer": "/argumentList/2",
                          "kind": "template",
                          "template": "refs/heads/{{branch}}",
                          "slots": {
                            "branch": {
                              "source": "input",
                              "sourcePointer": "/branch",
                              "safetyClass": "strict_token"
                            }
                          }
                        }
                      ]
                    }
                  ],
                  "safety": {
                    "allowedSideEffects": ["exec"],
                    "requireConfirmation": true
                  }
                }
                """;
            var actionDef = CodingActionCrystalBridge.FromPortableCrystal(crystalJson, CodingActionScope.Global);
            await state.ActionStore.SaveAsync(actionDef, repositoryRoot: null);

            var cut = Render<SwarmCode.App.Tests.Components.Crystals>();
            cut.WaitForAssertion(() => Assert.Contains("Confirm Ref", cut.Markup));

            // 1. Click Run on the Confirm Ref action row -> prompts for required 'branch' parameter
            var confirmRow = cut.FindAll(".sc-action-row").First(r => r.TextContent.Contains("Confirm Ref", StringComparison.Ordinal));
            confirmRow.QuerySelector("button.sc-btn--primary")!.Click();
            cut.WaitForElement(".sc-action-run__inputs input[placeholder='branch']");

            // 2. Submit 'feature-confirm' -> pauses at per-invocation Confirm & run with PendingArguments preserved
            cut.Find(".sc-action-run__inputs input[placeholder='branch']").Input("feature-confirm");
            cut.Find(".sc-action-run__inputs button").Click();
            cut.WaitForElement("button[data-action-confirm-run]");

            // 3. Click Confirm & run -> runs with preserved 'feature-confirm' argument
            cut.Find("button[data-action-confirm-run]").Click();
            cut.WaitForAssertion(() =>
            {
                var latest = state.ActionRunner.RecentRuns.FirstOrDefault(r => r.ActionId == "confirm-ref");
                Assert.NotNull(latest);
                Assert.Equal(CodingActionRunStatus.Succeeded, latest!.Status);
                Assert.Contains("refs/heads/feature-confirm", latest.Output, StringComparison.OrdinalIgnoreCase);
            }, timeout: TimeSpan.FromSeconds(10));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ActionRunCard_and_AppState_clear_failed_action_when_handed_off_to_agent()
    {
        var tempRoot = Directory.CreateTempSubdirectory("actions-ui-handoff-").FullName;
        try
        {
            var paths = new SwarmCodeDataPaths(tempRoot);
            await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());

            await state.ActionStore.SaveAsync(new CodingActionDefinition
            {
                Id = "failing-merge",
                Name = "Failing Merge",
                Scope = CodingActionScope.Global,
                Kind = CodingActionKind.CSharp,
                Script = "throw new InvalidOperationException(\"Not possible to fast-forward\");",
                Placements = [new CodingActionPlacement(CodingActionPlacementSurface.Sidebar)],
            }, repositoryRoot: null);

            var action = await state.GetActionAsync("failing-merge", CodingActionScope.Global);
            Assert.NotNull(action);

            var actionsChangedCount = 0;
            state.ActionsChanged += () => actionsChangedCount++;

            var result = await state.RunActionAsync(action!, sessionId: "session-merge-1");
            Assert.Equal(CodingActionRunStatus.Failed, result.Status);
            Assert.NotNull(state.ActionRunner.LatestForSession("session-merge-1"));
            Assert.NotNull(state.ActionRunner.LatestForAction("failing-merge", CodingActionScope.Global));

            var beforeHandoffNotifications = actionsChangedCount;
            Assert.True(state.ActionRunner.MarkHandedOffToAgent(result.RunId, "session-merge-1", dismiss: true));

            Assert.Null(state.ActionRunner.LatestForSession("session-merge-1"));
            Assert.Null(state.ActionRunner.LatestForAction("failing-merge", CodingActionScope.Global));
            Assert.True(actionsChangedCount > beforeHandoffNotifications);

            var archived = state.ActionRunner.RecentRuns.Single(r => r.RunId == result.RunId);
            var cut = Render<CrystalRunCard>(p => p.Add(x => x.Run, archived));
            Assert.Contains("Sent to chat", cut.Markup);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CrystalRunCard_renders_approval_summary_and_fail_closed_clarify_on_evidence_prep_failure()
    {
        var approvalRun = new CodingActionRunProgress
        {
            RunId = "run-approve",
            ActionId = "quote-customer",
            ActionName = "Quote Customer",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.Crystal,
            CrystalMode = CrystalMode.EvidencePreparation,
            Status = CodingActionRunStatus.NeedsApproval,
            NeedsConfirmation = false,
            ApprovalSha256 = "abc123",
            ApprovalSummary = new CrystalApprovalSummary(
                SideEffects: ["workspace_write", "network"],
                EnvPresentVars: ["CRM_API_TOKEN"],
                SynthesisPreview: "Use pricing tier B when history > 12 months.",
                SkillPath: ".crystals/quote-customer/SKILL.md"),
            StartedUtc = DateTimeOffset.UtcNow,
        };

        var approveCut = Render<CrystalRunCard>(p => p.Add(x => x.Run, approvalRun));
        var summaryEl = approveCut.Find("[data-crystal-approval-summary]");
        Assert.Contains("workspace_write", summaryEl.TextContent);
        Assert.Contains("CRM_API_TOKEN", summaryEl.TextContent);
        var synthEl = approveCut.Find("[data-crystal-approval-synthesis]");
        Assert.Contains("Use pricing tier B when history > 12 months.", synthEl.TextContent);
        Assert.Contains(".crystals/quote-customer/SKILL.md", synthEl.TextContent);

        CodingActionRunProgress? sent = null;
        var failedPrepRun = approvalRun with
        {
            RunId = "run-prep-fail",
            Status = CodingActionRunStatus.Failed,
            NeedsConfirmation = false,
            ApprovalSha256 = null,
            FailureCode = "verification_failed",
            Error = "Expected 1 customer row, found 2.",
        };
        var failCut = Render<CrystalRunCard>(p => p
            .Add(x => x.Run, failedPrepRun)
            .Add(x => x.OnFixWithAgent, r => sent = r));
        var clarifyBtn = failCut.FindAll("button").Single(b => b.TextContent.Contains("Clarify / Repair in chat"));
        clarifyBtn.Click();
        Assert.Same(failedPrepRun, sent);
    }

    [Fact]
    public void BuildEvidenceHandoffPrompt_delimits_evidence_synthesis_guidance_and_arguments()
    {
        var run = new CodingActionRunProgress
        {
            RunId = "run-prep-ok",
            ActionId = "quote-customer",
            ActionName = "Quote Customer",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.Crystal,
            CrystalMode = CrystalMode.EvidencePreparation,
            Status = CodingActionRunStatus.Succeeded,
            PendingArguments = new Dictionary<string, string> { ["customer"] = "Jane Doe" },
            Evidence = new CrystalEvidenceEnvelope(
                Crystal: "quote-customer",
                Mode: "evidence_preparation",
                Evidence:
                [
                    new CrystalEvidenceItem("crm-lookup", "crm_query", JsonValue.Create("Jane Doe\nStatus: Repeat"))
                ]),
            SynthesisGuidance = new CrystalSynthesisGuidance(
                Instructions: "Draft a concise itemized quote.",
                SkillPath: ".crystals/quote-customer/SKILL.md",
                SkillContent: "# Quoting Guide\nAlways state tax separately.",
                SourceLabel: "x-synthesis + sibling SKILL.md"),
            StartedUtc = DateTimeOffset.UtcNow,
            EndedUtc = DateTimeOffset.UtcNow,
        };

        var handoff = AppState.BuildEvidenceHandoffPrompt(run);
        Assert.Contains("prepared fresh evidence at 0 LLM tokens", handoff);
        Assert.Contains("Jane Doe", handoff);
        Assert.Contains("Gathered Evidence (`crystal/0.1` `evidence_preparation` output", handoff);
        Assert.Contains("--- BEGIN CRYSTAL SYNTHESIS GUIDANCE ---", handoff);
        Assert.Contains("Draft a concise itemized quote.", handoff);
        Assert.Contains("Always state tax separately.", handoff);
        Assert.Contains("--- END CRYSTAL SYNTHESIS GUIDANCE ---", handoff);
        Assert.Contains("crm-lookup", handoff);
    }

    [Fact]
    public async Task CrystalDistillCard_renders_deterministic_vs_judgment_breakdown_and_saves_only_on_confirm()
    {
        var draft = new CodingCrystalDistillationDraft(
            Definition: new CodingActionDefinition
            {
                Id = "quote-customer",
                Name = "Quote Customer",
                Description = "Gather customer history at 0 tokens and prepare quote.",
                Scope = CodingActionScope.Project,
                Kind = CodingActionKind.Crystal,
            },
            CrystalMode: CrystalMode.EvidencePreparation,
            Rationale: "CRM lookup is deterministic; final pricing judgment stays with the model.",
            DeterministicStepsSummary: ["Fetch CRM customer record", "Fetch recent job totals"],
            LlmJudgmentSummary: ["Recommend discount tier based on job notes"],
            ApprovalSummary: new CrystalApprovalSummary(
                SideEffects: ["process"],
                EnvPresentVars: ["CRM_TOKEN"],
                SynthesisPreview: "Recommend discount tier cleanly."),
            SynthesisGuidance: new CrystalSynthesisGuidance(
                Instructions: "Recommend discount tier cleanly.",
                SourceLabel: "x-synthesis"));

        (CodingCrystalDistillationDraft Draft, string Name, string Id, CodingActionScope Scope)? saved = null;
        var cut = Render<CrystalDistillCard>(p => p
            .Add(x => x.Draft, draft)
            .Add(x => x.RepositoryRoot, @"C:\Repo")
            .Add(x => x.OnSave, args => saved = args));

        Assert.Contains("Fetch CRM customer record", cut.Find("[data-distill-deterministic]").TextContent);
        Assert.Contains("Recommend discount tier based on job notes", cut.Find("[data-distill-judgment]").TextContent);
        Assert.Contains("Recommend discount tier cleanly.", cut.Find("[data-distill-synthesis]").TextContent);
        Assert.Null(saved);

        cut.Find("input[data-distill-name]").Change("Customer Quoter");
        cut.Find("input[data-distill-id]").Change("customer-quoter");
        cut.Find("select[data-distill-scope]").Change("Global");
        await cut.InvokeAsync(() => cut.Find("button[data-distill-save]").Click());

        Assert.NotNull(saved);
        Assert.Equal("Customer Quoter", saved.Value.Name);
        Assert.Equal("customer-quoter", saved.Value.Id);
        Assert.Equal(CodingActionScope.Global, saved.Value.Scope);
    }
}
