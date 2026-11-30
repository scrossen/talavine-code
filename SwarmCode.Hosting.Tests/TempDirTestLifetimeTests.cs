using Xunit.Abstractions;

namespace SwarmCode.Hosting.Tests;

public sealed class TempDirTestLifetimeTests(ITestOutputHelper output)
{
    [Fact]
    public void PhysicalSandboxPathKeepsOriginalScratchOwnershipForDisposal()
    {
        var fixture = new Probe();
        var owned = fixture.Owned;
        var physical = fixture.Physical;
        try
        {
            Assert.Equal(SwarmCore.Missions.SandboxPathResolver.ResolvePhysicalPath(owned), physical);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var aliasObserved = !string.Equals(owned, physical, comparison);
            output.WriteLine($"SCRATCH_ALIAS_OBSERVED={aliasObserved}");
            if (aliasObserved)
                Assert.Throws<InvalidOperationException>(() => SwarmCore.Testing.OwnedTestScratch.ValidateOwnedPath(physical));
            File.WriteAllText(Path.Combine(physical, "fixture.txt"), "same owned child");
            Assert.Equal("same owned child", File.ReadAllText(Path.Combine(owned, "fixture.txt")));
        }
        finally { fixture.Dispose(); }
        Assert.False(Directory.Exists(owned));
        Assert.False(Directory.Exists(physical));
    }

    private sealed class Probe : TempDirTest
    {
        public string Owned => OwnedScratch;
        public string Physical => Tmp;
    }
}
