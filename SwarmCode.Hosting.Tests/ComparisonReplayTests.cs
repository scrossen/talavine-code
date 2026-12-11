using System.Text.Json;
using SwarmCore.Coding.Review;

namespace SwarmCode.Hosting.Tests;

public sealed class ComparisonReplayTests : TempDirTest
{
    [Fact]
    public async Task Concurrent_saves_remain_distinct_and_deletion_blocks_a_late_save()
    {
        var catalog = new WorkspaceSessionCatalog(Paths);
        var session = await catalog.CreateAsync(Tmp, "Replay ownership");
        var request = new ModelPanelReviewRequest("Compare implementations", ConversationId: session.Id);
        var owners = new FileTaskOwnership(Paths);
        var text = "  source\r\n" + new string('x', 24000) + "\nfinal line  ";
        var result = new ModelPanelReviewResult(true, null, request.Question,
            [new("alpha", "fixture/alpha", text, false, null, 1)], [], "alpha",
            new Dictionary<string, int>(), new Dictionary<string, int>(), "Preview");
        SavedComparison[] saved;
        using (var owner = owners.Acquire(session.Id))
        using (owners.Bind(owner))
        {
            saved = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ComparisonReplay.SaveAsync(Paths, request, result)));
            Assert.Equal(8, saved.Select(s => s.Key).Distinct().Count());
            foreach (var record in saved)
            {
                Assert.Null(record.SaveError);
                using var json = JsonDocument.Parse(await ComparisonReplay.ReadAsync(Paths, record.Key!));
                Assert.Equal(text, json.RootElement.GetProperty("result").GetProperty("answers")[0].GetProperty("text").GetString());
            }
        }
        await catalog.DeleteAsync(session.Id);
        Assert.True(new AttachmentStore(Paths).DeleteConversation(session.Id));
        var late = await ComparisonReplay.SaveAsync(Paths, request, result);
        Assert.Null(late.Key);
        Assert.NotNull(late.SaveError);
        Assert.False(Directory.Exists(Path.GetDirectoryName(saved[0].Path!)!));
        await Assert.ThrowsAsync<FileNotFoundException>(() => ComparisonReplay.ReadAsync(Paths, saved[0].Key!));
    }
}
