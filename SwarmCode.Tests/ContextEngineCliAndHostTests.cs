using Microsoft.Extensions.Configuration;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Context;

namespace SwarmCode.Tests;

public sealed class ContextEngineCliAndHostTests : IDisposable
{
    private readonly string _root;

    public ContextEngineCliAndHostTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "swarmcode-cli-ctx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void CliOptions_ParsesContextEngineOnAndOff_AndRejectsBoth()
    {
        var on = CliOptions.Parse(["--context-engine", "-p", "hello"]);
        Assert.Null(on.Error);
        Assert.True(on.ContextEngine);

        var off = CliOptions.Parse(["--no-context-engine", "-p", "hello"]);
        Assert.Null(off.Error);
        Assert.False(off.ContextEngine);

        var both = CliOptions.Parse(["--context-engine", "--no-context-engine"]);
        Assert.NotNull(both.Error);
    }

    [Fact]
    public async Task HostAvailability_ReflectsLivePreferenceToggle_AndHonorsExplicitOverride()
    {
        var paths = new SwarmCodeDataPaths(_root);
        var store = new AppPreferencesStore(paths);
        var availability = new SwarmCodeContextEngineAvailability(store);

        Assert.True(await availability.IsEnabledAsync());

        store.Update(p => p.ContextEngineEnabled = false);
        Assert.False(await availability.IsEnabledAsync());

        store.Update(p => p.ContextEngineEnabled = true);
        Assert.True(await availability.IsEnabledAsync());

        // Explicit CLI/experiment override wins over saved preference.
        var forcedOffConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [SwarmCodeContextEngineAvailability.OverrideKey] = "false" })
            .Build();
        var forcedOff = new SwarmCodeContextEngineAvailability(store, forcedOffConfig);
        Assert.False(await forcedOff.IsEnabledAsync());
    }
}
