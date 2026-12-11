using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.IO;
using SwarmCore.Abstractions.Security;

namespace SwarmCore.Agent.ToolUseEngine;

/// <summary>Configuration for spilling oversized tool results outside the active LLM context.</summary>
public sealed record ToolOutputSpillOptions
{
    public bool Enabled { get; init; }
    public int SpillThresholdChars { get; init; } = 12_288;
    public int PreviewHeadChars { get; init; } = 2_400;
    public int PreviewTailChars { get; init; } = 1_200;
    public int MaxOutputsPerConversation { get; init; } = 48;
    public int MaxBytesPerOutput { get; init; } = 4 * 1024 * 1024;
    public TimeSpan MaxRetainedAge { get; init; } = TimeSpan.FromHours(24);
    public int MaxRetainedConversationDirectories { get; init; } = 64;
}

public sealed record ToolOutputSpillRecord(
    string OutputId,
    string ConversationId,
    string ToolId,
    int TotalChars,
    int TotalLines,
    DateTimeOffset CreatedUtc);

public sealed record ToolOutputSliceResult(
    string OutputId,
    string ToolId,
    int TotalLines,
    int TotalChars,
    int StartLine,
    int ReturnedLines,
    bool HasMore,
    string Content);

public sealed record ToolOutputSearchMatch(int LineNumber, string Line);

public sealed record ToolOutputSearchResult(
    string OutputId,
    string Pattern,
    int MatchCount,
    bool Truncated,
    IReadOnlyList<ToolOutputSearchMatch> Matches);

/// <summary>
/// Conversation-scoped store for oversized tool outputs kept outside the provider prompt
/// so models can inspect slices or search lines on demand via <c>context.inspect_output</c>.
/// </summary>
public interface IToolOutputSpillStore
{
    ToolOutputSpillOptions Options { get; }
    ToolOutputSpillRecord Store(string conversationId, string toolId, string rawOutput);
    (ToolOutputSpillRecord Record, string PreviewJson) StoreWithPreview(string conversationId, string toolId, string rawOutput)
    {
        var rec = Store(conversationId, toolId, rawOutput);
        return (rec, ToolOutputSpillFormatter.FormatSpilledPreview(rec, rawOutput, Options));
    }
    ToolOutputSliceResult? Slice(string conversationId, string outputId, int startLine = 1, int lineCount = 120, int maxChars = 10_000);
    ToolOutputSearchResult? Search(string conversationId, string outputId, string pattern, bool regex = false, int maxMatches = 50, int contextLines = 1);
    IReadOnlyList<ToolOutputSpillRecord> List(string conversationId);
    void ClearConversation(string conversationId);
}

internal static class ToolOutputSpillHelpers
{
    private const string RedactedMarker = "[redacted]";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    public static string ScrubAndClamp(string? rawOutput, int maxBytes)
    {
        var text = rawOutput ?? string.Empty;
        if (maxBytes > 0 && Encoding.UTF8.GetByteCount(text) > maxBytes)
        {
            text = TruncateUtf8Chars(text, maxBytes);
        }
        return CredentialPatterns.Scrub(text, RedactedMarker);
    }

