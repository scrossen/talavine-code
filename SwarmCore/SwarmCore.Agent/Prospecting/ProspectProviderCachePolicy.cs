namespace SwarmCore.Agent.Prospecting;

/// <summary>Host-generated provider result semantics, independent of source identity and durable operation replay.</summary>
public static class ProspectProviderCachePolicy
{
    public static string Material(string legacyMaterial, ProspectProviderMetadata provider)
    {
        var version = provider.CacheSemanticVersion;
        if (string.IsNullOrEmpty(version)) return legacyMaterial;
        if (version.Length > 80 || version.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new InvalidOperationException("A provider cache semantic version must be a bounded host-owned identity.");
        return legacyMaterial + "\ncache-semantics=" + version;
    }
}
