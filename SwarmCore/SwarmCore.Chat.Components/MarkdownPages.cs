namespace SwarmCore.Chat.Components;

/// <summary>Lossless text ranges for bounded rendering, with no total-document cutoff.</summary>
public static class MarkdownPages
{
    public sealed record Page(int Start, int Length)
    {
        public string Read(string source) => source.Substring(Start, Length);
    }

    public static IReadOnlyList<Page> Create(string source, int pageCharacters = 24000,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (pageCharacters < 2) throw new ArgumentOutOfRangeException(nameof(pageCharacters));
        var pages = new List<Page>();
        var start = 0;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var end = (int)Math.Min(source.Length, (long)start + pageCharacters);
            if (end < source.Length)
            {
                // Prefer paragraph boundaries, keeping a citation paragraph
                // with the quotation immediately following it where it fits.
                var boundary = 0;
                for (var i = start; i < end - 1; i++)
                {
                    var after = source[i] == '\n' && source[i + 1] == '\n' ? i + 2
                        : i + 3 < end && source.AsSpan(i, 4).SequenceEqual("\r\n\r\n") ? i + 4 : 0;
                    if (after > 0 && after <= end && (after == source.Length || source[after] != '>'))
                        boundary = after;
                }
                if (boundary > start) end = boundary;
                if (end > start && char.IsHighSurrogate(source[end - 1]) && char.IsLowSurrogate(source[end])) end--;
            }
            pages.Add(new(start, end - start));
            start = end;
        } while (start < source.Length);
        return pages;
    }
}