    public static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
    }

    public static ToolOutputSliceResult BuildSlice(ToolOutputSpillRecord record, string[] lines, int startLine, int lineCount, int maxChars)
    {
        var totalLines = lines.Length;
        var clampedStart = totalLines == 0 ? 1 : Math.Clamp(startLine, 1, totalLines);
        var clampedCount = Math.Clamp(lineCount, 1, 500);
        var clampedChars = Math.Clamp(maxChars, 256, 10_000);

        var sb = new StringBuilder();
        var returned = 0;
        var lastIncludedIndex = clampedStart - 2;
        for (var i = clampedStart - 1; i < totalLines && returned < clampedCount; i++)
        {
            var numbered = $"{i + 1}: {lines[i]}";
            var addition = returned == 0 ? numbered.Length : 1 + numbered.Length;
            if (returned > 0 && sb.Length + addition > clampedChars)
                break;
            if (returned == 0 && numbered.Length > clampedChars)
            {
                sb.Append(numbered[..clampedChars]);
                returned = 1;
                lastIncludedIndex = i;
                break;
            }
            if (returned > 0) sb.Append('\n');
            sb.Append(numbered);
            returned++;
            lastIncludedIndex = i;
        }

        var hasMore = totalLines > 0 && lastIncludedIndex < totalLines - 1;
        return new ToolOutputSliceResult(
            record.OutputId,
            record.ToolId,
            totalLines,
            record.TotalChars,
            clampedStart,
            returned,
            hasMore,
            sb.ToString());
    }

    public static ToolOutputSearchResult BuildSearch(
        ToolOutputSpillRecord record,
        string[] lines,
        string pattern,
        bool regex,
        int maxMatches,
        int contextLines)
    {
        if (string.IsNullOrEmpty(pattern))
            throw new ArgumentException("Search pattern is required.", nameof(pattern));

        var clampedMax = Math.Clamp(maxMatches, 1, 200);
        var clampedContext = Math.Clamp(contextLines, 0, 5);
        Regex? compiled = null;
        if (regex)
            compiled = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

        var matchedLineIndices = new List<int>();
        var totalMatchCount = 0;
        var truncated = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var isMatch = compiled is not null
                ? compiled.IsMatch(lines[i])
                : lines[i].Contains(pattern, StringComparison.OrdinalIgnoreCase);
            if (!isMatch) continue;

            totalMatchCount++;
            if (matchedLineIndices.Count < clampedMax)
                matchedLineIndices.Add(i);
            else
                truncated = true;
        }

        var emitted = new SortedSet<int>();
        foreach (var idx in matchedLineIndices)
        {
            var from = Math.Max(0, idx - clampedContext);
            var to = Math.Min(lines.Length - 1, idx + clampedContext);
            for (var j = from; j <= to; j++)
                emitted.Add(j);
        }

        var matches = new List<ToolOutputSearchMatch>(emitted.Count);
        const int maxTotalChars = 10_000;
        var charBudget = 0;
        foreach (var idx in emitted)
        {
            var line = lines[idx];
            if (line.Length > 500) line = line[..500] + "...";
            if (matches.Count > 0 && charBudget + line.Length + 16 > maxTotalChars)
            {
                truncated = true;
                break;
            }
            matches.Add(new ToolOutputSearchMatch(idx + 1, line));
            charBudget += line.Length + 16;
        }

        return new ToolOutputSearchResult(record.OutputId, pattern, totalMatchCount, truncated, matches);
    }

    public static bool IsSafeOutputId(string? outputId)
    {
        if (string.IsNullOrWhiteSpace(outputId) || outputId.Length > 64) return false;
        foreach (var c in outputId)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                return false;
        }
        return true;
    }

    private static string TruncateUtf8Chars(string text, int maxBytes)
    {
        var low = 0;
        var high = text.Length;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (Encoding.UTF8.GetByteCount(text.AsSpan(0, mid)) <= maxBytes)
                low = mid;
            else
                high = mid - 1;
        }
        return text[..low];
    }
}

/// <summary>Formats compact head+tail summaries for spilled tool outputs.</summary>
public static class ToolOutputSpillFormatter
{
    public static string FormatSpilledPreview(ToolOutputSpillRecord record, string content, ToolOutputSpillOptions options)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(options);
        var scrubbed = ToolOutputSpillHelpers.ScrubAndClamp(content, options.MaxBytesPerOutput);
        return FormatSpilledPreviewFromScrubbed(record, scrubbed, options);
    }

    public static string FormatSpilledPreviewFromScrubbed(ToolOutputSpillRecord record, string scrubbedContent, ToolOutputSpillOptions options)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(options);
        var scrubbed = scrubbedContent ?? string.Empty;
        var headLen = Math.Clamp(options.PreviewHeadChars, 200, Math.Max(200, scrubbed.Length));
        var tailLen = Math.Clamp(options.PreviewTailChars, 0, Math.Max(0, scrubbed.Length - headLen));

        var head = scrubbed[..Math.Min(headLen, scrubbed.Length)];
        var tail = tailLen > 0 && scrubbed.Length > headLen
            ? scrubbed[(scrubbed.Length - tailLen)..]
            : string.Empty;

        var obj = new JsonObject
        {
            ["spilled"] = true,
            ["outputId"] = record.OutputId,
            ["tool"] = record.ToolId,
            ["totalChars"] = record.TotalChars,
            ["totalLines"] = record.TotalLines,
            ["head"] = head,
            ["tail"] = tail,
            ["hint"] = $"Full output ({record.TotalLines} lines, {record.TotalChars} chars) stored outside active context under '{record.OutputId}'. "
                + "Use context.inspect_output with mode='slice' (startLine, lineCount) or mode='search' (pattern) instead of re-running the command."
        };
        return obj.ToJsonString();
    }
}

