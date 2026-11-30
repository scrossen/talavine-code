using System.Globalization;

namespace SwarmCore.Chat.Components;

/// <summary>Only a display excerpt; the owning message and original request remain untouched.</summary>
internal static class ChatUserRequestPresentation
{
    public static bool NeedsPreview(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (value.Length > 600) return true;
        var lines = 1;
        for (var i = 0; i < value.Length; i++)
            if ((value[i] == '\n' || value[i] == '\r' && (i + 1 == value.Length || value[i + 1] != '\n')) && ++lines > 8)
                return true;
        return false;
    }

    public static string Preview(string value)
    {
        // Bound formatting work even for a single unusually large combining sequence.
        var window = value.Length > 1024 ? value[..1024] : value;
        var elements = StringInfo.ParseCombiningCharacters(window);
        var count = window.Length < value.Length ? Math.Max(0, elements.Length - 1) : elements.Length;
        var lines = 1;
        var end = 0;
        for (var i = 0; i < Math.Min(280, count); i++)
        {
            var next = i + 1 < elements.Length ? elements[i + 1] : window.Length;
            var element = window.AsSpan(elements[i], next - elements[i]);
            if ((element.Contains('\r') || element.Contains('\n')) && ++lines > 3) break;
            end = next;
        }
        if (end > 0 && end < value.Length)
        {
            var word = value.LastIndexOf(' ', end - 1, end);
            if (word >= end * 2 / 3) end = word;
        }
        var preview = value[..end].TrimEnd();
        return preview.Length == 0 ? "Long request…" : preview + (end < value.Length ? "…" : "");
    }
}
