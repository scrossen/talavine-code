using System.Collections.Concurrent;
using SwarmCore.Abstractions.Context;

namespace SwarmCore.Coding.Context;

/// <summary>
/// Configuration for the shared <see cref="SwarmCore.Knowledge.ContextPackEngine"/> inside the
/// coding harness (<c>Coding:ContextEngine</c>). Can be toggled cleanly off for A/B benchmarks
/// or low-context workflows without disturbing other injectors.
/// </summary>
public sealed class CodingContextEngineOptions
{
    public const string SectionName = "Coding:ContextEngine";

    /// <summary>Master installation/config switch. When false, the coding context engine does no work and injects nothing.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Item token budget passed to <see cref="ContextPolicy.MaxTokens"/>.</summary>
    public int MaxTokens { get; set; } = 1_600;

    /// <summary>Measured wire-token ceiling enforced by <see cref="SwarmCore.Knowledge.KnowledgeContextBudget"/>.</summary>
    public int MaxWireTokens { get; set; } = 2_000;

    /// <summary>Maximum unique sources cited in one context pack.</summary>
    public int MaxSources { get; set; } = 10;

    /// <summary>Per-lane cooperative retrieval timeout in milliseconds.</summary>
    public int LaneTimeoutMs { get; set; } = 4_000;

    /// <summary>Search live-refreshed repository markdown files (<c>MEMORY.md</c>, <c>memory/*.md</c>, <c>docs/*.md</c>, etc.).</summary>
    public bool IncludeMarkdown { get; set; } = true;

    /// <summary>Search discovered <c>SKILL.md</c> skills (user + repository roots).</summary>
    public bool IncludeSkills { get; set; } = true;

    /// <summary>Search saved chat sessions via <see cref="History.IConversationHistorySource"/> (attended turns only).</summary>
    public bool IncludeChats { get; set; } = true;

    /// <summary>Search matching workspace file paths and symbols.</summary>
    public bool IncludeWorkspaceFiles { get; set; } = true;

    /// <summary>Revalidate file-backed source hashes against live disk bytes before returning the pack.</summary>
    public bool RevalidateSources { get; set; } = true;

    /// <summary>Upper bound on repository markdown files scanned per workspace.</summary>
    public int MaxMarkdownFiles { get; set; } = 400;

    /// <summary>Upper bound on bytes read per markdown file.</summary>
    public long MaxMarkdownFileBytes { get; set; } = 256 * 1024;

    /// <summary>Upper bound on saved chat sessions scanned per query.</summary>
    public int MaxChatSessions { get; set; } = 120;

    /// <summary>Upper bound on workspace file paths scanned per query.</summary>
    public int MaxWorkspaceFiles { get; set; } = 4_000;
}

/// <summary>
/// Host-supplied runtime availability check (for example, desktop <c>AppPreferences.ContextEngineEnabled</c>
/// or a benchmark runner's ON/OFF switch). Takes effect immediately without rebuilding DI.
/// </summary>
public interface ICodingContextEngineAvailability
{
    ValueTask<bool> IsEnabledAsync(CancellationToken ct = default);
}

/// <summary>Default harness availability: defers solely to <see cref="CodingContextEngineOptions.Enabled"/>.</summary>
public sealed class AlwaysEnabledCodingContextEngineAvailability : ICodingContextEngineAvailability
{
    public ValueTask<bool> IsEnabledAsync(CancellationToken ct = default) => ValueTask.FromResult(true);
}

/// <summary>Inputs for building a coding <see cref="ContextPack"/>.</summary>
public sealed record CodingContextQueryRequest
{
    public required string WorkspaceRoot { get; init; }
    public required string Query { get; init; }
    public string Purpose { get; init; } = "coding-turn";
    public string Audience { get; init; } = "coding-agent";
    public string? ConversationId { get; init; }
    public Guid? ProfileId { get; init; }
    public DateTimeOffset? Now { get; init; }
    public bool Unattended { get; init; }
    public bool SuppressSavedChats { get; init; }
    public IReadOnlyList<SwarmCore.Agent.Runtime.ContextSourceView> SuppliedSources { get; init; } = [];
    public string? UserExtensionsDirectory { get; init; }
    public IReadOnlySet<string>? OnlyLanes { get; init; }
    public CodingContextEngineOptions? OptionsOverride { get; init; }
}

/// <summary>Host-neutral coding context engine built on <see cref="SwarmCore.Knowledge.ContextPackEngine"/>.</summary>
public interface ICodingContextPackEngine
{
    Task<ContextPack> BuildAsync(CodingContextQueryRequest request, CancellationToken ct = default);
}

/// <summary>
/// Thread-safe per-conversation Context Engine ON/OFF overrides active only while a turn runs.
/// Allows concurrent side-by-side ON vs. OFF comparisons in the same process without touching
/// global configuration or user preferences.
/// </summary>
public sealed class CodingContextTurnOverrides
{
    private readonly ConcurrentDictionary<string, TurnSettings> _overrides = new(StringComparer.Ordinal);
    private readonly record struct TurnSettings(bool? Enabled, bool SuppressSavedChats, IReadOnlyList<SwarmCore.Agent.Runtime.ContextSourceView>? SuppliedSources);

    public IDisposable Enter(string conversationId, bool? enabled, bool suppressSavedChats = false,
        IReadOnlyList<SwarmCore.Agent.Runtime.ContextSourceView>? suppliedSources = null)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return NoopDisposable.Instance;
        var hadPrevious = _overrides.TryGetValue(conversationId, out var previous);
        _overrides[conversationId] = new(enabled ?? previous.Enabled, suppressSavedChats || previous.SuppressSavedChats, suppliedSources ?? previous.SuppliedSources);
        return new Scope(this, conversationId, hadPrevious, previous);
    }

    public bool TryGet(string? conversationId, out bool enabled)
    {
        var setting = conversationId is not null && _overrides.TryGetValue(conversationId, out var current)
            ? current.Enabled : null;
        enabled = setting.GetValueOrDefault();
        return setting.HasValue;
    }

    public bool SuppressesSavedChats(string? conversationId)
        => conversationId is not null && _overrides.TryGetValue(conversationId, out var current) && current.SuppressSavedChats;

    public IReadOnlyList<SwarmCore.Agent.Runtime.ContextSourceView> SuppliedSources(string? conversationId)
        => conversationId is not null && _overrides.TryGetValue(conversationId, out var current) ? current.SuppliedSources ?? [] : [];

    private sealed class Scope(CodingContextTurnOverrides owner, string id, bool hadPrevious, TurnSettings previous) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (hadPrevious) owner._overrides[id] = previous;
            else owner._overrides.TryRemove(id, out _);
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }
}
