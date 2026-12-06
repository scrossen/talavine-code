using System.Collections.Concurrent;
using SwarmCore.Abstractions.Context;

namespace SwarmCore.Coding.Context;

/// <summary>Per-lane source count summary for UI telemetry pills.</summary>
public sealed record CodingContextLaneSummary(string Kind, string Label, int Count);

/// <summary>One grounded source chip surfaced by the Context Engine for the current turn.</summary>
public sealed record CodingContextSourceChip(
    string Kind,
    string LaneLabel,
    string Title,
    string? RelativePath,
    string? Excerpt,
    int Characters,
    string? SourceVersion)
{
    public bool CanOpenFile => !string.IsNullOrWhiteSpace(RelativePath)
        && Kind is "markdown" or "workspace-file" or "code-symbol" or "git-history" or "working-set";
}

/// <summary>Live per-turn telemetry snapshot captured by <see cref="CodingContextEngineInjector"/>.</summary>
public sealed record CodingContextTurnTelemetry(
    string ConversationId,
    DateTimeOffset CapturedUtc,
    string Status,
    string ReasonCode,
    double ElapsedMs,
    int EstimatedTokens,
    int WireCharacters,
    int MaxWireTokens,
    int SourceCount,
    IReadOnlyList<CodingContextLaneSummary> Lanes,
    IReadOnlyList<CodingContextSourceChip> Sources)
{
    public static string FormatLaneLabel(string kind) => kind switch
    {
        "markdown" => "Docs",
        "skill" => "Skills",
        "chat" => "Past chats",
        "workspace-file" => "Files",
        "code-symbol" => "Symbols",
        "git-history" => "Git",
        "working-set" => "Working set",
        _ => kind
    };

    public static string FormatReasonLabel(string reasonCode) => reasonCode switch
    {
        "conversational-ack" => "conversational reply",
        "general-knowledge" => "general knowledge",
        "empty-or-too-short" => "short prompt",
        "no-substantive-tokens" => "no search terms",
        "disabled" => "turned off",
        "no-workspace" => "no repository open",
        "audit-blocked" => "withheld by grounding check",
        _ => reasonCode
    };

    public static CodingContextTurnTelemetry FromPack(
        string conversationId,
        ContextPack pack,
        string reasonCode,
        double elapsedMs,
        int maxWireTokens)
    {
        if (pack.HasBlockingAuditFailure)
        {
            return new CodingContextTurnTelemetry(
                conversationId,
                DateTimeOffset.UtcNow,
                Status: "audit-blocked",
                ReasonCode: "audit-blocked",
                ElapsedMs: Math.Round(elapsedMs, 1),
                EstimatedTokens: 0,
                WireCharacters: 0,
                MaxWireTokens: maxWireTokens,
                SourceCount: 0,
                Lanes: [],
                Sources: []);
        }

        if (pack.Items.Count == 0 || pack.Sources.Count == 0)
        {
            return new CodingContextTurnTelemetry(
                conversationId,
                DateTimeOffset.UtcNow,
                Status: "empty",
                ReasonCode: reasonCode,
                ElapsedMs: Math.Round(elapsedMs, 1),
                EstimatedTokens: 0,
                WireCharacters: 0,
                MaxWireTokens: maxWireTokens,
                SourceCount: 0,
                Lanes: [],
                Sources: []);
        }

        var chips = new List<CodingContextSourceChip>(pack.Sources.Count);
        foreach (var src in pack.Sources)
        {
            var relPath = src.Kind switch
            {
                "markdown" or "workspace-file" or "code-symbol" => src.RecordId,
                "working-set" or "git-history" => !string.IsNullOrWhiteSpace(src.Uri) && !string.IsNullOrWhiteSpace(src.RecordId)
                    ? src.RecordId
                    : null,
                _ => null
            };

            chips.Add(new CodingContextSourceChip(
                src.Kind,
                FormatLaneLabel(src.Kind),
                src.Title,
                relPath,
                src.Excerpt,
                src.Excerpt?.Length ?? 0,
                src.SourceVersion));
        }

        var lanes = chips
            .GroupBy(static c => c.Kind, StringComparer.OrdinalIgnoreCase)
            .Select(static g => new CodingContextLaneSummary(g.Key, FormatLaneLabel(g.Key), g.Count()))
            .OrderByDescending(static l => l.Count)
            .ThenBy(static l => l.Label, StringComparer.Ordinal)
            .ToArray();

        return new CodingContextTurnTelemetry(
            conversationId,
            DateTimeOffset.UtcNow,
            Status: "injected",
            ReasonCode: reasonCode,
            ElapsedMs: Math.Round(elapsedMs, 1),
            EstimatedTokens: pack.EstimatedTokens,
            WireCharacters: pack.WireCharacters,
            MaxWireTokens: maxWireTokens,
            SourceCount: chips.Count,
            Lanes: lanes,
            Sources: chips);
    }

    public static CodingContextTurnTelemetry Skipped(
        string conversationId,
        string status,
        string reasonCode,
        int maxWireTokens,
        double elapsedMs = 0) => new(
        conversationId,
        DateTimeOffset.UtcNow,
        status,
        reasonCode,
        Math.Round(elapsedMs, 1),
        EstimatedTokens: 0,
        WireCharacters: 0,
        MaxWireTokens: maxWireTokens,
        SourceCount: 0,
        Lanes: [],
        Sources: []);
}

/// <summary>
/// Thread-safe, bounded store holding each conversation's latest <see cref="CodingContextTurnTelemetry"/>
/// so UI components render live Context Engine source pills without polling.
/// </summary>
public sealed class CodingContextTelemetryStore
{
    private const int MaxConversations = 64;

    private readonly ConcurrentDictionary<string, CodingContextTurnTelemetry> _latest = new(StringComparer.Ordinal);

    /// <summary>Raised with the updated conversation id whenever telemetry is recorded.</summary>
    public event Action<string>? Changed;

    public void Record(CodingContextTurnTelemetry telemetry)
    {
        if (string.IsNullOrWhiteSpace(telemetry.ConversationId))
            return;

        _latest[telemetry.ConversationId] = telemetry;
        if (_latest.Count > MaxConversations)
        {
            foreach (var oldest in _latest
                         .OrderBy(static kv => kv.Value.CapturedUtc)
                         .Take(_latest.Count - (MaxConversations * 3 / 4)))
            {
                _latest.TryRemove(oldest.Key, out _);
            }
        }

        try { Changed?.Invoke(telemetry.ConversationId); }
        catch (Exception) { }
    }

    public CodingContextTurnTelemetry? TryGet(string? conversationId)
        => string.IsNullOrWhiteSpace(conversationId)
            ? null
            : _latest.TryGetValue(conversationId, out var value) ? value : null;

    public void Clear(string conversationId)
    {
        if (!string.IsNullOrWhiteSpace(conversationId) && _latest.TryRemove(conversationId, out _))
        {
            try { Changed?.Invoke(conversationId); }
            catch (Exception) { }
        }
    }
}
