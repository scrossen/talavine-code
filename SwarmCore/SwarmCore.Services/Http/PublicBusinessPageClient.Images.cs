using SwarmCore.Agent.Marketing;

namespace SwarmCore.Services.Http;

public sealed partial class PublicBusinessPageClient
{
    /// <summary>Fetch only an image URL observed by the host on the business page. No credentials; redirects stay on its initial origin.</summary>
    public async Task<byte[]> GetImageAsync(Uri observedImage, CancellationToken ct)
    {
        if (observedImage.Scheme != "https" || observedImage.UserInfo.Length != 0 || observedImage.Fragment.Length != 0
            || !LeadResearchUrlPolicy.TryGetBusinessUri(observedImage.AbsoluteUri, out _))
            throw new HttpRequestException("Unsupported public image URL.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(20));
        ct = timeout.Token; var origin = observedImage.GetLeftPart(UriPartial.Authority); var current = observedImage;
        for (var hop = 0; hop <= 3; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (response.Headers.Location is not { } location || !Uri.TryCreate(current, location, out var next)
                    || next.Scheme != "https" || next.UserInfo.Length != 0 || next.Fragment.Length != 0
                    || next.GetLeftPart(UriPartial.Authority) != origin)
                    throw new HttpRequestException("The image redirected outside its observed origin.");
                current = next; continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentType?.MediaType is not ("image/png" or "image/jpeg" or "image/webp")
                || response.Content.Headers.ContentLength > MarketingVisualPolicy.MaximumEncodedBytes)
                throw new HttpRequestException("Use a bounded static PNG, JPEG or WebP image.");
            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var output = new MemoryStream(); var buffer = new byte[32 * 1024];
            int count;
            while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
            {
                if (output.Length + count > MarketingVisualPolicy.MaximumEncodedBytes) throw new HttpRequestException("The image is too large.");
                output.Write(buffer, 0, count);
            }
            return output.ToArray();
        }
        throw new HttpRequestException("Too many image redirects.");
    }
}
