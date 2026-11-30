using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SwarmCore.Agent.BusinessDispatch;

/// <summary>References finished campaign bytes. URLs and credentials are host-owned, never action content.</summary>
public sealed record BusinessSocialPublishRequest(Guid CampaignId, int CampaignRevision, Guid CreativeId,
    Guid AssetId, string AssetSha256, string Caption, BusinessTikTokPostOptions? TikTok = null,
    string? CreatorConsent = null);

public sealed record BusinessTikTokPostOptions(string Privacy, bool AllowComments = false,
    bool AllowDuet = false, bool AllowStitch = false, bool OwnBrand = false, bool BrandedContent = false,
    bool AiGenerated = true);

public sealed record BusinessTikTokCreator(string Username, string Nickname, string[] PrivacyOptions,
    bool CommentsDisabled, bool DuetDisabled, bool StitchDisabled, int MaximumVideoSeconds);

/// <summary>Non-secret durable provider evidence. Operation identity stays stable while status is refined.</summary>
public sealed record BusinessSocialOperation(string Platform, string OperationId, string? MediaId = null,
    string? Permalink = null, string Phase = "Initialized");

public static class BusinessSocialPublishingContract
{
    public const string InstagramAdapter = "instagram-reels-v1";
    public const string TikTokAdapter = "tiktok-direct-v1";
    private static readonly JsonSerializerOptions Json = new()
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public static bool IsNative(string adapter) => adapter is InstagramAdapter or TikTokAdapter;
    public static BusinessSocialPublishRequest Parse(string body)
    {
        if (string.IsNullOrWhiteSpace(body) || body.Length > 10000)
            throw new ArgumentException("Choose a saved finished video and its exact caption.");
        using var document = JsonDocument.Parse(body);
        DistinctProperties(document.RootElement);
        var request = JsonSerializer.Deserialize<BusinessSocialPublishRequest>(body, Json)
            ?? throw new ArgumentException("A saved social video is required.");
        if (request.CampaignId == Guid.Empty || request.CampaignRevision < 1 || request.CreativeId == Guid.Empty
            || request.AssetId == Guid.Empty || !Regex.IsMatch(request.AssetSha256 ?? "", "^[0-9A-F]{64}$")
            || string.IsNullOrWhiteSpace(request.Caption) || request.Caption.Length > 2200
            || request.Caption.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'))
            || request.CreatorConsent?.Length > 6000)
            throw new ArgumentException("Use an exact current saved video, fingerprint and caption of at most 2,200 characters.");
        return request;
    }

    private static void DistinctProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var properties = value.EnumerateObject().ToArray();
            if (properties.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
                throw new ArgumentException("Social post metadata must have distinct exact property names.");
            foreach (var item in properties) DistinctProperties(item.Value);
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) DistinctProperties(item);
    }

    public static void ValidateTikTok(BusinessTikTokPostOptions options, BusinessTikTokCreator creator,
        double durationSeconds, bool audited)
    {
        if (string.IsNullOrWhiteSpace(creator.Username) || string.IsNullOrWhiteSpace(creator.Nickname)
            || creator.PrivacyOptions is not { Length: > 0 } || creator.MaximumVideoSeconds <= 0
            || !double.IsFinite(durationSeconds) || durationSeconds <= 0 || durationSeconds > creator.MaximumVideoSeconds)
            throw new InvalidOperationException("Refresh the creator account and choose a video within its current duration limit.");
        if (string.IsNullOrWhiteSpace(options.Privacy) || !creator.PrivacyOptions.Contains(options.Privacy, StringComparer.Ordinal))
            throw new InvalidOperationException("Manually choose one of this creator's current privacy options.");
        if (!audited && (options.Privacy != "SELF_ONLY" || !creator.PrivacyOptions.Contains("FOLLOWER_OF_CREATOR")))
            throw new InvalidOperationException("An unaudited TikTok app can post only SELF_ONLY videos to a private creator account.");
        if (options.AllowComments && creator.CommentsDisabled || options.AllowDuet && creator.DuetDisabled
            || options.AllowStitch && creator.StitchDisabled)
            throw new InvalidOperationException("The selected interaction is disabled in the current creator account.");
        if (options.BrandedContent && options.Privacy == "SELF_ONLY")
            throw new InvalidOperationException("Branded content cannot use private visibility.");
    }

    public static string ReceiptId(BusinessSocialOperation operation)
    {
        if (operation.Platform is not ("Instagram" or "TikTok") || string.IsNullOrWhiteSpace(operation.OperationId)
            || operation.OperationId.Length > 128 || operation.OperationId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '~' or '.')))
            throw new InvalidOperationException("The provider operation identity is invalid.");
        return "social:" + operation.Platform.ToLowerInvariant() + ":" + operation.OperationId;
    }

    public static bool ValidInstagramId(string? value) => value is { Length: > 0 and <= 50 } && value.All(char.IsAsciiDigit);
    public static bool ValidInstagramVersion(string value) => Regex.IsMatch(value, "^v[0-9]{1,3}\\.0$");
}
