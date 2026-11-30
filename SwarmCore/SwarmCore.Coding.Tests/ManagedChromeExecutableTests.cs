using SwarmCore.Coding.Computer;
using System.Diagnostics;
using System.Text.Json;
using Talavine.TestSupport;

namespace SwarmCore.Coding.Tests;

public sealed class ManagedChromeExecutableTests
{
    private const string Personal = "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome";
    private const string Testing = "/Applications/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing";
    private const string Bundled = "/cache/chromium/Chromium.app/Contents/MacOS/Chromium";

    [Fact]
    public void A_missing_managed_runtime_never_falls_back_to_the_installed_personal_app()
    {
        var installs = 0;
        Assert.Throws<IOException>(() => ManagedChromeExecutable.Resolve([Personal, Testing, Bundled], null,
            p => p == Personal, _ => throw new Exception("Do not start personal Chrome to inspect its version."),
            () => installs++));
        Assert.Equal(1, installs);
        Assert.False(ManagedChromeExecutable.HasSeparateAppIdentity(Personal));
    }

    [Fact]
    public void First_use_installs_and_selects_the_separate_pinned_runtime()
    {
        var installed = false;
        var result = ManagedChromeExecutable.Resolve([Personal, Bundled], null,
            p => p == Personal || installed && p == Bundled,
            _ => throw new Exception("A new profile has no minimum version."), () => installed = true);
        Assert.Equal(Bundled, result);
        Assert.True(installed);
    }

    [Fact]
    public void Existing_profiles_select_a_compatible_separate_browser_without_downgrading()
    {
        Assert.Equal(Bundled, ManagedChromeExecutable.Resolve([Testing, Bundled], new Version(156, 0, 8078, 49),
            _ => true, p => p == Testing ? new(143, 0, 7499, 4) : new(156, 0, 8078, 80),
            () => throw new Exception("A compatible installation already exists.")));
    }

    [Fact]
    public void An_older_runtime_is_refused_without_opening_or_resetting_the_existing_profile()
    {
        var error = Assert.Throws<IOException>(() => ManagedChromeExecutable.Resolve([Testing, Bundled], new Version(156, 0, 8078, 49),
            _ => true, _ => new(143, 0, 7499, 4), () => throw new Exception("Reinstalling the pinned old version cannot help.")));
        Assert.Contains("saved browser data has not been changed", error.Message);
    }

    private sealed class ManagedMacBrowserFactAttribute : FactAttribute
    {
        public ManagedMacBrowserFactAttribute()
        {
            if (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("SWARMCODE_MANAGED_CHROME_PROOF") != "1")
                Skip = "Set SWARMCODE_MANAGED_CHROME_PROOF=1 on macOS to exercise the separate browser with a disposable profile.";
        }
    }

    [ManagedMacBrowserFact]
    public void Production_launcher_checks_an_existing_profile_version_and_never_starts_the_personal_app()
    {
        using var root = TestTempDirectory.Create("managed-mac-browser");
        File.WriteAllText(Path.Combine(root.Path, "Last Version"), "1.0.0.0");
        File.WriteAllText(Path.Combine(root.Path, "preserve-fixture.txt"), "existing profile data");
        Process? owned = null;
        try
        {
            var options = new CodingComputerOptions { UsePersonalChrome = false, BrowserProfileDirectory = root.Path, Headless = true };
            var endpoint = SharedChromeProcess.GetEndpoint(options, default);
            using var marker = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.Path, "swarmcode-connection.json")));
            owned = Process.GetProcessById(marker.RootElement.GetProperty("Pid").GetInt32());
            Assert.True(ManagedChromeExecutable.HasSeparateAppIdentity(owned.MainModule!.FileName));
            Assert.Equal(endpoint, SharedChromeProcess.GetEndpoint(options, default));
            Assert.Equal("existing profile data", File.ReadAllText(Path.Combine(root.Path, "preserve-fixture.txt")));
        }
        finally
        {
            if (owned is not null)
                using (owned)
                {
                    if (!owned.HasExited) owned.Kill(entireProcessTree: true);
                    Assert.True(owned.WaitForExit(10_000));
                }
        }
    }
}
