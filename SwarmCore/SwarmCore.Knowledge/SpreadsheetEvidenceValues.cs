using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SwarmCore.Knowledge;

/// <summary>Interpret stored spreadsheet temporal values without recalculating a
/// workbook or claiming that a normalized value reproduces its rendered display.</summary>
public static class SpreadsheetEvidenceValues
{
    public static string? BuiltInFormat(uint id) => id switch
    {
        14 => "mm-dd-yy", 15 => "d-mmm-yy", 16 => "d-mmm", 17 => "mmm-yy",
        18 => "h:mm AM/PM", 19 => "h:mm:ss AM/PM", 20 => "h:mm", 21 => "h:mm:ss",
        22 => "m/d/yy h:mm", 45 => "mm:ss", 46 => "[h]:mm:ss", 47 => "mmss.0", _ => null
    };

    public static string? TemporalInterpretation(string raw, string? format, bool date1904)
    {
        if (string.IsNullOrWhiteSpace(format) || !double.TryParse(raw, NumberStyles.Float,
            CultureInfo.InvariantCulture, out var serial) || !double.IsFinite(serial)) return null;
        var sections = new List<string>(); var section = new StringBuilder(); var quoted = false;
        for (var i = 0; i < format.Length; i++)
        {
            var c = format[i];
            if (c == '\\' && i + 1 < format.Length) { section.Append(c).Append(format[++i]); continue; }
            if (c == '"') quoted = !quoted;
            if (c == ';' && !quoted) { sections.Add(section.ToString()); section.Clear(); }
            else section.Append(c);
        }
        sections.Add(section.ToString());
        var conditions = sections.Select(s => Regex.Match(s, @"\[(<=|>=|<>|=|<|>)(-?\d+(?:\.\d+)?)\]", RegexOptions.CultureInvariant)).ToArray();
        string? selected = null;
        if (conditions.Any(c => c.Success))
        {
            for (var i = 0; i < Math.Min(3, sections.Count); i++)
            {
                if (!conditions[i].Success) { selected = sections[i]; break; }
                var limit = double.Parse(conditions[i].Groups[2].Value, CultureInfo.InvariantCulture);
                var matches = conditions[i].Groups[1].Value switch
                { "<" => serial < limit, ">" => serial > limit, "<=" => serial <= limit, ">=" => serial >= limit, "<>" => serial != limit, _ => serial == limit };
                if (matches) { selected = sections[i]; break; }
            }
        }
        else selected = sections[serial < 0 && sections.Count > 1 ? 1 : serial == 0 && sections.Count > 2 ? 2 : 0];
        if (selected is null) return null;
        var syntax = new StringBuilder(); quoted = false; var elapsed = false;
        for (var i = 0; i < selected.Length; i++)
        {
            var c = selected[i];
            if (c == '"') { quoted = !quoted; continue; }
            if (quoted) continue;
            if (c is '\\' or '_' or '*') { i++; continue; }
            if (c == '[')
            {
                var end = selected.IndexOf(']', i + 1);
                if (end < 0) return null;
                var token = selected[(i + 1)..end].ToLowerInvariant();
                if (Regex.IsMatch(token, "^(h+|m+|s+)$")) { elapsed = true; syntax.Append(token); }
                i = end; continue;
            }
            syntax.Append(char.ToLowerInvariant(c));
        }
        var code = syntax.ToString();
        var hasTime = code.Contains('h') || code.Contains('s');
        var hasDate = code.Contains('y') || code.Contains('d') || (code.Contains('m') && !hasTime);
        try
        {
            if (elapsed) return "elapsed time " + TimeSpan.FromDays(serial).ToString("c", CultureInfo.InvariantCulture);
            if (hasDate)
            {
                if (serial < 0) return "date cannot be interpreted as a supported Excel calendar date";
                if (!date1904 && serial < 1) return "Excel day zero is not a calendar date";
                if (!date1904 && Math.Floor(serial) == 60) return "1900-02-29 (Excel fictitious leap day, not a real calendar date)";
                var epoch = date1904 ? new DateTime(1904, 1, 1) : serial < 60 ? new DateTime(1899, 12, 31) : new DateTime(1899, 12, 30);
                var date = epoch.AddDays(serial);
                return "date " + date.ToString(hasTime || serial != Math.Floor(serial) ? "yyyy-MM-dd'T'HH:mm:ss.fffffff" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            if (hasTime) return "time of day " + TimeSpan.FromDays(serial - Math.Floor(serial)).ToString("c", CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
        { return "temporal value is outside the representable range"; }
        return null;
    }
}
