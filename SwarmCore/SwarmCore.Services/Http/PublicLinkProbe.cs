using System.Net;

namespace SwarmCore.Services.Http;

/// <summary>Anonymous reachability check. Validates each hop and never requests a response body.</summary>
public sealed class PublicLinkProbe : IDisposable
{
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _slots = new(6);

    public PublicLinkProbe() : this(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        ConnectCallback = PublicAddressGuard.ConnectPublicAsync
    }) { }

    internal PublicLinkProbe(HttpMessageHandler handler) => _http = new HttpClient(handler);

    public async Task<bool> IsReachableAsync(Uri uri, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await _slots.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                for (var hop = 0; hop <= 3; hop++)
                {
                    if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0
                        || await PublicAddressGuard.IsBlockedHostAsync(uri, timeout.Token).ConfigureAwait(false))
                        return false;
                    using var request = new HttpRequestMessage(HttpMethod.Head, uri);
                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode) return true;
                    if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                        HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                        || response.Headers.Location is not { } location || !Uri.TryCreate(uri, location, out var next))
                        return false;
                    uri = next;
                }
                return false;
            }
            finally { _slots.Release(); }
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }

    public void Dispose()
    {
        _http.Dispose();
        _slots.Dispose();
    }
}
