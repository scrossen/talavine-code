using SwarmCore.Coding.Native;

namespace SwarmCore.Coding.Tests;

public sealed class CommandPolicyRedirectTests
{
    [Theory]
    [InlineData("` rejected: blocked by policy")]
    [InlineData("rm -f style commands are not permitted. Use a safer approach")]
    [InlineData("`rm -rf x` rejected: policy forbids commands starting with `rm`")]
    public void A_cli_policy_refusal_is_redirected_to_the_owned_cleanup_route(string output)
    {
        var note = NativeLaneSupport.CommandPolicyRedirect(output);
        Assert.NotNull(note);
        Assert.Contains("fs_remove_owned", note);
        Assert.Contains("nothing happened", note);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("rm: cannot remove 'x': No such file or directory")]
    [InlineData("Build succeeded.")]
    public void Ordinary_command_output_is_not_redirected(string? output)
        => Assert.Null(NativeLaneSupport.CommandPolicyRedirect(output));

    [Fact]
    public void A_command_that_ran_and_merely_printed_the_phrase_is_not_redirected()
    {
        Assert.Null(NativeLaneSupport.CommandPolicyRedirect("docs/x.md: rejected: blocked by policy", exitCode: 0));
        Assert.NotNull(NativeLaneSupport.CommandPolicyRedirect("` rejected: blocked by policy", exitCode: 1));
        Assert.NotNull(NativeLaneSupport.CommandPolicyRedirect("` rejected: blocked by policy", exitCode: null));
    }
}
