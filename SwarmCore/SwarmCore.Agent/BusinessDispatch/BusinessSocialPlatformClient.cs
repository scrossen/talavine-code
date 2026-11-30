using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace SwarmCore.Agent.BusinessDispatch;

/// <summary>Official provider protocol only. Hosts supply authority, credentials, exact media and durable checkpoints.
/// No request retries, redirects, token logging, endpoint selection from post content or inferred publication.</summary>
public sealed class BusinessSocialPlatformClient(HttpClient client)
{
    private async Task<JsonDocument> RequestAsync(HttpMethod method, string url, string token,
        HttpContent? content, bool tikTok, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode || response.Headers.Location is not null)
            throw new InvalidOperationException("The social provider did not return a successful authenticated response. Reconcile the original operation; do not retry a post.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var memory = new MemoryStream();
        var buffer = new byte[4096]; int count;
        while ((count = await stream.ReadAsync(buffer, ct)) != 0)
        {
            if (memory.Length + count > 65536) throw new InvalidOperationException("Social provider response exceeded the bounded protocol.");
            memory.Write(buffer, 0, count);
        }
        var json = JsonDocument.Parse(memory.ToArray());
        if (tikTok && (!json.RootElement.TryGetProperty("error", out var error)
                || !error.TryGetProperty("code", out var code) || code.GetString() != "ok")
            || !tikTok && json.RootElement.TryGetProperty("error", out _))
        { json.Dispose(); throw new InvalidOperationException("The social provider rejected this request. No provider message or token was retained."); }
        return json;
    }

