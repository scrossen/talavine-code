using System.Text.Json;

namespace SwarmCore.Services.Media;

/// <summary>Customer-configured C# service source; endpoint and credential reference are frozen host data.</summary>
public static class VerifiedImageUploadScript
{
    public static string Create(string uploadEndpoint, string credentialRef)
    {
        if (!Uri.TryCreate(uploadEndpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != "https"
            || !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Fragment)
            || string.IsNullOrWhiteSpace(credentialRef) || credentialRef.Length > 300)
            throw new ArgumentException("A configured HTTPS upload endpoint and named credential are required.");
        return Template.Replace("__UPLOAD_ENDPOINT__", JsonSerializer.Serialize(endpoint.AbsoluteUri), StringComparison.Ordinal)
            .Replace("__CREDENTIAL_REF__", JsonSerializer.Serialize(credentialRef), StringComparison.Ordinal);
    }

    private const string Template = """
        var endpoint = __UPLOAD_ENDPOINT__;
        var credential = __CREDENTIAL_REF__;
        var path = Input.TryGetValue("path", out var p) ? p?.ToString() : null;
        var fileName = Input.TryGetValue("fileName", out var f) ? f?.ToString() : null;
        var expectedSha = Input.TryGetValue("sha256", out var h) ? h?.ToString() : null;
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(expectedSha))
            throw new Exception("path, fileName and the completed artifact sha256 are required.");
        var bytes = await Files.ReadAllBytesAsync(path);
        if (bytes.Length == 0 || bytes.Length > 12582912) throw new Exception("Invalid image byte count.");
        var localSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(localSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            throw new Exception("The local artifact no longer matches its completed SHA-256.");
        var payload = System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new { fileName, dataBase64 = Convert.ToBase64String(bytes) }));
        Progress.Report(1, 3, "Uploading the exact completed image revision");
        var upload = await Web.SendWithCredential(credential, "header", "POST", endpoint, payload,
            new Dictionary<string, string> { { "Content-Type", "application/json" }, { "Accept", "application/json" }, { "Connection", "close" } }, "X-Agent-Key");
        if (upload.Status != 200 || !upload.Ok || string.IsNullOrWhiteSpace(upload.Body) || upload.Body.Length > 65536)
            return new { success = false, reconciliationRequired = true, automaticUploadReplayAllowed = false,
                stage = "upload", fileName, sha256 = localSha, uploadStatus = upload.Status,
                error = "Upload did not return a complete HTTP200 receipt; inspect existing effects before retrying." };
        using (var document = System.Text.Json.JsonDocument.Parse(upload.Body))
        {
        var receipt = document.RootElement;
        if (!receipt.TryGetProperty("success", out var accepted) || accepted.ValueKind != System.Text.Json.JsonValueKind.True
            || !receipt.TryGetProperty("stored", out var stored) || stored.ValueKind != System.Text.Json.JsonValueKind.True
            || !receipt.TryGetProperty("sha256", out var returnedSha) || returnedSha.ValueKind != System.Text.Json.JsonValueKind.String
            || !string.Equals(returnedSha.GetString(), localSha, StringComparison.OrdinalIgnoreCase)
            || !receipt.TryGetProperty("verification", out var verification) || !verification.TryGetProperty("url", out var verificationUrl)
            || verificationUrl.ValueKind != System.Text.Json.JsonValueKind.String)
            return new { success = false, reconciliationRequired = true, automaticUploadReplayAllowed = false,
                stage = "upload-receipt", fileName, sha256 = localSha, uploadReceipt = receipt.Clone(),
                error = "The stored upload receipt does not match the completed local image." };
        var expectedOrigin = new Uri(endpoint);
        if (!Uri.TryCreate(verificationUrl.GetString(), UriKind.Absolute, out var publicImage)
            || publicImage.Scheme != expectedOrigin.Scheme || publicImage.Authority != expectedOrigin.Authority || !string.IsNullOrEmpty(publicImage.UserInfo))
            return new { success = false, reconciliationRequired = true, automaticUploadReplayAllowed = false,
                stage = "verification-address", fileName, sha256 = localSha, uploadReceipt = receipt.Clone(),
                error = "The verification address is outside the configured upload origin." };
        Progress.Report(2, 3, "Verifying the exact public response bytes");
        var verified = await Web.Send("GET", publicImage.AbsoluteUri, "", new Dictionary<string, string> { { "Accept", "image/*" }, { "Connection", "close" } });
        var rendered = verified.Status == 200 && verified.Ok && verified.ByteCount == bytes.LongLength
            && string.Equals(verified.BodySha256, localSha, StringComparison.OrdinalIgnoreCase)
            && verified.ContentType != null && verified.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
        Progress.Report(3, 3, rendered ? "Public image bytes verified" : "Image delivery requires reconciliation");
        var checkedReceipt = new Dictionary<string, object>();
        foreach (var field in receipt.EnumerateObject()) checkedReceipt[field.Name] = field.Value.Clone();
        checkedReceipt["success"] = rendered;
        checkedReceipt["verificationStatus"] = verified.Status;
        checkedReceipt["verifiedByteCount"] = verified.ByteCount;
        checkedReceipt["verifiedSha256"] = verified.BodySha256;
        checkedReceipt["renderedBytesVerified"] = rendered;
        checkedReceipt["reconciliationRequired"] = !rendered;
        checkedReceipt["automaticUploadReplayAllowed"] = false;
        return checkedReceipt;
        }
        """;
}
