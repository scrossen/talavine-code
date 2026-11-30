using SwarmCore.Coding.Goals;
using SwarmCore.Coding.Native;
using SwarmCore.Coding.Routing;

namespace SwarmCore.Coding.Tests;

/// <summary>A Refused=true shell answer started no process; both worker guidance surfaces say so beside the owned-cleanup clause.</summary>
public sealed class ShellRefusalGuidanceTests
{
    [Fact]
    public void Goal_self_unblocking_names_the_shell_refusal_as_not_a_hold()
    {
        var guidance = GoalSelfUnblocking.WorkerGuidance;
        Assert.Contains("Refused=true answer from fs_remove_owned or fs_claim_owned", guidance);
        // The shared sentence names cleanup refusals first, then "one from shell_exec".
        // Require the same pre-launch/no-hold contract without demanding a repeated prefix.
        Assert.Matches(@"Refused=true answer from .*?\bshell_exec\b.*?before anything was launched; neither is a hold", guidance);
        Assert.Contains("before anything was launched", guidance);
        Assert.Contains("retry only after its cause changes", guidance);
    }

    [Fact]
    public void Native_lane_notes_name_the_shell_refusal_beside_the_cleanup_route()
    {
        var repo = Path.Combine(Path.GetTempPath(), "shell-refusal-guidance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repo);
        try
        {
            var bridge = new McpServerLaunch { Command = "swarmcode", Arguments = ["--mcp-server"] };
            var turn = new NativeLaneTurn("conv", "do X", new CodingLane("claude", ClaudeCodeNativeLaneRunner.ProviderId, "claude-code:default"), repo, "cli", false);
            var prompt = NativeLaneSupport.BuildPrompt(turn, isFirstTurn: true, bridge, "CLAUDE.md");
            Assert.Contains("fs_remove_owned", prompt);
            Assert.Contains("Refused=true answer from shell_exec", prompt);
            Assert.Contains("started no process", prompt);
            Assert.Contains("PATH", prompt);
            // Plan mode offers no shell at all, so it carries no shell refusal note.
            Assert.DoesNotContain("Refused=true answer from shell_exec", NativeLaneSupport.BuildPrompt(turn with { PlanMode = true }, isFirstTurn: true, bridge, "CLAUDE.md"));
        }
        finally { try { Directory.Delete(repo, recursive: true); } catch (IOException) { } }
    }
}
