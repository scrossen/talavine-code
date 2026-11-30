namespace SwarmCore.Agent.Continual;

public sealed record ReceiptHistoryQuery(string? Tool = null, int Skip = 0, int Take = 20, long? ThroughSequence = null);
public sealed record ReceiptHistoryRead(int Attempt, string CallId, string Field = "result", int Offset = 0);
public sealed record ReceiptHistoryEntry(int Attempt, string CallId, string Tool, string State, bool WasDispatched,
    bool IsError, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt, int? InputLength, int? ResultLength,
    bool HasHostResolution);
public sealed record ReceiptHistoryPage(ReceiptHistoryEntry[] Calls, int? NextSkip, long ThroughSequence);
public sealed record ReceiptHistoryText(int Attempt, string CallId, string Field, string? Text, int Offset,
    int? TotalLength, int? NextOffset, string? Sha256);

/// <summary>Bounded, lossless inspection of an already-authorized objective's original calls. Never replays them.</summary>
public static class ContinualReceiptHistory
{
    public const int ChunkCharacters = 12000;
    public static ReceiptHistoryPage List(IReadOnlyList<ContinualToolReceipt> receipts, ReceiptHistoryQuery query)
    {
        if (query.Skip < 0 || query.Take is < 1 or > 50 || query.Tool?.Length > 200 || query.ThroughSequence < 0)
            throw new ArgumentException("Choose a nonnegative offset and between 1 and 50 calls.");
        var through = query.ThroughSequence ?? receipts.Select(r => r.Sequence).DefaultIfEmpty(0).Max();
        var matches = receipts.Where(r => r.Sequence <= through && (string.IsNullOrWhiteSpace(query.Tool)
            || r.ToolName.Contains(query.Tool, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(r => r.Attempt).ThenByDescending(r => r.Sequence).Skip(query.Skip).Take(query.Take + 1).ToArray();
        return new(matches.Take(query.Take).Select(r => new ReceiptHistoryEntry(r.Attempt, r.ToolCallId,
            r.ToolName, r.State.ToString(), r.WasDispatched, r.IsError, r.StartedAtUtc, r.CompletedAtUtc,
            r.InputJson?.Length, r.Result?.Length, r.HostResolution is not null)).ToArray(),
            matches.Length > query.Take ? query.Skip + query.Take : null, through);
    }
    public static ReceiptHistoryText Read(IReadOnlyList<ContinualToolReceipt> receipts, ReceiptHistoryRead query)
    {
        if (query.Offset < 0 || query.Attempt < 1 || string.IsNullOrWhiteSpace(query.CallId)
            || query.CallId.Length > 500 || query.Field is not ("input" or "result" or "resolution"))
            throw new ArgumentException("Select an exact listed attempt and call, input, result or resolution, and a nonnegative offset.");
        var receipt = receipts.SingleOrDefault(r => r.Attempt == query.Attempt && r.ToolCallId == query.CallId)
            ?? throw new InvalidOperationException("This goal has no retained call with that identity.");
        var text = query.Field switch {
            "input" => receipt.InputJson,
            "resolution" => receipt.HostResolution is null ? null : System.Text.Json.JsonSerializer.Serialize(receipt.HostResolution),
            _ => receipt.Result
        };
        if (query.Offset > (text?.Length ?? 0)) throw new ArgumentException("The offset is past the saved text.");
        var length = Math.Min(ChunkCharacters, (text?.Length ?? 0) - query.Offset);
        return new(query.Attempt, query.CallId, query.Field, text?.Substring(query.Offset, length), query.Offset,
            text?.Length, query.Offset + length < text?.Length ? query.Offset + length : null,
            text is null ? null : ContinualDeliveryEvidence.OutputDigest(text));
    }
}
