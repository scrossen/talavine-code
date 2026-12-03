namespace SwarmCode.Tests;

public sealed class CliOptionsTests
{
    [Theory]
    [InlineData("--repo")]
    [InlineData("--lane")]
    [InlineData("--model")]
    [InlineData("--permission-mode")]
    [InlineData("--max-turns")]
    [InlineData("--append-system-prompt")]
    [InlineData("--resume")]
    [InlineData("-r")]
    [InlineData("--profile")]
    [InlineData("--bench-open")]
    [InlineData("--mcp-http-server")]
    [InlineData("--goal-message-hook")]
    public void Required_value_cannot_swallow_a_following_option(string option)
    {
        foreach (var next in new[] { "--help", "-?", "--no-handoff", "--plan", "-p" })
        {
            var parsed = CliOptions.Parse([option, next]);
            Assert.Equal($"{option} requires a value.", parsed.Error);
        }
        Assert.Equal($"{option} requires a value.", CliOptions.Parse([option]).Error);
    }

    [Fact]
    public void Missing_model_does_not_turn_no_handoff_into_a_model_name()
    {
        var parsed = CliOptions.Parse(["--model", "--no-handoff", "-p", "Explain this repository"]);
        Assert.Equal("--model requires a value.", parsed.Error);
        Assert.Null(parsed.Model);
        Assert.False(parsed.PromptMode); // Parsing stops before a runnable request can be formed.
    }

    [Theory]
    [InlineData("-h")]
    [InlineData("--help")]
    [InlineData("-?")]
    public void Optional_prompt_preserves_every_help_alias(string help)
    {
        var parsed = CliOptions.Parse(["-p", help]);
        Assert.Null(parsed.Error);
        Assert.True(parsed.Help);
        Assert.True(parsed.PromptMode);
        Assert.Null(parsed.Prompt);
    }

    [Fact]
    public void Dash_prefixed_text_is_still_a_value_when_it_is_not_an_option()
    {
        var parsed = CliOptions.Parse(["--repo", "-demo", "--model", "-model", "--append-system-prompt", "--explain this", "-p", "-1 is the input"]);
        Assert.Null(parsed.Error);
        Assert.Equal("-demo", parsed.Repo);
        Assert.Equal("-model", parsed.Model);
        Assert.Equal("--explain this", parsed.AppendSystemPrompt);
        Assert.Equal("-1 is the input", parsed.Prompt);
    }

    [Fact]
    public void Install_cli_parses_target_and_rejects_missing_value()
    {
        var parsed = CliOptions.Parse(["--install-cli", "grok-build"]);
        Assert.Null(parsed.Error);
        Assert.Equal("grok-build", parsed.InstallCli);

        var missing = CliOptions.Parse(["--install-cli"]);
        Assert.NotNull(missing.Error);
    }
}
