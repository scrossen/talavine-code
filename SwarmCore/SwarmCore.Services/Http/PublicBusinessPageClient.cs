using System.Net;
using SwarmCore.Agent.Marketing;

namespace SwarmCore.Services.Http;

/// <summary>Credential-free, bounded public business-page transport. DNS is checked at connection time.</summary>
public sealed partial class PublicBusinessPageClient : IDisposable
{
    private readonly HttpClient _http;
    public PublicBusinessPageClient()
    {
        _http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectCallback = PublicAddressGuard.ConnectPublicAsync,
        }) { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Talavine-BusinessResearch/1.0");
    }
    internal PublicBusinessPageClient(HttpMessageHandler handler) => _http = new HttpClient(handler);

    public async Task<(string Url, string Html)> GetHtmlAsync(string url, CancellationToken ct, bool httpsOnly = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        ct = timeout.Token;
        if (!LeadResearchUrlPolicy.TryGetBusinessUri(url, out var uri)) throw new HttpRequestException("Unsupported business URL.");
        if (httpsOnly && uri!.Scheme != "https") throw new HttpRequestException("Use an HTTPS business page.");
        var domain = LeadResearchUrlPolicy.Domain(uri!);
        for (var redirect = 0; redirect <= 3; redirect++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                var target = response.Headers.Location;
                if (target is null || !Uri.TryCreate(uri, target, out var next)
                    || !LeadResearchUrlPolicy.TryGetBusinessUri(next.AbsoluteUri, out next)
                    || httpsOnly && next!.Scheme != "https"
                    || LeadResearchUrlPolicy.Domain(next!) != domain)
                    throw new HttpRequestException("Cross-business or unsupported redirect.");
                uri = next; continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentType?.MediaType is not ("text/html" or "application/xhtml+xml" or "text/plain"))
                throw new HttpRequestException("Not a text business page.");
            await response.Content.LoadIntoBufferAsync(1_048_576, ct).ConfigureAwait(false);
            return (uri!.AbsoluteUri, await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        throw new HttpRequestException("Too many redirects.");
    }

    internal static bool IsBlocked(IPAddress address) => PublicAddressGuard.IsNonPublic(address);
    public void Dispose() => _http.Dispose();
}
