using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SwarmCore.Knowledge;

/// <summary>
/// Source-neutral, lossless traversal. A page size bounds a response, never the
/// evidence set. Cursors survive process restarts and reject a changed manifest.
/// Hosts own authorization, source loading, persistence and model execution.
/// Offsets are UTF-16 coordinates in the exact extracted source text.
/// </summary>
public static class EvidenceTraversal
{
    public sealed record Position(string Manifest, int Source, int Offset);
    public sealed record Passage(string SourceId, string Version, int Start, int End, int Total, string Text);

    public static string Fingerprint(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public static string Manifest(string scope, IEnumerable<(string Id, string Version)> sources)
        => Fingerprint(JsonSerializer.Serialize(new { scope, sources = sources.Select(s => new { s.Id, s.Version }) }));

    public static string Encode(Position position)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(position)));

    public static Position Resume(string? cursor, string manifest, int sourceCount)
    {
        if (cursor is null) return new(manifest, 0, 0);
        Position p;
        try { p = JsonSerializer.Deserialize<Position>(Convert.FromBase64String(cursor)) ?? throw new FormatException(); }
        catch (Exception ex) when (ex is FormatException or JsonException)
        { throw new ArgumentException("Invalid evidence cursor. Restart the review.", nameof(cursor)); }
        if (p.Manifest != manifest)
            throw new InvalidOperationException("Evidence or access scope changed. Restart the review against the current sources.");
        if (p.Source < 0 || p.Source >= sourceCount || p.Offset < 0)
            throw new ArgumentException("Evidence cursor is outside this source set.", nameof(cursor));
        return p;
    }

    public static Passage Slice(string sourceId, string text, int offset, int chars)
    {
        if (offset < 0 || offset > text.Length || chars <= 0)
            throw new ArgumentOutOfRangeException(nameof(offset));
        var end = (int)Math.Min(text.Length, (long)offset + chars);
        // Never split a Unicode scalar between two pages.
        if (end < text.Length && end > offset && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end])) end--;
        if (end == offset && offset < text.Length)
            throw new ArgumentException("Page budget cannot hold the next Unicode character.", nameof(chars));
        return new(sourceId, Fingerprint(text), offset, end, text.Length, text[offset..end]);
    }

    public static bool Verifies(Passage passage, string original)
        => passage.Version == Fingerprint(original) && passage.Total == original.Length
            && passage.Start >= 0 && passage.End >= passage.Start && passage.End <= original.Length
            && original[passage.Start..passage.End] == passage.Text;

    /// <summary>Reduce a response page to the host's measured wire capacity using binary search.
    /// The caller must derive its continuation from the returned item count.</summary>
    public static T FitPage<T>(int requestedCount, Func<int, T> create, Func<T, int> measure, int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(requestedCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentNullException.ThrowIfNull(create);
        ArgumentNullException.ThrowIfNull(measure);

        if (requestedCount == 0)
        {
            var empty = create(0);
            if (measure(empty) <= capacity) return empty;
            throw new InvalidOperationException("One inventory item exceeds the response capacity; no items were omitted. Inspect that item's metadata locally.");
        }

        var full = create(requestedCount);
        if (measure(full) <= capacity) return full;
        if (requestedCount == 1)
            throw new InvalidOperationException("One inventory item exceeds the response capacity; no items were omitted. Inspect that item's metadata locally.");

        var best = create(1);
        if (measure(best) > capacity)
            throw new InvalidOperationException("One inventory item exceeds the response capacity; no items were omitted. Inspect that item's metadata locally.");

        var low = 1;
        var high = requestedCount - 1;
        while (low < high)
        {
            var mid = low + (high - low + 1) / 2;
            var candidate = create(mid);
            if (measure(candidate) <= capacity)
            {
                best = candidate;
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }
        return best;
    }

    /// <summary>Fit one transport response without changing total source coverage.
    /// The host measures its actual serialized envelope and supplies its response budget.</summary>
    public static Passage SliceToBudget(string sourceId, string text, int offset, int chars,
        Func<Passage, int> measure, int capacity)
    {
        ArgumentNullException.ThrowIfNull(measure);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        var passage = Slice(sourceId, text, offset, chars);
        while (measure(passage) > capacity)
        {
            var length = passage.End - offset;
            if (length <= 1) throw new ArgumentException("Response budget cannot hold the next source character.", nameof(capacity));
            var end = offset + length / 2;
            if (char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end])) end--;
            if (end == offset) throw new ArgumentException("Response budget cannot hold the next Unicode character.", nameof(capacity));
            passage = passage with { End = end, Text = text[offset..end] };
        }
        return passage;
    }
}
