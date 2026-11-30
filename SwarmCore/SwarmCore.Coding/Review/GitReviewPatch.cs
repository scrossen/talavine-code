using System.Security.Cryptography;
using System.Text;

namespace SwarmCore.Coding.Review;

internal static class GitReviewPatch
{
    internal const int MaxDiffBytes = 96 * 1024;
    private const int MaxHunks = 60;
    private const string FileName = "reviewed-content";

    public static async Task<GitReviewDiff> DescribeAsync(string scratch, GitReviewSide side, byte[]? before, byte[]? after,
        string? reason, IReadOnlyList<GitReviewAction> actions, CancellationToken ct)
    {
        if (reason is not null) return new(side, "", [], false, reason, []);
        var left = Path.Combine(scratch, "before");
        var right = Path.Combine(scratch, "after");
        await File.WriteAllBytesAsync(left, before ?? [], ct).ConfigureAwait(false);
        await File.WriteAllBytesAsync(right, after ?? [], ct).ConfigureAwait(false);
        var diff = await GitReviewProcess.RunAsync(scratch, ["diff", "--no-index", "--no-ext-diff", "--no-textconv", "--no-color",
            "--text", "--unified=3", "--", "before", "after"], MaxDiffBytes, ct, allowDiff: true, admitTruncation: true,
            isolateScratch: true).ConfigureAwait(false);
        var text = Encoding.UTF8.GetString(diff.Bytes);
        var hunks = Parse(text);
        var limited = diff.Truncated || hunks.Count > MaxHunks || text.Count(ch => ch == '\n') > 500;
        return new(side, string.Concat(hunks.Take(MaxHunks).Select(hunk => hunk.Text)), limited ? [] : hunks,
            limited, limited ? "This diff exceeds the review limit. Open the file for the full change." : null, limited ? [] : actions);
    }

    public static async Task<byte[]> ApplyAsync(string scratch, byte[] current, GitReviewHunk hunk, bool reverse, CancellationToken ct)
    {
        var path = Path.Combine(scratch, FileName);
        await File.WriteAllBytesAsync(path, current, ct).ConfigureAwait(false);
        var diff = GitReviewProcess.Utf8.GetBytes($"--- a/{FileName}\n+++ b/{FileName}\n{hunk.Text}");
        string[] args = reverse ? ["apply", "--reverse", "--whitespace=nowarn", "-"] : ["apply", "--whitespace=nowarn", "-"];
        await GitReviewProcess.RunAsync(scratch, args, GitReviewProcess.MetadataLimit, ct, input: diff, isolateScratch: true).ConfigureAwait(false);
        return await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
    }

    public static bool IsText(byte[]? content)
    {
        if (content is null) return true;
        if (Array.IndexOf(content, (byte)0) >= 0) return false;
        try { _ = GitReviewProcess.Utf8.GetCharCount(content); return true; }
        catch (DecoderFallbackException) { return false; }
    }

    private static IReadOnlyList<GitReviewHunk> Parse(string diff)
    {
        var result = new List<GitReviewHunk>();
        var start = -1;
        for (var line = 0; line < diff.Length;)
        {
            if (diff.AsSpan(line).StartsWith("@@ ", StringComparison.Ordinal))
            {
                if (start >= 0) Add(diff[start..line]);
                start = line;
            }
            var next = diff.IndexOf('\n', line);
            if (next < 0) break;
            line = next + 1;
        }
        if (start >= 0) Add(diff[start..]);
        return result;

        void Add(string body)
        {
            var header = body.Split('\n', 2)[0].TrimEnd('\r');
            var id = Convert.ToHexString(SHA256.HashData(GitReviewProcess.Utf8.GetBytes(body)));
            result.Add(new(id, header, body));
        }
    }
}