/// <summary>Thread-safe, conversation-isolated in-memory spill store.</summary>
public sealed class InMemoryToolOutputSpillStore(ToolOutputSpillOptions? options = null, TimeProvider? time = null) : IToolOutputSpillStore
{
    private readonly ToolOutputSpillOptions _options = options ?? new ToolOutputSpillOptions();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, ConversationBucket> _conversations = new(StringComparer.Ordinal);

    private sealed class ConversationBucket
    {
        public readonly object Gate = new();
        public readonly LinkedList<Entry> Order = new();
        public readonly Dictionary<string, LinkedListNode<Entry>> ById = new(StringComparer.Ordinal);
    }

    private sealed record Entry(ToolOutputSpillRecord Record, string Content, string[] Lines);

    public ToolOutputSpillOptions Options => _options;

    public ToolOutputSpillRecord Store(string conversationId, string toolId, string rawOutput)
        => StoreCore(conversationId, toolId, rawOutput).Record;

    public (ToolOutputSpillRecord Record, string PreviewJson) StoreWithPreview(string conversationId, string toolId, string rawOutput)
    {
        var (record, cleanText) = StoreCore(conversationId, toolId, rawOutput);
        return (record, ToolOutputSpillFormatter.FormatSpilledPreviewFromScrubbed(record, cleanText, _options));
    }

    private (ToolOutputSpillRecord Record, string CleanText) StoreCore(string conversationId, string toolId, string rawOutput)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) throw new ArgumentException("Conversation id is required.", nameof(conversationId));
        var cleanTool = string.IsNullOrWhiteSpace(toolId) ? "tool" : toolId.Trim();
        var cleanText = ToolOutputSpillHelpers.ScrubAndClamp(rawOutput, _options.MaxBytesPerOutput);
        var lines = ToolOutputSpillHelpers.SplitLines(cleanText);
        var id = "out_" + Guid.NewGuid().ToString("N")[..12];
        var record = new ToolOutputSpillRecord(id, conversationId, cleanTool, cleanText.Length, lines.Length, _time.GetUtcNow());

        var bucket = _conversations.GetOrAdd(conversationId, _ => new ConversationBucket());
        lock (bucket.Gate)
        {
            PruneBucketLocked(bucket);
            var node = bucket.Order.AddLast(new Entry(record, cleanText, lines));
            bucket.ById[id] = node;
            var cap = Math.Max(1, _options.MaxOutputsPerConversation);
            while (bucket.Order.Count > cap && bucket.Order.First is { } oldest)
            {
                bucket.ById.Remove(oldest.Value.Record.OutputId);
                bucket.Order.RemoveFirst();
            }
        }
        return (record, cleanText);
    }

    public ToolOutputSliceResult? Slice(string conversationId, string outputId, int startLine = 1, int lineCount = 120, int maxChars = 10_000)
    {
        var entry = Find(conversationId, outputId);
        return entry is null ? null : ToolOutputSpillHelpers.BuildSlice(entry.Record, entry.Lines, startLine, lineCount, maxChars);
    }

    public ToolOutputSearchResult? Search(string conversationId, string outputId, string pattern, bool regex = false, int maxMatches = 50, int contextLines = 1)
    {
        var entry = Find(conversationId, outputId);
        return entry is null ? null : ToolOutputSpillHelpers.BuildSearch(entry.Record, entry.Lines, pattern, regex, maxMatches, contextLines);
    }

    public IReadOnlyList<ToolOutputSpillRecord> List(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || !_conversations.TryGetValue(conversationId, out var bucket))
            return [];
        lock (bucket.Gate)
        {
            PruneBucketLocked(bucket);
            return bucket.Order.Select(e => e.Record).OrderByDescending(r => r.CreatedUtc).ToArray();
        }
    }

    public void ClearConversation(string conversationId)
    {
        if (!string.IsNullOrWhiteSpace(conversationId))
            _conversations.TryRemove(conversationId, out _);
    }

    private Entry? Find(string conversationId, string outputId)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || !ToolOutputSpillHelpers.IsSafeOutputId(outputId))
            return null;
        if (!_conversations.TryGetValue(conversationId, out var bucket))
            return null;
        lock (bucket.Gate)
        {
            PruneBucketLocked(bucket);
            return bucket.ById.TryGetValue(outputId, out var node) ? node.Value : null;
        }
    }

    private void PruneBucketLocked(ConversationBucket bucket)
    {
        if (_options.MaxRetainedAge <= TimeSpan.Zero) return;
        var cutoff = _time.GetUtcNow() - _options.MaxRetainedAge;
        while (bucket.Order.First is { } first && first.Value.Record.CreatedUtc < cutoff)
        {
            bucket.ById.Remove(first.Value.Record.OutputId);
            bucket.Order.RemoveFirst();
        }
    }
}

