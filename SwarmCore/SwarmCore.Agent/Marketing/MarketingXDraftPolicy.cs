using System.Text;
using System.Text.RegularExpressions;

namespace SwarmCore.Agent.Marketing;

/// <summary>A conservative single-post draft budget, not a publishing or account entitlement.
/// Long links and multi-codepoint emoji may consume more units than X's composer.</summary>
public static partial class MarketingXDraftPolicy
{
    public const int MaximumUnits = 280;

    public static void Validate(string text)
    {
        if (text is not null && text.Any(character => character is '\ufeff' or '\ufffe' or '\uffff'))
            throw new ArgumentException("This X draft contains an unsupported hidden character. Remove it or paste the text again.");
        if (string.IsNullOrWhiteSpace(text) || CountUnits(text) > MaximumUnits)
            throw new ArgumentException("Shorten this X draft to 280 characters or fewer. Some links and emoji count differently in this app's conservative limit.");
    }

    public static int CountUnits(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var normalized = text.Normalize(NormalizationForm.FormC);
        var units = 0;
        var offset = 0;
        foreach (Match match in WebLinks().Matches(normalized))
        {
            var link = match.Value.TrimEnd('.', ',', '!', '?', ';', ':', ')', ']', '}');
            units += RawUnits(normalized.AsSpan(offset, match.Index - offset));
            // Never undercount a URL that the remote composer might not recognize or shorten.
            units += Math.Max(23, RawUnits(link.AsSpan()));
            offset = match.Index + link.Length;
        }
        return units + RawUnits(normalized.AsSpan(offset));
    }

    private static int RawUnits(ReadOnlySpan<char> text)
    {
        var total = 0;
        foreach (var rune in text.EnumerateRunes())
            // These emoji bases sit inside the otherwise single-weight Latin range.
            total += rune.Value is 0x00a9 or 0x00ae ? 2 : rune.Value is >= 0 and <= 0x10ff or >= 0x2000 and <= 0x200d
                or >= 0x2010 and <= 0x201f or >= 0x2032 and <= 0x2037 ? 1 : 2;
        return total;
    }

    // Include bare domains: X can shorten example.com as well as an explicit HTTPS URL.
    // Ambiguous URL-like spans still reserve 23; they are never shortened below raw weight.
    [GeneratedRegex("https?://[^\\s<>\\\"']+|(?<![\\p{L}\\p{N}_@])(?:[\\p{L}\\p{N}][\\p{L}\\p{N}-]*\\.)+[\\p{L}][\\p{L}\\p{N}-]*(?:[/:?#][^\\s<>\\\"']*)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex WebLinks();
}
