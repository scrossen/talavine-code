using System.Text.Json;
using SwarmCode.Hosting.Secrets;

namespace SwarmCode.Hosting.Tests;

public class MacAuthorizationProbeCommandTests : TempDirTest
{
    [Fact]
    public void Request_launches_only_the_owning_signed_app_with_a_challenge_and_no_script_or_credentials()
    {
        var id = Guid.NewGuid();
        var executable = Path.GetFullPath(Path.Combine("Applications", "Fixture.app", "Contents", "MacOS", "Fixture"));
        var start = MacAuthorizationProbeCommand.CreateStartInfo(id, executable);
        Assert.Equal(executable, start.FileName);
        Assert.False(start.UseShellExecute); Assert.True(start.RedirectStandardOutput && start.RedirectStandardError);
        Assert.Equal(MacAuthorizationProbeCommand.Mode, start.ArgumentList[0]);
        Assert.Equal(id.ToString("N"), start.ArgumentList[1]); Assert.Equal(2, start.ArgumentList.Count);
        Assert.Throws<ArgumentException>(() => MacAuthorizationProbeCommand.CreateStartInfo(id, "relative-app"));
    }
    [Fact]
    public void Invalid_challenge_cannot_start_native_authorization() => Assert.Equal(2, MacAuthorizationProbeCommand.RunNativeMode("not-a-guid"));
    [Theory]
    [InlineData(0, "TALAVINE_AUTH_GRANTED:1\n", true, null)]
    [InlineData(0, "TALAVINE_AUTH_GRANTED:0", false, null)]
    [InlineData(1, "TALAVINE_AUTH_GRANTED:1", false, null)]
    [InlineData(0, "TALAVINE_AUTH_ERROR:-50", false, -50)]
    [InlineData(0, "TALAVINE_AUTH_ERROR:-128\n", false, -128)]
    [InlineData(1, "private-canary", false, null)]
    [InlineData(0, "TALAVINE_AUTH_ERROR:private-canary", false, null)]
    [InlineData(0, "TALAVINE_AUTH_GRANTED:1\nprivate-canary", false, null)]
    public void Only_granted_success_passes_and_only_numeric_error_evidence_is_returned(int exit, string output, bool accepted, int? error)
    {
        var result = MacAuthorizationProbeCommand.ParseCompletion(exit, output);
        Assert.Equal(accepted, result.Authorized); Assert.Equal(exit, result.ExitCode); Assert.Equal(error, result.SystemErrorCode);
        Assert.DoesNotContain("private-canary", JsonSerializer.Serialize(result));
    }
}