/// <summary>
/// Disk-backed, conversation-partitioned spill store with atomic writes, symlink rejection,
/// and count/age pruning via <see cref="ManagedScratch"/>.
/// </summary>
public sealed class FileToolOutputSpillStore : IToolOutputSpillStore
{
    private static readonly TimeSpan RootPruneInterval = TimeSpan.FromSeconds(60);

    private readonly string _rootDirectory;
    private readonly ToolOutputSpillOptions _options;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, object> _convLocks = new(StringComparer.Ordinal);
    private readonly object _rootPruneGate = new();
    private DateTimeOffset _lastRootPruneUtc = DateTimeOffset.MinValue;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public FileToolOutputSpillStore(string rootDirectory, ToolOutputSpillOptions? options = null, TimeProvider? time = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
            throw new ArgumentException("Root directory is required.", nameof(rootDirectory));
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _options = options ?? new ToolOutputSpillOptions { Enabled = true };
        _time = time ?? TimeProvider.System;
        Directory.CreateDirectory(_rootDirectory);
        RejectReparsePoint(_rootDirectory);
        Prune();
    }

    public ToolOutputSpillOptions Options => _options;

    public ToolOutputSpillRecord Store(string conversationId, string toolId, string rawOutput)
        => StoreCore(conversationId, toolId, rawOutput).Record;

    public (ToolOutputSpillRecord Record, string PreviewJson) StoreWithPreview(string conversationId, string toolId, string rawOutput)
    {
        var (record, cleanText) = StoreCore(conversationId, toolId, rawOutput);
        return (record, ToolOutputSpillFormatter.FormatSpilledPreviewFromScrubbed(record, cleanText, _options));
    }

