using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SwarmCore.Coding.Crystals;
using SwarmCore.Missions;

namespace SwarmCode.Hosting.Crystals;

/// <summary>
/// Live <see cref="IMarkdownCrystalPolicyProvider"/> backed by <see cref="AppPreferencesStore"/>
/// and host <see cref="SandboxOptions"/>. Reads <see cref="AppPreferences.AutoCompileMarkdownCrystalsOnFirstUse"/>
/// live on every access so toggling the preference takes effect immediately without restarting.
/// </summary>
public sealed class AppPreferencesMarkdownCrystalPolicyProvider(
    AppPreferencesStore preferences,
    IOptions<SandboxOptions>? sandboxOptions = null,
    SwarmCodeDataPaths? dataPaths = null) : IMarkdownCrystalPolicyProvider
{
    private readonly AppPreferencesStore _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));

    public bool AutoCompileOnFirstUse => _preferences.Current.AutoCompileMarkdownCrystalsOnFirstUse;

    public IReadOnlyList<string> ProtectedPaths => dataPaths is not null
        ? SwarmCodeMarkdownCrystalsRegistration.BuildProtectedPaths(dataPaths, sandboxOptions?.Value.ProtectedPaths)
        : (sandboxOptions?.Value.ProtectedPaths?.ToArray() ?? []);
}

/// <summary>DI registration helpers for SwarmCode's built-in Markdown Crystalizer.</summary>
public static class SwarmCodeMarkdownCrystalsRegistration
{
    /// <summary>
    /// Builds the complete host-protected paths list directly from <see cref="SwarmCodeDataPaths"/>
    /// (mirroring <c>SwarmCodeHostComposer</c>) merged with any workspace <see cref="SandboxOptions.ProtectedPaths"/>.
    /// Guarantees host secrets, preferences, and approval stores are protected even when no foreground workspace is open.
    /// </summary>
    public static IReadOnlyList<string> BuildProtectedPaths(
        SwarmCodeDataPaths paths,
        IEnumerable<string>? additionalProtectedPaths = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var comparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var set = new HashSet<string>(comparer);
        var list = new List<string>();

        void Add(string? p)
        {
            if (!string.IsNullOrWhiteSpace(p) && set.Add(p))
                list.Add(p);
        }

        Add(Path.Combine(paths.RootDirectory, "owned-claims.json"));
        Add(paths.UserConfigPath);
        Add(paths.SettingsPath);
        Add(paths.SecretsDbPath);
        Add(paths.McpServersPath);
        Add(paths.PreferencesPath);
        Add(Path.Combine(paths.RootDirectory, "goals"));
        Add(paths.MemoryDirectory);
        Add(Path.Combine(paths.RootDirectory, "actions"));
        Add(Path.Combine(paths.RootDirectory, "crystals"));
        Add(Path.Combine(paths.RootDirectory, "crystal-revisions"));
        Add(Path.Combine(paths.RootDirectory, "app-procedures"));
        Add(Path.Combine(paths.RootDirectory, "action-placements.json"));
        Add(Path.Combine(paths.RootDirectory, "crystal-placements.json"));
        Add(Path.Combine(paths.RootDirectory, "action-approvals.json"));
        Add(Path.Combine(paths.RootDirectory, "workflow-crystal-approvals.json"));
        Add(Path.Combine(paths.RootDirectory, "crystal-approvals.json"));
        Add(paths.SessionsDirectory);

        if (additionalProtectedPaths is not null)
        {
            foreach (var extra in additionalProtectedPaths)
                Add(extra);
        }

        return list;
    }

    public static IServiceCollection AddSwarmCodeMarkdownCrystals(
        this IServiceCollection services,
        SwarmCodeDataPaths paths)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(paths);

        services.TryAddSingleton<IMarkdownCrystalStore>(sp => new FileMarkdownCrystalStore(
            paths,
            () => BuildProtectedPaths(paths, sp.GetService<IOptions<SandboxOptions>>()?.Value.ProtectedPaths)));

        services.TryAddSingleton<IMarkdownCrystalPolicyProvider>(sp => new AppPreferencesMarkdownCrystalPolicyProvider(
            sp.GetRequiredService<AppPreferencesStore>(),
            sp.GetService<IOptions<SandboxOptions>>(),
            paths));

        services.TryAddSingleton<MarkdownCrystalRunner>(sp => new MarkdownCrystalRunner(
            sp.GetRequiredService<IMarkdownCrystalStore>(),
            sp.GetRequiredService<IMarkdownCrystalPolicyProvider>(),
            permissionPolicyResolver: async (workRoot, ct) =>
            {
                var prefs = sp.GetRequiredService<AppPreferencesStore>();
                return await SwarmCodePermissions.PolicyAsync(
                    prefs.Current.Mode,
                    sp,
                    repositoryRoot: workRoot,
                    ct: ct).ConfigureAwait(false);
            },
            ambientPermissionPolicyProvider: MarkdownCrystalServiceCollectionExtensions.CreateAmbientPermissionPolicyProvider(sp),
            isPlanModeProvider: MarkdownCrystalServiceCollectionExtensions.CreatePlanModeProvider(sp)));

        services.AddSwarmCoreMarkdownCrystals();
        return services;
    }
}
