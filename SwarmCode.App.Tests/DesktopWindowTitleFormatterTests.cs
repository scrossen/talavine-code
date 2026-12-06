using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using SwarmCode.App.Services;

namespace SwarmCode.App.Tests;

public sealed class DesktopWindowTitleFormatterTests
{
    [Fact]
    public void FormatMainWindowTitle_IncludesVersionAndLocalBuildTimestamp()
    {
        var utc = new DateTimeOffset(2026, 12, 3, 5, 25, 0, TimeSpan.Zero);
        var mountain = TimeZoneInfo.CreateCustomTimeZone("MST-Test", TimeSpan.FromHours(-7), "MST", "MST");

        var title = DesktopWindowTitleFormatter.FormatMainWindowTitle(
            "Talavine Code",
            "1.0.0",
            utc,
            displayTimeZone: mountain,
            culture: CultureInfo.GetCultureInfo("en-US"));

        Assert.Equal("Talavine Code v1.0.0 (built Dec 2, 2026 10:25 PM)", title);
    }

    [Fact]
    public void FormatMainWindowTitle_FallsBackCleanlyWhenTimestampOrVersionMissing()
    {
        var utc = new DateTimeOffset(2026, 12, 3, 5, 25, 0, TimeSpan.Zero);
        var mountain = TimeZoneInfo.CreateCustomTimeZone("MST-Test", TimeSpan.FromHours(-7), "MST", "MST");

        Assert.Equal(
            "Talavine Code v1.0.0",
            DesktopWindowTitleFormatter.FormatMainWindowTitle("Talavine Code", "1.0.0", (DateTimeOffset?)null));
        Assert.Equal(
            "Talavine Goals (built Dec 2, 2026 10:25 PM)",
            DesktopWindowTitleFormatter.FormatMainWindowTitle("Talavine Goals", null, utc, mountain, CultureInfo.GetCultureInfo("en-US")));
    }

    [Fact]
    public void ReadBuildTimestampUtc_ParsesAssemblyMetadataAttribute()
    {
        var expected = new DateTimeOffset(2026, 12, 3, 5, 25, 12, TimeSpan.Zero);
        var assembly = CreateAssemblyWithMetadata(
            DesktopWindowTitleFormatter.BuildTimestampMetadataKey,
            expected.ToString("O", CultureInfo.InvariantCulture));

        Assert.Equal(expected, DesktopWindowTitleFormatter.ReadBuildTimestampUtc(assembly));
    }

    [Fact]
    public void SwarmCodeAppProjectAndDesktopHostWireBuildTimestampIntoTitleBar()
    {
        var root = FindRepoRoot();
        var csproj = File.ReadAllText(Path.Combine(root, "SwarmCode.App", "SwarmCode.App.csproj"));
        var host = File.ReadAllText(Path.Combine(root, "SwarmCode.App", "DesktopHost.cs"));

        Assert.Contains("TalavineBuildTimestampUtc", csproj, StringComparison.Ordinal);
        Assert.Contains("AssemblyMetadata Include=\"TalavineBuildTimestampUtc\"", csproj, StringComparison.Ordinal);
        Assert.Contains("DesktopWindowTitleFormatter.FormatMainWindowTitle(", host, StringComparison.Ordinal);
    }

    private static Assembly CreateAssemblyWithMetadata(string key, string value)
    {
        var ctor = typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!;
        var builder = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName($"SwarmCodeBuildTimestampTest_{Guid.NewGuid():N}"),
            AssemblyBuilderAccess.Run,
            [new CustomAttributeBuilder(ctor, [key, value])]);
        return builder;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SwarmCode.App", "SwarmCode.App.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }
}