    private (ToolOutputSpillRecord Record, string CleanText) StoreCore(string conversationId, string toolId, string rawOutput)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) throw new ArgumentException("Conversation id is required.", nameof(conversationId));
        var cleanTool = string.IsNullOrWhiteSpace(toolId) ? "tool" : toolId.Trim();
        var cleanText = ToolOutputSpillHelpers.ScrubAndClamp(rawOutput, _options.MaxBytesPerOutput);
        var lines = ToolOutputSpillHelpers.SplitLines(cleanText);
        var id = "out_" + Guid.NewGuid().ToString("N")[..12];
        var record = new ToolOutputSpillRecord(id, conversationId, cleanTool, cleanText.Length, lines.Length, _time.GetUtcNow());

        var convLock = LockForConversation(conversationId);
        lock (convLock)
        {
            var convDir = EnsureConversationDirectory(conversationId, create: true)!;
            var txtPath = Path.Combine(convDir, id + ".txt");
            var metaPath = Path.Combine(convDir, id + ".meta.json");
            WriteAtomicText(txtPath, cleanText);
            WriteAtomicText(metaPath, JsonSerializer.Serialize(record, JsonOptions));
            try { File.SetLastWriteTimeUtc(metaPath, record.CreatedUtc.UtcDateTime); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            PruneConversationLocked(convDir);
        }

        MaybePruneRoot();
        return (record, cleanText);
    }

    public ToolOutputSliceResult? Slice(string conversationId, string outputId, int startLine = 1, int lineCount = 120, int maxChars = 10_000)
    {
        var loaded = TryLoad(conversationId, outputId);
        if (loaded is null) return null;
        var (record, content) = loaded.Value;
        var lines = ToolOutputSpillHelpers.SplitLines(content);
        return ToolOutputSpillHelpers.BuildSlice(record, lines, startLine, lineCount, maxChars);
    }

    public ToolOutputSearchResult? Search(string conversationId, string outputId, string pattern, bool regex = false, int maxMatches = 50, int contextLines = 1)
    {
        var loaded = TryLoad(conversationId, outputId);
        if (loaded is null) return null;
        var (record, content) = loaded.Value;
        var lines = ToolOutputSpillHelpers.SplitLines(content);
        return ToolOutputSpillHelpers.BuildSearch(record, lines, pattern, regex, maxMatches, contextLines);
    }

    public IReadOnlyList<ToolOutputSpillRecord> List(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return [];
        var convLock = LockForConversation(conversationId);
        lock (convLock)
        {
            var convDir = EnsureConversationDirectory(conversationId, create: false);
            if (convDir is null) return [];
            var cutoff = _time.GetUtcNow() - _options.MaxRetainedAge;
            var list = new List<ToolOutputSpillRecord>();
            foreach (var metaFile in Directory.EnumerateFiles(convDir, "*.meta.json", SearchOption.TopDirectoryOnly))
            {
                if (IsReparsePoint(metaFile)) continue;
                try
                {
                    var rec = JsonSerializer.Deserialize<ToolOutputSpillRecord>(File.ReadAllText(metaFile), JsonOptions);
                    if (rec is null) continue;
                    if (!string.Equals(rec.ConversationId, conversationId, StringComparison.Ordinal)) continue;
                    if (_options.MaxRetainedAge > TimeSpan.Zero && rec.CreatedUtc < cutoff) continue;
                    var txtPath = Path.Combine(convDir, rec.OutputId + ".txt");
                    if (File.Exists(txtPath) && !IsReparsePoint(txtPath))
                        list.Add(rec);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            }
            return list.OrderByDescending(r => r.CreatedUtc).ToArray();
        }
    }

    public void ClearConversation(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        var convLock = LockForConversation(conversationId);
        lock (convLock)
        {
            var convDir = EnsureConversationDirectory(conversationId, create: false);
            if (convDir is not null)
                TryDeleteDirectory(convDir);
        }
    }

    public void Prune()
    {
        lock (_rootPruneGate)
        {
            _lastRootPruneUtc = _time.GetUtcNow();
            PruneRootUnlocked();
            if (!Directory.Exists(_rootDirectory) || IsReparsePoint(_rootDirectory)) return;
            foreach (var dir in Directory.EnumerateDirectories(_rootDirectory, "conv-*", SearchOption.TopDirectoryOnly))
            {
                if (IsReparsePoint(dir)) continue;
                var dirName = Path.GetFileName(dir);
                var convLock = _convLocks.GetOrAdd(dirName, _ => new object());
                lock (convLock)
                {
                    if (Directory.Exists(dir) && !IsReparsePoint(dir))
                        PruneConversationLocked(dir);
                }
            }
        }
    }

    private (ToolOutputSpillRecord Record, string Content)? TryLoad(string conversationId, string outputId)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || !ToolOutputSpillHelpers.IsSafeOutputId(outputId))
            return null;
        var convLock = LockForConversation(conversationId);
        lock (convLock)
        {
            var convDir = EnsureConversationDirectory(conversationId, create: false);
            if (convDir is null) return null;
            var metaPath = Path.Combine(convDir, outputId + ".meta.json");
            var txtPath = Path.Combine(convDir, outputId + ".txt");
            if (!File.Exists(metaPath) || !File.Exists(txtPath) || IsReparsePoint(metaPath) || IsReparsePoint(txtPath))
                return null;
            try
            {
                var record = JsonSerializer.Deserialize<ToolOutputSpillRecord>(File.ReadAllText(metaPath), JsonOptions);
                if (record is null || !string.Equals(record.ConversationId, conversationId, StringComparison.Ordinal))
                    return null;
                if (_options.MaxRetainedAge > TimeSpan.Zero && record.CreatedUtc < _time.GetUtcNow() - _options.MaxRetainedAge)
                    return null;
                var content = File.ReadAllText(txtPath);
                return (record, content);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }
    }

    private object LockForConversation(string conversationId)
        => _convLocks.GetOrAdd(ConversationDirName(conversationId), _ => new object());

    private static string ConversationDirName(string conversationId)
        => "conv-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(conversationId))).ToLowerInvariant()[..24];

    private string? EnsureConversationDirectory(string conversationId, bool create)
    {
        var dir = Path.Combine(_rootDirectory, ConversationDirName(conversationId));
        if (!Directory.Exists(dir))
        {
            if (!create) return null;
            Directory.CreateDirectory(dir);
        }
        RejectReparsePoint(dir);
        return dir;
    }

    private void PruneConversationLocked(string convDir)
    {
        try
        {
            var nowUtc = _time.GetUtcNow().UtcDateTime;
            var maxOutputs = Math.Max(1, _options.MaxOutputsPerConversation);
            var hasMaxAge = _options.MaxRetainedAge > TimeSpan.Zero;
            var cutoff = hasMaxAge ? nowUtc - _options.MaxRetainedAge : DateTime.MinValue;
            var metas = new DirectoryInfo(convDir).EnumerateFiles("*.meta.json", SearchOption.TopDirectoryOnly)
                .Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ThenBy(f => f.Name, StringComparer.Ordinal)
                .ToList();

            // Hard count cap: remove all outputs beyond MaxOutputsPerConversation regardless of age.
            foreach (var excessMeta in metas.Skip(maxOutputs))
            {
                var id = excessMeta.Name[..^".meta.json".Length];
                TryDeleteFile(excessMeta.FullName);
                TryDeleteFile(Path.Combine(convDir, id + ".txt"));
            }

            // Age cap among retained slots.
            if (hasMaxAge)
            {
                foreach (var oldMeta in metas.Take(maxOutputs))
                {
                    if (oldMeta.LastWriteTimeUtc >= cutoff) continue;
                    var id = oldMeta.Name[..^".meta.json".Length];
                    TryDeleteFile(oldMeta.FullName);
                    TryDeleteFile(Path.Combine(convDir, id + ".txt"));
                }
            }

            // Clean stray temp files older than 1 hour.
            ManagedScratch.PruneFiles(convDir, "*.tmp", keepNewest: 0, maxAge: TimeSpan.FromHours(1), nowUtc: nowUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void MaybePruneRoot()
    {
        var now = _time.GetUtcNow();
        lock (_rootPruneGate)
        {
            if (now - _lastRootPruneUtc < RootPruneInterval && now >= _lastRootPruneUtc)
                return;
            _lastRootPruneUtc = now;
            PruneRootUnlocked();
        }
    }

    private void PruneRootUnlocked()
    {
        try
        {
            var nowUtc = _time.GetUtcNow().UtcDateTime;
            var maxDirs = Math.Max(1, _options.MaxRetainedConversationDirectories);
            var maxAge = _options.MaxRetainedAge > TimeSpan.Zero ? _options.MaxRetainedAge : TimeSpan.FromHours(24);
            ManagedScratch.PruneDirectories(_rootDirectory, "conv-*", maxDirs, maxAge, nowUtc: nowUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void WriteAtomicText(string targetPath, string content)
    {
        var dir = Path.GetDirectoryName(targetPath)!;
        var tmp = Path.Combine(dir, "." + Path.GetFileName(targetPath) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            File.WriteAllText(tmp, content, Encoding.UTF8);
            File.Move(tmp, targetPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tmp);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path) && !IsReparsePoint(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    private static void RejectReparsePoint(string path)
    {
        if (IsReparsePoint(path))
            throw new IOException($"Refusing to traverse reparse point '{path}'.");
    }
}
