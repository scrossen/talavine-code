using System.Text.Json.Nodes;

namespace SwarmCore.Coding.Files;

/// <summary>Kind of workspace file change observed from a completed coding tool call.</summary>
public enum LiveFileChangeKind
{
    Created,
    Updated,
    Deleted,
}

/// <summary>One workspace file created, updated, or deleted during the active turn.</summary>
public sealed record LiveFileChange(string Path, LiveFileChangeKind Kind, DateTime UpdatedUtc);

/// <summary>
/// Tracks files created, updated, or deleted across engine and native CLI tool calls
/// during a turn so hosts can show a live, clickable progress list without polling disk.
/// </summary>
public sealed class LiveFileActivityTracker
{
    private readonly Dictionary<string, LiveFileChange> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = [];

    public int Count => _order.Count;

    public void Clear()
    {
        _byPath.Clear();
        _order.Clear();
    }

    public bool Record(string toolName, JsonObject? input, string? repositoryRoot = null, DateTime? atUtc = null)
    {
        var extracted = Extract(toolName, input, repositoryRoot);
        if (extracted.Count == 0) return false;
        var timestamp = atUtc ?? DateTime.UtcNow;
        var changed = false;
        foreach (var (path, kind) in extracted)
        {
            if (_byPath.TryGetValue(path, out var existing))
            {
                // A file created earlier in the same turn stays "Created" through subsequent edits
                // unless it is later deleted.
                var merged = existing.Kind == LiveFileChangeKind.Created && kind == LiveFileChangeKind.Updated
                    ? LiveFileChangeKind.Created
                    : kind;
                _byPath[path] = new LiveFileChange(path, merged, timestamp);
                changed = true;
            }
            else
            {
                _order.Add(path);
                _byPath[path] = new LiveFileChange(path, kind, timestamp);
                changed = true;
            }
        }
        return changed;
    }

    public IReadOnlyList<LiveFileChange> Snapshot()
    {
        if (_order.Count == 0) return [];
        var list = new List<LiveFileChange>(_order.Count);
        foreach (var path in _order)
        {
            if (_byPath.TryGetValue(path, out var item))
                list.Add(item);
        }
        return list;
    }

    /// <summary>
    /// Extracts normalized `(Path, Kind)` entries from a mutating file tool call across
    /// SwarmCore engine tools and Claude, Codex, Gemini/Antigravity, and Grok native CLIs.
    /// </summary>
    public static IReadOnlyList<(string Path, LiveFileChangeKind Kind)> Extract(
        string toolName,
        JsonObject? input,
        string? repositoryRoot = null)
    {
        if (string.IsNullOrWhiteSpace(toolName) || input is null) return [];

        var normalizedTool = toolName.Trim();

        if (string.Equals(normalizedTool, "codex.file_change", StringComparison.OrdinalIgnoreCase))
        {
            var results = new List<(string, LiveFileChangeKind)>();
            if (TryGetProperty(input, "changes") is JsonArray changes)
            {
                foreach (var node in changes)
                {
                    if (node is not JsonObject item) continue;
                    var path = NormalizePath(ReadPath(item), repositoryRoot);
                    if (path is null) continue;
                    results.Add((path, ParseChangeKind(ReadString(item, "kind"))));
                }
            }
            else if (NormalizePath(ReadPath(input), repositoryRoot) is { } singlePath)
            {
                results.Add((singlePath, ParseChangeKind(ReadString(input, "kind"))));
            }
            return results;
        }

        var kind = ClassifyTool(normalizedTool, input);
        if (kind is null) return [];

        var targetPath = NormalizePath(ReadPath(input), repositoryRoot);
        return targetPath is null ? [] : [(targetPath, kind.Value)];
    }

    private static LiveFileChangeKind? ClassifyTool(string toolName, JsonObject input)
    {
        switch (toolName.ToLowerInvariant())
        {
            case "create_file":
            case "fs.create_file":
                return LiveFileChangeKind.Created;

            case "write_file":
            case "write_to_file":
            case "fs.write_file":
            case "write":
                return ReadBool(input, "overwrite") == true || ReadBool(input, "append") == true
                    ? LiveFileChangeKind.Updated
                    : LiveFileChangeKind.Created;

            case "edit_file":
            case "edit":
            case "multiedit":
            case "code.edit_file":
            case "replace":
            case "replace_file_content":
            case "multi_replace_file_content":
            case "str_replace":
            case "search_replace":
            case "sed_file":
            case "apply_patch":
            case "notebook_edit":
            case "notebookedit":
                return LiveFileChangeKind.Updated;

            case "delete_file":
            case "remove_file":
            case "fs.delete_file":
                return LiveFileChangeKind.Deleted;

            default:
                return null;
        }
    }

    private static LiveFileChangeKind ParseChangeKind(string? kind) => (kind ?? "").Trim().ToLowerInvariant() switch
    {
        "add" or "added" or "create" or "created" or "new" => LiveFileChangeKind.Created,
        "delete" or "deleted" or "remove" or "removed" => LiveFileChangeKind.Deleted,
        _ => LiveFileChangeKind.Updated,
    };

    private static string? ReadPath(JsonObject obj)
        => ReadString(obj, "path")
           ?? ReadString(obj, "file_path")
           ?? ReadString(obj, "filePath")
           ?? ReadString(obj, "target_file")
           ?? ReadString(obj, "targetFile")
           ?? ReadString(obj, "notebook_path")
           ?? ReadString(obj, "destination");

    private static JsonNode? TryGetProperty(JsonObject obj, string name)
    {
        foreach (var kv in obj)
        {
            if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }
        return null;
    }

    private static string? ReadString(JsonObject obj, string name)
        => TryGetProperty(obj, name) is JsonValue value && value.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s)
            ? s.Trim()
            : null;

    private static bool? ReadBool(JsonObject obj, string name)
        => TryGetProperty(obj, name) is JsonValue value && value.TryGetValue<bool>(out var b)
            ? b
            : null;

    internal static string? NormalizePath(string? rawPath, string? repositoryRoot)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        var candidate = rawPath.Trim().Trim('"');
        if (candidate.Length == 0) return null;

        if (!string.IsNullOrWhiteSpace(repositoryRoot))
        {
            try
            {
                var fullRoot = Path.GetFullPath(repositoryRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (Path.IsPathRooted(candidate))
                {
                    var fullCandidate = Path.GetFullPath(candidate);
                    var relative = Path.GetRelativePath(fullRoot, fullCandidate);
                    if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
                    {
                        candidate = relative;
                    }
                }
            }
            catch
            {
                // Keep raw path when invalid path characters appear.
            }
        }

        candidate = candidate.Replace('\\', '/');
        while (candidate.StartsWith("./", StringComparison.Ordinal))
            candidate = candidate[2..];
        return candidate.Length > 0 ? candidate : null;
    }
}