    private static string Instagram(string version, string id, string suffix = "")
    {
        if (!BusinessSocialPublishingContract.ValidInstagramVersion(version) || !BusinessSocialPublishingContract.ValidInstagramId(id))
            throw new ArgumentException("Configure an official Graph API version and exact numeric Instagram professional account ID.");
        return "https://graph.facebook.com/" + version + "/" + id + suffix;
    }
    public async Task<bool> InstagramIdentityAsync(string version, string accountId, string token, CancellationToken ct)
    {
        using var json = await RequestAsync(HttpMethod.Get, Instagram(version, accountId, "?fields=id,username"), token, null, false, ct);
        return json.RootElement.GetProperty("id").GetString() == accountId
            && !string.IsNullOrWhiteSpace(json.RootElement.GetProperty("username").GetString());
    }
    public async Task<string> InstagramCreateAsync(string version, string accountId, string token,
        string exactMediaUrl, string caption, CancellationToken ct)
    {
        using var json = await RequestAsync(HttpMethod.Post, Instagram(version, accountId, "/media"), token,
            new FormUrlEncodedContent(new Dictionary<string, string>
            { ["media_type"] = "REELS", ["video_url"] = exactMediaUrl, ["caption"] = caption, ["share_to_feed"] = "true" }), false, ct);
        var id = json.RootElement.GetProperty("id").GetString();
        return BusinessSocialPublishingContract.ValidInstagramId(id) ? id! : throw new InvalidOperationException("The Instagram container identity is invalid.");
    }
    public async Task<string> InstagramContainerStatusAsync(string version, string id, string token, CancellationToken ct)
    {
        using var json = await RequestAsync(HttpMethod.Get, Instagram(version, id, "?fields=id,status_code"), token, null, false, ct);
        if (json.RootElement.GetProperty("id").GetString() != id) throw new InvalidOperationException("Instagram returned a different container.");
        return json.RootElement.GetProperty("status_code").GetString() ?? "UNKNOWN";
    }
    public async Task<string> InstagramPublishAsync(string version, string accountId, string containerId, string token, CancellationToken ct)
    {
        if (!BusinessSocialPublishingContract.ValidInstagramId(containerId)) throw new ArgumentException("An exact container is required.");
        using var json = await RequestAsync(HttpMethod.Post, Instagram(version, accountId, "/media_publish"), token,
            new FormUrlEncodedContent(new Dictionary<string, string> { ["creation_id"] = containerId }), false, ct);
        var id = json.RootElement.GetProperty("id").GetString();
        return BusinessSocialPublishingContract.ValidInstagramId(id) ? id! : throw new InvalidOperationException("The Instagram media identity is invalid.");
    }
    public async Task<string?> InstagramPermalinkAsync(string version, string mediaId, string token, CancellationToken ct)
    {
        using var json = await RequestAsync(HttpMethod.Get, Instagram(version, mediaId, "?fields=id,permalink"), token, null, false, ct);
        if (json.RootElement.GetProperty("id").GetString() != mediaId) throw new InvalidOperationException("Instagram returned different media.");
        var link = json.RootElement.GetProperty("permalink").GetString();
        return Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.UserInfo.Length == 0
            && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.Host is "www.instagram.com" or "instagram.com" ? uri.AbsoluteUri : null;
    }
    public async Task<BusinessTikTokCreator> TikTokCreatorAsync(string token, CancellationToken ct)
    {
        using var json = await RequestAsync(HttpMethod.Post, "https://open.tiktokapis.com/v2/post/publish/creator_info/query/", token, JsonContent.Create(new { }), true, ct);
        var data = json.RootElement.GetProperty("data");
        return new(data.GetProperty("creator_username").GetString()!, data.GetProperty("creator_nickname").GetString()!,
            data.GetProperty("privacy_level_options").EnumerateArray().Select(x => x.GetString()!).ToArray(),
            data.GetProperty("comment_disabled").GetBoolean(), data.GetProperty("duet_disabled").GetBoolean(),
            data.GetProperty("stitch_disabled").GetBoolean(), data.GetProperty("max_video_post_duration_sec").GetInt32());
    }
    public async Task<string> TikTokInitializeAsync(string token, string exactMediaUrl, string caption, BusinessTikTokPostOptions options, CancellationToken ct)
    {
        using var json = await RequestAsync(HttpMethod.Post, "https://open.tiktokapis.com/v2/post/publish/video/init/", token,
            JsonContent.Create(new { post_info = new { title = caption, privacy_level = options.Privacy,
                disable_comment = !options.AllowComments, disable_duet = !options.AllowDuet, disable_stitch = !options.AllowStitch,
                brand_organic_toggle = options.OwnBrand, brand_content_toggle = options.BrandedContent, is_aigc = options.AiGenerated },
                source_info = new { source = "PULL_FROM_URL", video_url = exactMediaUrl } }), true, ct);
        var id = json.RootElement.GetProperty("data").GetProperty("publish_id").GetString()!;
        _ = BusinessSocialPublishingContract.ReceiptId(new("TikTok", id));
        return id;
    }
    public async Task<(string Status, string[] PublicIds)> TikTokStatusAsync(string token, string publishId, CancellationToken ct)
    {
        _ = BusinessSocialPublishingContract.ReceiptId(new("TikTok", publishId));
        using var json = await RequestAsync(HttpMethod.Post, "https://open.tiktokapis.com/v2/post/publish/status/fetch/", token,
            JsonContent.Create(new { publish_id = publishId }), true, ct);
        var data = json.RootElement.GetProperty("data");
        var ids = data.TryGetProperty("publicaly_available_post_id", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : x.GetRawText())
                .Where(BusinessSocialPublishingContract.ValidInstagramId).ToArray() : [];
        return (data.GetProperty("status").GetString() ?? "UNKNOWN", ids);
    }
    public async Task<string?> TikTokPermalinkAsync(string token, string videoId, CancellationToken ct)
    {
        if (!BusinessSocialPublishingContract.ValidInstagramId(videoId)) throw new ArgumentException("An exact published video ID is required.");
        // video.list is optional. A missing Display API grant must not erase an
        // independently verified PUBLISH_COMPLETE receipt or invent a share URL.
        using var json = await RequestAsync(HttpMethod.Post, "https://open.tiktokapis.com/v2/video/query/?fields=id,share_url", token,
            JsonContent.Create(new { filters = new { video_ids = new[] { videoId } } }), true, ct);
        var videos = json.RootElement.GetProperty("data").GetProperty("videos").EnumerateArray().ToArray();
        if (videos.Length != 1 || videos[0].GetProperty("id").GetString() != videoId) return null;
        var link = videos[0].GetProperty("share_url").GetString();
        return Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.UserInfo.Length == 0
            && uri.Host is "www.tiktok.com" or "tiktok.com" && uri.AbsolutePath.EndsWith("/video/" + videoId, StringComparison.Ordinal)
            ? uri.GetLeftPart(UriPartial.Path) : null;
    }
}
