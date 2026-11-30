using SwarmCore.LlmRouting.ProviderPacks;
namespace SwarmCore.Coding.Routing;

/// <summary>Presentation metadata only; never changes execution, model eligibility or privacy policy.</summary>
public static class CodingModelLocations
{
    public static CodingModelLocation ReviewedEndpoint(string provider, string? endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.IsLoopback
            || !ProviderPackCatalog.TryGet(provider, out var pack)
            || string.IsNullOrWhiteSpace(pack!.OpenRouter?.BaseUrl ?? pack.DirectApi?.BaseUrl)) return CodingModelLocation.Unknown;
        return ProviderPackCatalog.IsOfficialEndpoint(provider, endpoint) ? CodingModelLocation.Cloud : CodingModelLocation.Unknown;
    }
}
