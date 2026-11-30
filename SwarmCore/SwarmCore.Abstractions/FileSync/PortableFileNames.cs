using System.Text;

namespace SwarmCore.Abstractions.FileSync;

/// <summary>
/// Portable leaf-name policy for untrusted files crossing operating systems.
/// Legal leading dots are preserved; traversal is the relative-path caller's responsibility.
/// </summary>
public static class PortableFileNames
{
    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Strip path separators and any character the OS would reject, collapsing
    /// to a single safe leaf name. Never returns a path — only a file name.
    /// </summary>
    public static string Sanitize(string name)
    {
        // Defend against a peer sending "..\..\evil" or "C:\Windows\x": keep
        // only the leaf, then scrub invalid chars.
        // Path.GetFileName only recognizes the current OS's separators. A name
        // received from Windows still needs to lose backslash-delimited path
        // components when this code is running on macOS (and vice versa).
        var cut = name.LastIndexOfAny(['/', '\\']);
        var leaf = cut >= 0 ? name[(cut + 1)..] : name;
        if (string.IsNullOrEmpty(leaf)) leaf = name;
        leaf = NormalizeUnicode(leaf);

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(leaf.Length);
        foreach (var ch in leaf)
        {
            // Control characters are legal on POSIX but never useful in a
            // received file name, and they are invalid on Windows.
            if (ch < 0x20 || ch == 0x7F || ch is '/' or '\\' or '<' or '>' or ':' or '"' or '|' or '?' or '*' || Array.IndexOf(invalid, ch) >= 0)
                sb.Append('_');
            else
                sb.Append(ch);
        }

        var cleaned = sb.ToString().Trim().TrimEnd('.', ' ');
        if (string.IsNullOrEmpty(cleaned)) return "untitled";
        return IsWindowsReservedName(cleaned) ? "_" + cleaned : cleaned;
    }

    /// <summary>
    /// True when the stem (text before the first dot) is a Windows reserved
    /// device name. Such names cannot be created on Windows at all, so a Mac
    /// sending <c>aux.log</c> would otherwise fail on the PC.
    /// </summary>
    public static bool IsWindowsReservedName(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var dot = name.IndexOf('.');
        var stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ');
        return WindowsReservedNames.Contains(stem);
    }

    private static string NormalizeUnicode(string value)
    {
        try
        {
            return value.IsNormalized(NormalizationForm.FormC) ? value : value.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // Invalid surrogate pairs cannot be normalized; the invalid-char
            // pass below still produces a usable name.
            return value;
        }
    }
}
