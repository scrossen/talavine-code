using SwarmCore.LlmRouting.Configuration;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCode.Hosting.Tests;

[Trait("LlmMode", "Mock")]
public sealed class SetupStatusTests : TempDirTest
{
    [Fact]
    public async Task Empty_profile_without_clis_or_keys_requires_starting_configuration()
    {
        var status = await SetupStatus.ReadAsync(Paths, new UserSettingsFile(Paths), _ => Task.FromResult(false), _ => false);
        Assert.False(status.HasStartingConfiguration);
        Assert.Equal(CodingRefusalFallbackState.NotConfigured, status.Fallback.State);
    }

    [Fact]
    public async Task Each_kind_of_starting_configuration_is_named()
    {
        var cli = await SetupStatus.ReadAsync(Paths, new UserSettingsFile(Paths), _ => Task.FromResult(false), p => p == SubscriptionCliCatalog.CodexCliProvider);
        Assert.True(cli.HasStartingConfiguration); Assert.Equal(["Codex"], cli.Clis);

        var allClis = await SetupStatus.ReadAsync(Paths, new UserSettingsFile(Paths), _ => Task.FromResult(false), _ => true);
        Assert.Equal(["Claude Code", "Codex", "Gemini CLI", "Grok Build CLI"], allClis.Clis);

        var key = await SetupStatus.ReadAsync(Paths, new UserSettingsFile(Paths), p => Task.FromResult(p == "OpenRouter"), _ => false);
        Assert.True(key.HasStartingConfiguration); Assert.Equal(["OpenRouter"], key.KeyProviders);

        await new ModelSourcesStore(Paths).SaveAsync(new(0, [new ConfiguredModelSource { Name = "local", Kind = "Compatible", Endpoint = "http://127.0.0.1:1234/v1", Model = "model" }]));
        var source = await SetupStatus.ReadAsync(Paths, new UserSettingsFile(Paths), _ => Task.FromResult(false), _ => false);
        Assert.True(source.HasStartingConfiguration); Assert.Equal(["local"], source.Sources);

        File.Delete(Path.Combine(Paths.RootDirectory, "model-sources.json"));
        new UserSettingsFile(Paths).WriteLanes(new CodingLaneOptions { Lanes = [new CodingLane("mine", "OpenAI", "model") { PreferOnDecline = true }] });
        var route = await SetupStatus.ReadAsync(Paths, new UserSettingsFile(Paths), _ => Task.FromResult(false), _ => false);
        Assert.True(route.HasStartingConfiguration); Assert.Equal(1, route.ConfiguredRoutes);
        Assert.Equal(CodingRefusalFallbackState.NotConfigured, route.Fallback.State);
    }

    [Fact]
    public async Task Saved_fallback_and_local_preference_are_independent_of_starting_selection_and_global_handoff()
    {
        var store = new ModelSourcesStore(Paths);
        await store.SaveAsync(new(0, [])
        {
            LocalModels = [new("http://127.0.0.1:11434", "fallback", "saved-digest", LocalModelBehavior.Abliterated)],
        });
        var preferences = new AppPreferences { DefaultLane = "cloud", DefaultModel = "starting", HandOffOnRefusal = true };
        Task<SetupStatus> Read(AppPreferences selection) => SetupStatus.ReadAsync(Paths, new UserSettingsFile(Paths),
            _ => Task.FromResult(false), _ => false, preferences: selection);

        var uncheckedStatus = await Read(preferences);
        Assert.Equal("starting", uncheckedStatus.StartingModel);
        Assert.True(uncheckedStatus.HasSavedFallbackChoice);
        Assert.Equal(CodingRefusalFallbackState.Unchecked, uncheckedStatus.Fallback.State);
        Assert.Null(uncheckedStatus.Fallback.ArtifactDigest);

        await store.SaveAsync(store.Read() with { PreferLocalModelsOnDecline = false });
        var savedRevision = store.Read().Revision;
        Assert.Equal(CodingRefusalFallbackState.NotPreferred, (await Read(preferences)).Fallback.State);

        preferences.HandOffOnRefusal = false;
        var disabled = await Read(preferences);
        Assert.Equal(CodingRefusalFallbackState.Off, disabled.Fallback.State);
        Assert.Equal("starting", disabled.StartingModel);
        Assert.True(disabled.HasSavedFallbackChoice);
        Assert.Equal(savedRevision, store.Read().Revision);
    }
}
