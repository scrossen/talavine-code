using SwarmCode.Hosting;
using SwarmCore.Missions;

namespace SwarmCode.Hosting.Tests;

public sealed class OwnedScratchClaimsTests : TempDirTest
{
    [Fact]
    public void Claims_are_recorded_outside_the_workspace_found_by_path_held_by_their_first_claimant_and_released()
    {
        var claims = new FileOwnedScratchClaims(Paths);
        var path = Path.Combine(Paths.RootDirectory, "workspace", "TestResults", "goal-abcdef12-probe");
        Assert.Null(claims.Find(path));
        var mine = new OwnedScratchClaim(path, "abcdef1234", "conversation", DateTime.UtcNow, "probe");
        Assert.True(claims.TryRecord(mine));
        Assert.True(claims.TryRecord(mine));                                                     // same claimant again is fine
        Assert.False(claims.TryRecord(mine with { GoalId = "ffffffff00", ConversationId = "other" }));   // held by the first claimant
        Assert.Equal("abcdef1234", claims.Find(path)!.GoalId);
        Assert.True(File.Exists(Path.Combine(Paths.RootDirectory, "owned-claims.json")));
        Assert.Equal("abcdef1234", new FileOwnedScratchClaims(Paths).Find(path)!.GoalId);      // durable across instances
        claims.Release(path);
        Assert.Null(claims.Find(path)); Assert.Null(new FileOwnedScratchClaims(Paths).Find(path));
        File.WriteAllText(Path.Combine(Paths.RootDirectory, "owned-claims.json"), "{not json");
        Assert.Throws<InvalidDataException>(() => new FileOwnedScratchClaims(Paths).Find(path));   // a damaged record trusts nothing
    }
}
