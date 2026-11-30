namespace SwarmCore.Agent.Marketing;

/// <summary>Server-owned tenant UI metadata is separate from the credential-bearing MCP endpoint and source hash.</summary>
public static class MarketingWorkspaceNavigation
{
    public static string? Origin(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath != "/"
            || !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback)) return null;
        return uri.GetLeftPart(UriPartial.Authority);
    }

    public static string? Url(string? workspaceOrigin, string? mcpEndpoint, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith('/') || path.StartsWith("//")
            || path.Contains('\\') || path.Any(char.IsControl)) return null;
        string? origin;
        if (workspaceOrigin is not null) origin = Origin(workspaceOrigin);
        else origin = Uri.TryCreate(mcpEndpoint, UriKind.Absolute, out var endpoint)
            ? Origin(endpoint.GetLeftPart(UriPartial.Authority)) : null;
        return origin is null ? null : new Uri(new Uri(origin), path).AbsoluteUri;
    }
}
