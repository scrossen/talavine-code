using Talavine.TestSupport;

namespace SwarmCode.Tests;

/// <summary>
/// The Self-improvement page's expanded Details/Evidence blocks hold auto-generated report text
/// full of long unbroken tokens (worktree paths, branch names, SHAs). <c>white-space: pre-wrap</c>
/// alone only breaks at whitespace, so such a token overflows the card instead of wrapping.
/// </summary>
public class SelfImprovementDetailsWrapSourceTests
{
    [Fact]
    public void Details_and_evidence_blocks_wrap_long_unbroken_tokens()
    {
        var razor = SourceTree.ReadAllText("SwarmCode.App", "Components", "Pages", "SelfImprovement.razor");

        Assert.Contains("overflow-wrap", ExtractPreTag(razor, "@i.Details"));
        Assert.Contains("overflow-wrap", ExtractPreTag(razor, "@i.Evidence"));
    }

    private static string ExtractPreTag(string source, string content)
    {
        var marker = $">{content}<";
        var contentIndex = source.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(contentIndex >= 0, $"Could not find '{marker}' in SelfImprovement.razor.");
        var openStart = source.LastIndexOf("<pre", contentIndex, StringComparison.Ordinal);
        Assert.True(openStart >= 0, $"Could not find the <pre> opening tag before '{marker}'.");
        return source[openStart..(contentIndex + marker.Length)];
    }
}
