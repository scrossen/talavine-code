using System.Globalization;
using SwarmCore.Coding.Observability;

namespace SwarmCode.App.Services;

/// <summary>Display only: never changes a saved name, objective or execution identity.</summary>
public static class GoalDisplayText
{
    public static string Title(string? preferred, string? fallback = null)
    {
        var value = string.IsNullOrWhiteSpace(preferred) ? fallback : preferred;
        if (string.IsNullOrWhiteSpace(value)) return "Ongoing work";
        var firstLine = value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var clean = string.Join(' ', GoalProgressView.Text(firstLine, 1000).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length == 0 ? "Ongoing work" : Preview(clean, 88);
    }

    public static string Preview(string? value, int maximum = 280)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var elements = StringInfo.ParseCombiningCharacters(value);
        if (elements.Length <= maximum) return value;
        var cut = elements[maximum];
        var space = value.LastIndexOf(' ', cut - 1, cut);
        if (space >= cut * 2 / 3) cut = space;
        return value[..cut].TrimEnd() + "…";
    }
}
