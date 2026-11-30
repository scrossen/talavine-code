using System.Globalization;
using System.Text;

namespace SwarmCore.Agent.Marketing;

/// <summary>Names and relative links only. The host rechecks authority and saved bytes on every request.</summary>
public static class MarketingCreativeDownloads
{
    public static string Url(MarketingCreativeReference reference, string format, Guid? assetId = null, bool inline = false)
    {
        if (reference.CampaignId == Guid.Empty || reference.CreativeId == Guid.Empty || reference.Revision < 1
            || string.IsNullOrEmpty(reference.CreativeFingerprint) || reference.CreativeFingerprint.Length != 64 || !reference.CreativeFingerprint.All(Uri.IsHexDigit)
            || format is not ("asset" or "text" or "html") || (format == "asset") != assetId.HasValue || assetId == Guid.Empty
            || inline && format != "asset") throw new ArgumentException("Choose an exact saved creative export.");
        var tail = format == "asset" ? $"assets/{assetId:D}" : $"export/{format}";
        return $"/api/business/marketing/{reference.CampaignId:D}/revisions/{reference.Revision}/creatives/{reference.CreativeId:D}/{tail}?fingerprint={reference.CreativeFingerprint}"
            + (inline ? "&inline=true" : "");
    }

    public static string FileName(MarketingCreativeDefinition creative, string extension, Guid? assetId = null)
    {
        if (extension is not ("png" or "mp4" or "txt" or "html")) throw new ArgumentException("Unsupported export type.");
        var title = new StringBuilder();
        foreach (var character in creative.Title.Normalize(NormalizationForm.FormD))
        {
            if (title.Length >= 64) break;
            if (character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9') title.Append(char.ToLowerInvariant(character));
            else if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark && title.Length > 0 && title[^1] != '-') title.Append('-');
        }
        var slug = title.ToString().Trim('-'); if (slug.Length == 0) slug = "creative";
        return $"{creative.PlannedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}-{slug}-{(assetId ?? creative.Id).ToString("N")[..8]}.{extension}";
    }
}
