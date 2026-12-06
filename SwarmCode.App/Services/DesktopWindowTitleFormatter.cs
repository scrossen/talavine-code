using System.Globalization;
using System.Reflection;

namespace SwarmCode.App.Services;

/// <summary>
/// Builds the main desktop window title so local and release builds can be told
/// apart even when they share the same semantic version number.
/// </summary>
public static class DesktopWindowTitleFormatter
{
    public const string BuildTimestampMetadataKey = "TalavineBuildTimestampUtc";

    public static DateTimeOffset? ReadBuildTimestampUtc(Assembly? assembly)
    {
        if (assembly is null)
            return null;

        foreach (var metadata in assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (!string.Equals(metadata.Key, BuildTimestampMetadataKey, StringComparison.Ordinal))
                continue;

            if (DateTimeOffset.TryParse(
                metadata.Value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed))
            {
                return parsed.ToUniversalTime();
            }
        }

        return null;
    }

    public static string FormatMainWindowTitle(
        string applicationTitle,
        string? versionString,
        Assembly? assembly,
        TimeZoneInfo? displayTimeZone = null,
        CultureInfo? culture = null)
        => FormatMainWindowTitle(
            applicationTitle,
            versionString,
            ReadBuildTimestampUtc(assembly),
            displayTimeZone,
            culture);

    public static string FormatMainWindowTitle(
        string applicationTitle,
        string? versionString,
        DateTimeOffset? buildTimestampUtc,
        TimeZoneInfo? displayTimeZone = null,
        CultureInfo? culture = null)
    {
        var appName = string.IsNullOrWhiteSpace(applicationTitle)
            ? "Talavine Code"
            : applicationTitle.Trim();
        var baseTitle = string.IsNullOrWhiteSpace(versionString)
            ? appName
            : $"{appName} v{versionString.Trim()}";

        if (!buildTimestampUtc.HasValue)
            return baseTitle;

        var localBuildTime = TimeZoneInfo.ConvertTime(
            buildTimestampUtc.Value,
            displayTimeZone ?? TimeZoneInfo.Local);
        var formatted = localBuildTime.ToString(
            "MMM d, yyyy h:mm tt",
            culture ?? CultureInfo.CurrentCulture);

        return $"{baseTitle} (built {formatted})";
    }
}
