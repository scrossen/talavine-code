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

        var cut = Render<ActionRunCard>(p => p.Add(x => x.Run, run));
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
        var confirmCut = Render<ActionRunCard>(p => p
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

            var cut = Render<SwarmCode.App.Tests.Components.Actions>();
            cut.WaitForAssertion(() => Assert.Contains("Echo Cmd", cut.Markup));

            // 1. Export Commands action -> shows portable crystal/0.1 JSON panel
            cut.Find("button[data-action-export='echo-cmd']").Click();
            cut.WaitForAssertion(() =>
            {
                var exported = cut.Find("[data-actions-export-json]").TextContent;
                Assert.Contains("\"specVersion\": \"crystal/0.1\"", exported);
                Assert.Contains("\"slug\": \"echo-cmd\"", exported);
            });

            // 2. Open Import panel and import a portable crystal/0.1 JSON
            cut.Find("button[data-actions-import-toggle]").Click();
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

            var cut = Render<SwarmCode.App.Tests.Components.Actions>();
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
}
