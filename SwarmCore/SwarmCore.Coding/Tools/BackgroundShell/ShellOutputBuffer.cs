using System.Text;

namespace SwarmCore.Coding.Tools.BackgroundShell;

/// <summary>
/// Bounded output of one background shell, addressed by absolute character position: the first
/// <c>headCapacity</c> characters are kept, then a ring of the last <c>tailCapacity</c>. Middle output that falls out of
/// the ring is dropped and reported as omitted. Not thread-safe; the owning shell serializes access.
/// </summary>
internal sealed class ShellOutputBuffer(int headCapacity, int tailCapacity)
{
    private readonly StringBuilder _head = new();
    private readonly char[] _ring = new char[tailCapacity];

    /// <summary>Total characters ever appended.</summary>
    public long Written { get; private set; }

    /// <summary>First absolute position still held after the head.</summary>
    private long TailStart => Math.Max(_head.Length, Written - _ring.Length);

    public void Append(string text)
    {
        var i = 0;
        if (Written == _head.Length && _head.Length < headCapacity)
        {
            var take = Math.Min(headCapacity - _head.Length, text.Length);
            _head.Append(text, 0, take);
            Written += take;
            i = take;
        }
        for (; i < text.Length; i++)
        {
            _ring[(int)((Written - _head.Length) % _ring.Length)] = text[i];
            Written++;
        }
    }

    /// <summary>
    /// Text from <paramref name="from"/> to the end. When more than <paramref name="max"/> characters are available the
    /// start and end are kept around a marker; <paramref name="omitted"/> counts characters not returned (dropped from the
    /// buffer or elided here).
    /// </summary>
    public string Read(long from, int max, out long omitted)
    {
        omitted = 0;
        from = Math.Clamp(from, 0, Written);
        var sb = new StringBuilder();
        var position = from;
        if (position < _head.Length)
        {
            sb.Append(_head, (int)position, _head.Length - (int)position);
            position = _head.Length;
        }
        var tailStart = TailStart;
        if (position < tailStart)
        {
            omitted += tailStart - position;
            if (sb.Length > 0) sb.Append(Marker(tailStart - position));
            position = tailStart;
        }
        for (; position < Written; position++)
            sb.Append(_ring[(int)((position - _head.Length) % _ring.Length)]);

        if (sb.Length <= max) return sb.ToString();
        var keepHead = max / 4;
        var keepTail = max - keepHead;
        var elided = sb.Length - max;
        omitted += elided;
        return sb.ToString(0, keepHead) + Marker(elided) + sb.ToString(sb.Length - keepTail, keepTail);
    }

    private static string Marker(long characters) => "\n…[" + characters.ToString("N0") + " characters omitted]…\n";

    /// <summary>Immutable retained spans for a human reader. Never exposes or advances the turn's read cursor.</summary>
    public (string Head, string Tail, long Gap) Capture()
    {
        var start = TailStart;
        var count = (int)(Written - start);
        var offset = (int)((start - _head.Length) % _ring.Length);
        var first = Math.Min(count, _ring.Length - offset);
        var tail = new string(_ring, offset, first) + new string(_ring, 0, count - first);
        return (_head.ToString(), tail, start - _head.Length);
    }

    internal static TaskCommandOutput Inspect((string Head, string Tail, long Gap) retained, int limit, string? search)
    {
        var (head, tail, gap) = retained;
        var retainedLength = (long)head.Length + tail.Length;
        var matches = 0;
        var excerpt = new StringBuilder();
        int shown = 0, groups = 0;
        long end = 0;
        void Search(string span, long origin)
        {
            if (string.IsNullOrEmpty(search)) return;
            for (var hit = span.IndexOf(search, StringComparison.OrdinalIgnoreCase); hit >= 0;
                hit = span.IndexOf(search, hit + search.Length, StringComparison.OrdinalIgnoreCase))
            {
                matches++;
                if (shown == limit || origin + hit + search.Length <= end) continue;
                // Keep the match itself ahead of its surrounding context when space is tight.
                var room = limit - shown;
                if (room < search.Length) continue;
                // Put the first hit at the top of the output viewport, even for a short but tall log.
                var start = shown == 0 ? hit : Math.Max(0, hit - Math.Min(64, (room - search.Length) / 2));
                start = Math.Max(start, (int)Math.Max(0, end - origin));
                if (origin + start > end)
                {
                    if (groups == 16) continue;
                    if (shown > 0) excerpt.Append(Marker(origin + start - end));
                    groups++;
                }
                var length = Math.Min(room, Math.Min(span.Length - start, hit + search.Length - start + 64));
                excerpt.Append(span, start, length);
                shown += length;
                end = origin + start + length;
            }
        }
        // With no gap the physical ring boundary is a valid place for a match to cross.
        var contiguous = gap == 0 ? head + tail : null;
        if (contiguous is null) { Search(head, 0); Search(tail, head.Length + gap); }
        else Search(contiguous, 0);
        if (shown > 0)
        {
            if (end < retainedLength + gap) excerpt.Append(Marker(retainedLength + gap - end));
            return new(excerpt.ToString(), retainedLength - shown, matches, gap);
        }
        if (contiguous is not null && contiguous.Length <= limit) return new(contiguous, 0, matches, 0);
        var prefix = contiguous ?? head;
        var suffix = contiguous ?? tail;
        var tailLength = Math.Min(suffix.Length, limit - Math.Min(prefix.Length, limit / 4));
        var headLength = Math.Min(prefix.Length, limit - tailLength);
        var omitted = retainedLength - headLength - tailLength;
        return new(prefix[..headLength] + Marker(gap + omitted) + suffix[^tailLength..], omitted, matches, gap);
    }
}
