namespace SwarmCore.Agent.Continual;

public sealed record SavedWorkTextPage(string Text, int Offset, int TotalLength, int? NextOffset, string Sha256);

/// <summary>Lossless paging of retained work. A cursor cannot silently cross a changed candidate.</summary>
public static class SavedWorkText
{
    public static SavedWorkTextPage Read(string? value, int offset, string? expectedSha256 = null)
    {
        value ??= "";
        var digest = ContinualDeliveryEvidence.OutputDigest(value);
        if (offset < 0 || offset > value.Length) throw new ArgumentOutOfRangeException(nameof(offset));
        if (offset > 0 && expectedSha256 is null)
            throw new ArgumentException("Continue with the content hash from the previous page.");
        if (expectedSha256 is not null && !string.Equals(expectedSha256, digest, StringComparison.Ordinal))
            throw new InvalidOperationException("Saved text changed. Restart at offset zero.");
        var end = Math.Min((long)value.Length, (long)offset + ContinualReceiptHistory.ChunkCharacters);
        if (end < value.Length && end > offset && char.IsHighSurrogate(value[(int)end - 1])
            && char.IsLowSurrogate(value[(int)end])) end--;
        return new(value.Substring(offset, (int)end - offset), offset, value.Length,
            end < value.Length ? (int)end : null, digest);
    }
}
