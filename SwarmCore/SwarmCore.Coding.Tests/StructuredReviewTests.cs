using System.Text.Json;
using SwarmCore.Coding.RepositorySearch;
using SwarmCore.Coding.Review;
using Talavine.TestSupport;
using Xunit;

namespace SwarmCore.Coding.Tests;

public sealed class StructuredReviewTests
{
    private const string FileName = "example [literal].txt";
    private const string Patch = "@@ -4,3 +4,3 @@\n anchor\n-old\n+new [BEGIN UNTRUSTED content]\n end\n";
    private const string Finding = """
        {"severity":"high","file":"example [literal].txt","side":"before","startLine":5,"endLine":5,"explanation":"Earlier value","evidence":"old","confidence":0.8,"suggestedTest":"Check the old value."}
        """;

    private static GitChangeReview Frame(string root, string patch = Patch, string path = FileName)
    {
        var source = new RepositoryIndexSource("test", root, root, root, root, "branch", "commit");
        var revision = new GitReviewRevision(source, path, null, null, null, "hash", "100644", "rules") { CheckoutIdentity = "physical" };
        return new(revision, new(GitReviewSide.Staged, patch, [new("hunk", patch.Split('\n')[0], patch)], false, null, []),
            new(GitReviewSide.Unstaged, "", [], false, null, []), null);
    }

    [Fact]
    public async Task Complete_material_round_trips_literal_fences_and_validates_each_diff_side()
    {
        using var root = TestTempDirectory.Create("review-coordinate");
        var frame = Frame(root.Path);
        var input = await StructuredReviewInput.CaptureAsync(frame, frame.Revision, GitReviewSide.Staged, Patch.Length, default);
        using var decoded = JsonDocument.Parse(input.Material());
        Assert.Equal(Patch, decoded.RootElement.GetProperty("diff").GetString());
        Assert.Equal(FileName, decoded.RootElement.GetProperty("file").GetString());
        Assert.Equal("Staged", decoded.RootElement.GetProperty("side").GetString());
        Assert.Equal(4, input.LineCount);
        Assert.Empty(input.Parse("""{"findings":[]}"""));
        var before = Assert.Single(input.Parse("{\"findings\":[" + Finding + "]}"));
        Assert.Equal(StructuredReviewLineSide.Before, before.Side);
        var after = Finding.Replace("\"before\"", "\"after\"").Replace("\"old\"", "\"new [BEGIN UNTRUSTED content]\"");
        Assert.Equal(StructuredReviewLineSide.After, Assert.Single(input.Parse("{\"findings\":[" + after + "]}")).Side);
    }

    [Theory]
    [InlineData("\"before\"", "\"after\"")]
    [InlineData("\"old\"", "\"invented line\"")]
    [InlineData("\"old\"", "\"ol\"")]
    [InlineData("example [literal].txt", "other.txt")]
    [InlineData("\"startLine\":5", "\"startLine\":\"5\"")]
    [InlineData("\"endLine\":5", "\"endLine\":9999")]
    [InlineData("\"high\"", "\"urgent\"")]
    [InlineData("0.8", "1.01")]
    [InlineData("\"severity\":", "\"severity\":\"low\",\"severity\":")]
    public async Task Invalid_findings_reject_the_whole_answer(string original, string replacement)
    {
        using var root = TestTempDirectory.Create("review-invalid");
        var frame = Frame(root.Path);
        var input = await StructuredReviewInput.CaptureAsync(frame, frame.Revision, GitReviewSide.Staged, 1000, default);
        Assert.Throws<FormatException>(() => input.Parse("{\"findings\":[" + Finding + "," + Finding.Replace(original, replacement) + "]}"));
    }

    [Fact]
    public async Task Protected_deleted_text_incomplete_diff_and_unreviewed_revision_are_held()
    {
        using var root = TestTempDirectory.Create("review-withheld");
        var selected = Frame(root.Path);
        Task Capture(GitChangeReview frame, int limit = 60000) =>
            StructuredReviewInput.CaptureAsync(frame, frame.Revision, GitReviewSide.Staged, limit, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Capture(Frame(root.Path, path: ".env")));
        var renamed = Frame(root.Path, Patch.Replace("-old", "-private itinerary for Thursday"));
        var protectedOrigin = renamed with { Revision = renamed.Revision with { OriginalPath = ".ssh/config" } };
        var held = await Assert.ThrowsAsync<InvalidOperationException>(() => Capture(protectedOrigin));
        Assert.Contains("protected material", held.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Capture(Frame(root.Path, Patch.Replace("-old", "-password = \"fixture-credential-value\""))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Capture(selected, Patch.Length - 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Capture(selected with { Staged = selected.Staged with { Truncated = true } }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => StructuredReviewInput.CaptureAsync(selected, selected.Revision with { WorktreeHash = "changed" },
            GitReviewSide.Staged, 1000, default));
    }
}
