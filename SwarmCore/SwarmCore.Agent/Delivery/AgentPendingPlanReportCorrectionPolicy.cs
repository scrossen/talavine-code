using System.Text;
using System.Text.Json;
using SwarmCore.Agent.Continual;

namespace SwarmCore.Agent.Delivery;

public sealed record AgentPendingPlanReportCorrection(string OriginalPlanSha256, string OriginalBodySha256,
    string CorrectedPlanJson, string CorrectedPlanSha256, string CorrectedBodySha256);

/// <summary>
/// A pure report-body overlay for an exactly rejected pending plan. Hosts still own current scope,
/// undispatched delivery proof, archival and checked persistence; this policy grants none of them.
/// </summary>
public static class AgentPendingPlanReportCorrectionPolicy
{
    public const int MaximumPlanUtf8Bytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static bool TryCreate(string originalPlanJson, string expectedPlanSha256, Guid goalId,
        string latestAuditJson, string replacementBody, out AgentPendingPlanReportCorrection correction)
    {
        correction = null!;
        if (goalId == Guid.Empty || !IsHash(expectedPlanSha256)
            || !TryReadObject(originalPlanJson, captureBody: true, out var original)
            || !SameHash(expectedPlanSha256, AgentPendingPlanResumeExpectation.HashText(originalPlanJson))
            || !TryReadObject(latestAuditJson, captureBody: false, out _)
            || !AgentPendingPlanAuditProof.IsRejectedPlan(goalId, originalPlanJson, [latestAuditJson])) return false;
        return TryOverlay(originalPlanJson, original, replacementBody, out correction);
    }

    /// <summary>Revalidates only the exact body overlay and its hashes; it never substitutes for host authority or audit proof.</summary>
    public static bool Validate(string originalPlanJson, AgentPendingPlanReportCorrection correction)
    {
        if (correction is null || !IsHash(correction.OriginalPlanSha256) || !IsHash(correction.OriginalBodySha256)
            || !IsHash(correction.CorrectedPlanSha256) || !IsHash(correction.CorrectedBodySha256)
            || !TryReadObject(originalPlanJson, captureBody: true, out var original)
            || !TryReadObject(correction.CorrectedPlanJson, captureBody: true, out var corrected)
            || !TryOverlay(originalPlanJson, original, corrected.Body!, out var expected)) return false;
        return SameHash(correction.OriginalPlanSha256, expected.OriginalPlanSha256)
            && SameHash(correction.OriginalBodySha256, expected.OriginalBodySha256)
            && SameHash(correction.CorrectedPlanSha256, expected.CorrectedPlanSha256)
            && SameHash(correction.CorrectedBodySha256, expected.CorrectedBodySha256)
            && string.Equals(correction.CorrectedPlanJson, expected.CorrectedPlanJson, StringComparison.Ordinal);
    }

    private static bool TryOverlay(string originalPlanJson, ParsedObject original, string replacementBody,
        out AgentPendingPlanReportCorrection correction)
    {
        correction = null!;
        if (string.IsNullOrWhiteSpace(replacementBody)
            || replacementBody.Length > ContinualDeliveryAuditProtocol.MaximumAuditedOutputCharacters
            || string.Equals(original.Body, replacementBody, StringComparison.Ordinal)
            || replacementBody.Any(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t')) return false;
        try
        {
            _ = Utf8.GetByteCount(replacementBody); // Reject invalid UTF-16 rather than silently replacing a scalar.
            var bodyToken = JsonSerializer.SerializeToUtf8Bytes(replacementBody);
            var length = original.Bytes.Length - original.BodyLength + bodyToken.Length;
            if (length > MaximumPlanUtf8Bytes) return false;
            var bytes = new byte[length];
            original.Bytes.AsSpan(0, original.BodyStart).CopyTo(bytes);
            bodyToken.CopyTo(bytes.AsSpan(original.BodyStart));
            original.Bytes.AsSpan(original.BodyStart + original.BodyLength)
                .CopyTo(bytes.AsSpan(original.BodyStart + bodyToken.Length));
            var plan = Utf8.GetString(bytes);
            correction = new(AgentPendingPlanResumeExpectation.HashText(originalPlanJson),
                AgentPendingPlanResumeExpectation.HashText(original.Body!), plan,
                AgentPendingPlanResumeExpectation.HashText(plan), AgentPendingPlanResumeExpectation.HashText(replacementBody));
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    private sealed record ParsedObject(byte[] Bytes, int BodyStart, int BodyLength, string? Body);

    private static bool TryReadObject(string json, bool captureBody, out ParsedObject parsed)
    {
        parsed = null!;
        if (json is null || json.Length > MaximumPlanUtf8Bytes) return false;
        try
        {
            if (Utf8.GetByteCount(json) > MaximumPlanUtf8Bytes) return false;
            var bytes = Utf8.GetBytes(json);
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 64 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            // Pending-plan hosts can deserialize case-insensitively. Case/escape aliases
            // must not make their effective root body or actions differ from this proof.
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var bodyStart = 0; var bodyLength = 0; string? body = null; var ended = false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 0) ended = true;
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;
                var name = reader.GetString()!;
                if (!names.Add(name)) return false; // Includes escaped aliases of the same root key.
                if (!captureBody || name != "body") continue;
                if (!reader.Read() || reader.TokenType != JsonTokenType.String) return false;
                bodyStart = checked((int)reader.TokenStartIndex);
                bodyLength = checked((int)reader.BytesConsumed - bodyStart);
                body = reader.GetString();
            }
            if (!ended || captureBody && body is null) return false;
            parsed = new(bytes, bodyStart, bodyLength, body);
            return true;
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
        { return false; }
    }

    private static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    private static bool SameHash(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
