using SwarmCore.Coding.Actions;
using Talavine.TestSupport;
using Xunit;

namespace SwarmCore.Coding.Tests;

public class StagedActionTests : IDisposable
{
    private readonly TestTempDirectory _dir = TestTempDirectory.Create("staged-actions");

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public async Task Verification_at_the_retry_boundary_preserves_feedback_and_runs_setup_once(int retries, bool shouldPass)
    {
        var store = new InMemoryCodingActionStore();
        var runner = new CodingActionRunner(store);
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "verify-retry",
            Name = "Verify retry",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Script = $$"""
                var result = await ctx.RunStagesAsync(new[]
                {
                    new ActionPipelineStage("setup", s => {
                        s.SetArtifact("setupCount", s.GetArtifact<int>("setupCount") + 1);
                        return Task.FromResult(ActionStageDecision.Continue());
                    }),
                    new ActionPipelineStage("repair", s => {
                        if (s.Attempt > 1 && s.Feedback != "retry-" + (s.Attempt - 1))
                            return Task.FromResult(ActionStageDecision.Fail("lost verification feedback"));
                        s.SetArtifact("revision", s.Attempt);
                        return Task.FromResult(ActionStageDecision.Continue());
                    }),
                    new ActionPipelineStage("verify", s => Task.FromResult(
                        s.GetArtifact<int>("revision") <= {{retries}}
                            ? ActionStageDecision.BacktrackTo("repair", "retry-" + s.Attempt)
                            : ActionStageDecision.Continue()))
                }, maxBacktracks: 10);
                if (!result.Succeeded) throw new InvalidOperationException(result.Error);
                return $"{result.Artifacts["setupCount"]}/{result.Artifacts["revision"]}/{result.History.Count}";
                """,
        }, _dir.Path);
        var result = await runner.RunAsync(new CodingActionRunRequest
        {
            IsUserInitiated = true,
            ActionId = "verify-retry", RepositoryRoot = _dir.Path, WorkingRoot = _dir.Path,
        });
        if (shouldPass)
        {
            Assert.Equal(CodingActionRunStatus.Succeeded, result.Status);
            Assert.Equal("1/11/23", result.Summary);
        }
        else
        {
            Assert.Equal(CodingActionRunStatus.Failed, result.Status);
            Assert.Contains("Exceeded max backtracks (10)", result.Error);
        }
    }

    private sealed class StubAgentCallback(Func<CodingActionAgentRequest, CancellationToken, Task<CodingActionAgentResult>> handler)
        : ICodingActionAgentCallback
    {
        public List<CodingActionAgentRequest> Requests { get; } = [];

        public Task<CodingActionAgentResult> RunAgentAsync(CodingActionAgentRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return handler(request, ct);
        }
    }

    [Fact]
    public async Task CSharp_staged_pipeline_backtracks_with_feedback_and_succeeds()
    {
        var store = new InMemoryCodingActionStore();
        var agentCallback = new StubAgentCallback((req, _) =>
        {
            if (req.Task.Contains("Attempt fix", StringComparison.Ordinal) && !req.Task.Contains("add null check", StringComparison.Ordinal))
                return Task.FromResult(new CodingActionAgentResult(true, "agent-1", "idle", "patched without guard"));
            if (req.Task.Contains("add null check", StringComparison.Ordinal))
                return Task.FromResult(new CodingActionAgentResult(true, "agent-2", "idle", "patched with null check"));
            return Task.FromResult(new CodingActionAgentResult(true, "agent-0", "idle", "prep done"));
        });

        var runner = new CodingActionRunner(store, agentRunner: () => agentCallback);
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "staged-fix",
            Name = "Staged Fix",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Script = """
                var pipeline = await ctx.RunStagesAsync(new[]
                {
                    new ActionPipelineStage("prep", async s => {
                        s.SetArtifact("context", "Parser.cs:42");
                        await Task.CompletedTask;
                        return ActionStageDecision.Continue();
                    }),
                    new ActionPipelineStage("implement", async s => {
                        var task = s.Feedback is null
                            ? "Attempt fix at " + s.GetArtifact<string>("context")
                            : "Attempt fix with feedback: " + s.Feedback;
                        var res = await ctx.RunAgentAsync(task, agentRole: "fixer", worktree: true);
                        s.SetArtifact("patch", res.Output);
                        return res.Succeeded ? ActionStageDecision.Continue() : ActionStageDecision.Fail(res.Error ?? "agent failed");
                    }),
                    new ActionPipelineStage("verify", async s => {
                        await Task.CompletedTask;
                        var patch = s.GetArtifact<string>("patch") ?? "";
                        if (!patch.Contains("null check"))
                            return ActionStageDecision.BacktrackTo("implement", "add null check");
                        return ActionStageDecision.Continue();
                    }),
                }, maxBacktracks: 3);

                if (!pipeline.Succeeded) throw new InvalidOperationException(pipeline.Error);
                ctx.SetSummary($"ok backtracks={pipeline.BacktracksUsed} history={pipeline.History.Count}");
                """,
        }, _dir.Path);

        var result = await runner.RunAsync(new CodingActionRunRequest
        {
            IsUserInitiated = true,
            ActionId = "staged-fix",
            RepositoryRoot = _dir.Path,
            WorkingRoot = _dir.Path,
            SessionId = "sess-staged-1",
        });

        Assert.Equal(CodingActionRunStatus.Succeeded, result.Status);
        Assert.Equal("ok backtracks=1 history=5", result.Summary);
        Assert.Equal(2, agentCallback.Requests.Count);
        Assert.Equal("fixer", agentCallback.Requests[0].AgentRole);
        Assert.Equal("worktree", agentCallback.Requests[0].Isolation);
        Assert.Equal("sess-staged-1", agentCallback.Requests[0].SessionId);
    }

    [Fact]
    public async Task CSharp_staged_pipeline_enforces_backtrack_cap_and_rejects_forward_or_unknown_targets()
    {
        var store = new InMemoryCodingActionStore();
        var runner = new CodingActionRunner(store);

        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "cap-check",
            Name = "Cap Check",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Script = """
                var pipeline = await ctx.RunStagesAsync(new[]
                {
                    new ActionPipelineStage("s1", _ => Task.FromResult(ActionStageDecision.Continue())),
                    new ActionPipelineStage("s2", _ => Task.FromResult(ActionStageDecision.BacktrackTo("s1", "retry"))),
                }, maxBacktracks: 1);
                return pipeline.Succeeded ? "ok" : pipeline.Error;
                """,
        }, _dir.Path);

        var capRes = await runner.RunAsync(new CodingActionRunRequest
        {
            IsUserInitiated = true,
            ActionId = "cap-check",
            RepositoryRoot = _dir.Path,
            WorkingRoot = _dir.Path,
        });
        Assert.Equal(CodingActionRunStatus.Succeeded, capRes.Status);
        Assert.Contains("Exceeded max backtracks (1)", capRes.Summary);

        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "forward-target",
            Name = "Forward Target",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Script = """
                var pipeline = await ctx.RunStagesAsync(new[]
                {
                    new ActionPipelineStage("s1", _ => Task.FromResult(ActionStageDecision.BacktrackTo("s2", "bad"))),
                    new ActionPipelineStage("s2", _ => Task.FromResult(ActionStageDecision.Continue())),
                });
                return pipeline.Error;
                """,
        }, _dir.Path);

        var fwdRes = await runner.RunAsync(new CodingActionRunRequest
        {
            IsUserInitiated = true,
            ActionId = "forward-target",
            RepositoryRoot = _dir.Path,
            WorkingRoot = _dir.Path,
        });
        Assert.Contains("cannot backtrack forward", fwdRes.Summary);
    }

    [Fact]
    public async Task CSharp_RunAgentAsync_scrubs_secrets_honors_dryRun_and_enforces_spawn_cap()
    {
        var store = new InMemoryCodingActionStore();
        var agentCallback = new StubAgentCallback((_, _) =>
            Task.FromResult(new CodingActionAgentResult(true, "a1", "idle", "output token=sk-ant-api03-123456789012345678901234567890")));
        var runner = new CodingActionRunner(store, agentRunner: () => agentCallback);

        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "agent-guard",
            Name = "Agent Guard",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Script = """
                var r = await ctx.RunAgentAsync("inspect");
                return r.Output;
                """,
        }, _dir.Path);

        // DryRun must not invoke callback.
        var dryRes = await runner.RunAsync(new CodingActionRunRequest
        {
            IsUserInitiated = true,
            ActionId = "agent-guard",
            RepositoryRoot = _dir.Path,
            WorkingRoot = _dir.Path,
            DryRun = true,
        });
        Assert.Equal(CodingActionRunStatus.Succeeded, dryRes.Status);
        Assert.Empty(agentCallback.Requests);

        // Real run scrubs vendor token from agent output.
        var liveRes = await runner.RunAsync(new CodingActionRunRequest
        {
            IsUserInitiated = true,
            ActionId = "agent-guard",
            RepositoryRoot = _dir.Path,
            WorkingRoot = _dir.Path,
            SessionId = "sess-scrub",
        });
        Assert.Equal(CodingActionRunStatus.Succeeded, liveRes.Status);
        Assert.DoesNotContain("sk-ant-api03", liveRes.Summary);
        Assert.Contains("[redacted]", liveRes.Summary);

        // Spawn cap (12) stops runaway loops.
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "spawn-loop",
            Name = "Spawn Loop",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Script = """
                for (int i = 0; i < 20; i++)
                    await ctx.RunAgentAsync("step " + i);
                """,
        }, _dir.Path);

        var capRes = await runner.RunAsync(new CodingActionRunRequest
        {
            IsUserInitiated = true,
            ActionId = "spawn-loop",
            RepositoryRoot = _dir.Path,
            WorkingRoot = _dir.Path,
            SessionId = "sess-cap",
        });
        Assert.Equal(CodingActionRunStatus.Failed, capRes.Status);
        Assert.Contains("limit of 12 sub-agent spawns", capRes.Error);
    }
}
