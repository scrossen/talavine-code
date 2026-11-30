using SwarmCore.Missions;

namespace SwarmCode.Hosting.Tests;

public sealed class TestBaseTests
{
    [Fact]
    public void Physical_workspace_is_removed_through_its_original_scratch_ownership()
    {
        string workspace;
        using (var fixture = new Fixture())
        {
            workspace = fixture.Workspace;
            Assert.True(Directory.Exists(workspace));
            Assert.Equal(SandboxPathResolver.ResolvePhysicalPath(workspace), workspace);
            File.WriteAllText(Path.Combine(workspace, "proof.txt"), "owned scratch");
        }

        Assert.False(Directory.Exists(workspace));
    }

    private sealed class Fixture : TempDirTest
    {
        public string Workspace => Tmp;
    }
}
