using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Context;
using SwarmCore.Coding.Prompting;
using SwarmCore.Knowledge;

namespace SwarmCore.Coding.Context;

/// <summary>One workspace file recently read or modified during the current conversation.</summary>
public sealed record WorkingSetFileRecord(
    string RelativePath,
    string FullPath,
    string LastAction,
    DateTimeOffset LastTouchedUtc,
    string? ObservedSha256,
    int TouchCount);

/// <summary>One shell/build/test command recently executed during the current conversation.</summary>
public sealed record WorkingSetCommandRecord(
    string Command,
    bool Failed,
    string Summary,
    DateTimeOffset ExecutedUtc,
    bool WasMultiLine = false);

/// <summary>Snapshot of the active session's working set for a single conversation and workspace.</summary>
public sealed record SessionWorkingSetSnapshot(
    string ConversationId,
    string WorkspaceRoot,
    IReadOnlyList<WorkingSetFileRecord> Files,
    IReadOnlyList<WorkingSetCommandRecord> Commands);

/// <summary>
/// Thread-safe, bounded per-conversation working-set tracker recording files read/edited and
/// recent build/test command outcomes inside <see cref="Routing.CodingTurnOrchestrator"/>.
/// Stores live SHA-256 digests rather than cached file bodies so any external edit or deletion
/// between turns is detected immediately on the next retrieval.
/// </summary>
public sealed class CodingWorkingSetStore
{
    private const int MaxConversations = 64;
    private const int MaxFilesPerConversation = 24;
    private const int MaxCommandsPerConversation = 6;
    private const int MaxCommandSummaryChars = 220;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static readonly HashSet<string> FileReadTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "fs.read_file", "fs.read_json", "notebook.read", "Read", "read_file", "view_file", "cat"
    };

    private static readonly HashSet<string> FileEditTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "fs.write_file", "code.edit_file", "Edit", "Write", "MultiEdit", "NotebookEdit", "write_file",
        "write_to_file", "edit_file", "create_file", "replace", "replace_file_content",
        "multi_replace_file_content", "sed_file", "str_replace", "search_replace", "apply_patch",
        "delete_file", "remove_file", Tools.NotebookEditTool.ToolId,
        Native.CodexNativeLaneRunner.FileChangeToolName,
        Native.NativeToolSideEffects.ClaudeBridgePrefix + Native.NativeToolSideEffects.BridgeNotebookEdit,
        Native.NativeToolSideEffects.DirectBridgePrefix + Native.NativeToolSideEffects.BridgeNotebookEdit,
        Native.NativeToolSideEffects.BridgeNotebookEdit
    };

    private static readonly HashSet<string> CrystalQueryTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "crystals.query_md", "crystals.compile_md", "crystals.run", "crystal_run", "crystal_compile"
    };

    private static readonly HashSet<string> ShellTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "shell.exec", "Bash", "PowerShell", "run_shell_command", "run_command",
        "run_terminal_cmd", "shell", "execute_command", "codex.command"
    };

    private sealed class ConversationState(string workspaceRoot)
    {
        public readonly object Gate = new();
        public string WorkspaceRoot = workspaceRoot;
        public long LastAccessedTicks = DateTime.UtcNow.Ticks;
        public readonly Dictionary<string, WorkingSetFileRecord> Files = new(PathComparer);
        public readonly List<WorkingSetCommandRecord> Commands = [];
    }

    private readonly ConcurrentDictionary<string, ConversationState> _sessions = new(StringComparer.Ordinal);

    public void RecordToolOutcome(
        string? conversationId,
        string? workspaceRoot,
        string toolName,
        JsonObject? input,
        string? result,
        bool isError,
        long maxFileBytes = 256 * 1024)
    {
        if (string.IsNullOrWhiteSpace(conversationId)
            || string.IsNullOrWhiteSpace(workspaceRoot)
            || string.IsNullOrWhiteSpace(toolName))
        {
            return;
        }

        var normalizedRoot = NormalizeRoot(workspaceRoot);
        var state = _sessions.GetOrAdd(conversationId, _ => new ConversationState(normalizedRoot));
        var now = DateTimeOffset.UtcNow;

        if (FileReadTools.Contains(toolName) || FileEditTools.Contains(toolName))
        {
            if (isError) return;
            var rawPath = ExtractPath(input);
            if (string.IsNullOrWhiteSpace(rawPath)) return;
            var resolved = TryResolveWorkspaceRelativePath(normalizedRoot, rawPath);
            if (resolved is null) return;

            var (rel, full) = resolved.Value;
            var action = FileEditTools.Contains(toolName) ? "edited" : "read";
            var sha = CodingMarkdownCache.TryComputeLiveSha256(full, maxFileBytes);

            lock (state.Gate)
            {
                ResetIfWorkspaceChanged(state, normalizedRoot);
                state.LastAccessedTicks = now.UtcTicks;
                if (state.Files.TryGetValue(rel, out var existing))
                {
                    var effectiveAction = existing.LastAction == "edited" && action == "read" ? "edited" : action;
                    state.Files[rel] = existing with
                    {
                        LastAction = effectiveAction,
                        LastTouchedUtc = now,
                        ObservedSha256 = sha,
                        TouchCount = existing.TouchCount + 1
                    };
                }
                else
                {
                    state.Files[rel] = new WorkingSetFileRecord(rel, full, action, now, sha, TouchCount: 1);
                    TrimFilesUnlocked(state);
                }
            }
            TrimConversationsIfNeeded();
            return;
        }

        if (CrystalQueryTools.Contains(toolName))
        {
            if (isError) return;
            var rawPath = ExtractCrystalSourcePath(input, result);
            if (!string.IsNullOrWhiteSpace(rawPath))
                RecordCrystalQuery(conversationId, normalizedRoot, rawPath, maxFileBytes);
            return;
        }

        if (ShellTools.Contains(toolName))
        {
            var command = ExtractCommand(input);
            if (string.IsNullOrWhiteSpace(command) || PromptEvidence.ContainsCredential(command))
                return;

            var summary = ExtractCompactOutcome(result, isError);
            if (PromptEvidence.ContainsCredential(summary))
                summary = isError ? "Command failed (output withheld for sensitive content)." : "Command completed.";

            lock (state.Gate)
            {
                ResetIfWorkspaceChanged(state, normalizedRoot);
                state.LastAccessedTicks = now.UtcTicks;
                var isMultiLine = command.IndexOfAny(['\r', '\n']) >= 0;
                state.Commands.Insert(0, new WorkingSetCommandRecord(
                    ClipSingleLine(command, 400),
                    isError,
                    summary,
                    now,
                    WasMultiLine: isMultiLine));
                if (state.Commands.Count > MaxCommandsPerConversation)
                    state.Commands.RemoveRange(MaxCommandsPerConversation, state.Commands.Count - MaxCommandsPerConversation);
            }
            TrimConversationsIfNeeded();
        }
    }

    /// <summary>
    /// Records a Markdown file queried through <c>crystals.query_md</c> along with its live on-disk
    /// SHA-256 so the Context Engine does not double-inject unchanged sections of the same file in
    /// the same conversation while automatically resuming injection if the file is edited on disk.
    /// </summary>
    public void RecordCrystalQuery(
        string? conversationId,
        string? workspaceRoot,
        string? sourceFile,
        long maxFileBytes = 256 * 1024)
    {
        if (string.IsNullOrWhiteSpace(conversationId)
            || string.IsNullOrWhiteSpace(workspaceRoot)
            || string.IsNullOrWhiteSpace(sourceFile))
        {
            return;
        }

        var normalizedRoot = NormalizeRoot(workspaceRoot);
        var resolved = TryResolveWorkspaceRelativePath(normalizedRoot, sourceFile);
        if (resolved is null) return;
        var (rel, full) = resolved.Value;
        var sha = CodingMarkdownCache.TryComputeLiveSha256(full, maxFileBytes);
        var now = DateTimeOffset.UtcNow;

        var state = _sessions.GetOrAdd(conversationId, _ => new ConversationState(normalizedRoot));
        lock (state.Gate)
        {
            ResetIfWorkspaceChanged(state, normalizedRoot);
            state.LastAccessedTicks = now.UtcTicks;
            if (state.Files.TryGetValue(rel, out var existing))
            {
                var effectiveAction = existing.LastAction == "edited" ? "edited" : "crystal-queried";
                state.Files[rel] = existing with
                {
                    LastAction = effectiveAction,
                    LastTouchedUtc = now,
                    ObservedSha256 = sha,
                    TouchCount = existing.TouchCount + 1
                };
            }
            else
            {
                state.Files[rel] = new WorkingSetFileRecord(rel, full, "crystal-queried", now, sha, TouchCount: 1);
                TrimFilesUnlocked(state);
            }
        }
        TrimConversationsIfNeeded();
    }

    /// <summary>
    /// Returns workspace-relative paths already queried via Markdown Crystals in the active conversation
    /// whose on-disk SHA-256 still matches the queried version. If a file was modified or deleted on disk
    /// since the Crystal query, it is omitted so the Context Engine can surface the updated content.
    /// </summary>
    public IReadOnlySet<string> GetFreshCrystalQueriedPaths(
        string? conversationId,
        string? workspaceRoot,
        long maxFileBytes = 256 * 1024)
    {
        var empty = new HashSet<string>(PathComparer);
        if (string.IsNullOrWhiteSpace(conversationId) || string.IsNullOrWhiteSpace(workspaceRoot))
            return empty;
        if (!_sessions.TryGetValue(conversationId, out var state))
            return empty;

        var normalizedRoot = NormalizeRoot(workspaceRoot);
        WorkingSetFileRecord[] candidates;
        lock (state.Gate)
        {
            if (!PathComparer.Equals(state.WorkspaceRoot, normalizedRoot))
                return empty;
            candidates = state.Files.Values
                .Where(static f => string.Equals(f.LastAction, "crystal-queried", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(f.ObservedSha256))
                .ToArray();
        }

        if (candidates.Length == 0) return empty;
        foreach (var file in candidates)
        {
            var liveSha = CodingMarkdownCache.TryComputeLiveSha256(file.FullPath, maxFileBytes);
            if (!string.IsNullOrWhiteSpace(liveSha)
                && string.Equals(liveSha, file.ObservedSha256, StringComparison.OrdinalIgnoreCase))
            {
                empty.Add(file.RelativePath);
            }
        }
        return empty;
    }

    private static string? ExtractCrystalSourcePath(JsonObject? input, string? result)
    {
        if (input is not null)
        {
            foreach (var key in new[] { "markdownFile", "MarkdownFile", "mdFile", "sourceFile", "SourceFile", "path" })
            {
                if (input.TryGetPropertyValue(key, out var node)
                    && node is JsonValue val
                    && val.TryGetValue<string>(out var s)
                    && !string.IsNullOrWhiteSpace(s))
                {
                    return s.Trim();
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(result))
        {
            try
            {
                using var doc = JsonDocument.Parse(result);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in new[] { "SourceFile", "sourceFile" })
                    {
                        if (doc.RootElement.TryGetProperty(prop, out var el)
                            && el.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(el.GetString()))
                        {
                            return el.GetString()!.Trim();
                        }
                    }
                }
            }
            catch (JsonException) { }
        }

        return null;
    }

    /// <summary>Explicitly records a file touch (useful for tests or host integrations).</summary>
    public void RecordFileTouch(
        string conversationId,
        string workspaceRoot,
        string relativePath,
        string action,
        long maxFileBytes = 256 * 1024)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(relativePath))
            return;

        var normalizedRoot = NormalizeRoot(workspaceRoot);
        var resolved = TryResolveWorkspaceRelativePath(normalizedRoot, relativePath);
        if (resolved is null) return;
        var (rel, full) = resolved.Value;
        var sha = CodingMarkdownCache.TryComputeLiveSha256(full, maxFileBytes);
        var now = DateTimeOffset.UtcNow;

        var state = _sessions.GetOrAdd(conversationId, _ => new ConversationState(normalizedRoot));
        lock (state.Gate)
        {
            ResetIfWorkspaceChanged(state, normalizedRoot);
            state.LastAccessedTicks = now.UtcTicks;
            var count = state.Files.TryGetValue(rel, out var existing) ? existing.TouchCount + 1 : 1;
            state.Files[rel] = new WorkingSetFileRecord(rel, full, action, now, sha, count);
            TrimFilesUnlocked(state);
        }
        TrimConversationsIfNeeded();
    }

    public SessionWorkingSetSnapshot? TryGetSnapshot(string? conversationId, string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || string.IsNullOrWhiteSpace(workspaceRoot))
            return null;
        if (!_sessions.TryGetValue(conversationId, out var state))
            return null;

        var normalizedRoot = NormalizeRoot(workspaceRoot);
        lock (state.Gate)
        {
            if (!PathComparer.Equals(state.WorkspaceRoot, normalizedRoot))
                return null;
            if (state.Files.Count == 0 && state.Commands.Count == 0)
                return null;

            state.LastAccessedTicks = DateTime.UtcNow.Ticks;
            var orderedFiles = state.Files.Values
                .OrderByDescending(static f => f.LastAction == "edited")
                .ThenByDescending(static f => f.LastTouchedUtc)
                .ToArray();
            var commands = state.Commands.ToArray();
            return new SessionWorkingSetSnapshot(conversationId, normalizedRoot, orderedFiles, commands);
        }
    }

    public void Clear(string conversationId)
    {
        if (!string.IsNullOrWhiteSpace(conversationId))
            _sessions.TryRemove(conversationId, out _);
    }

    private static void ResetIfWorkspaceChanged(ConversationState state, string normalizedRoot)
    {
        if (PathComparer.Equals(state.WorkspaceRoot, normalizedRoot))
            return;
        state.WorkspaceRoot = normalizedRoot;
        state.Files.Clear();
        state.Commands.Clear();
    }

    private static void TrimFilesUnlocked(ConversationState state)
    {
        if (state.Files.Count <= MaxFilesPerConversation) return;
        foreach (var oldest in state.Files.Values
                     .OrderBy(static f => f.LastTouchedUtc)
                     .Take(state.Files.Count - MaxFilesPerConversation)
                     .ToArray())
        {
            state.Files.Remove(oldest.RelativePath);
        }
    }

    private void TrimConversationsIfNeeded()
    {
        if (_sessions.Count <= MaxConversations) return;
        foreach (var kv in _sessions
                     .OrderBy(static p => Volatile.Read(ref p.Value.LastAccessedTicks))
                     .Take(_sessions.Count - (MaxConversations * 3 / 4)))
        {
            _sessions.TryRemove(kv.Key, out _);
        }
    }

    private static string NormalizeRoot(string workspaceRoot)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));

    private static (string RelativePath, string FullPath)? TryResolveWorkspaceRelativePath(string root, string rawPath)
    {
        try
        {
            var cleaned = rawPath.Trim().Trim('"', '\'');
            if (cleaned.Length == 0 || cleaned.Contains('\0')) return null;
            var full = Path.IsPathRooted(cleaned)
                ? Path.GetFullPath(cleaned)
                : Path.GetFullPath(Path.Combine(root, cleaned));
            var rootPrefix = root + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!full.StartsWith(rootPrefix, comparison)) return null;
            var rel = Path.GetRelativePath(root, full).Replace('\\', '/');
            if (rel.StartsWith("..", StringComparison.Ordinal) || rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase))
                return null;
            return (rel, full);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? ExtractPath(JsonObject? input)
    {
        if (input is null) return null;
        foreach (var key in new[] { "path", "file_path", "filePath", "target_file", "Path", "TargetFile" })
        {
            if (input.TryGetPropertyValue(key, out var node) && node is JsonValue val && val.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                return s;
        }
        return null;
    }

    private static string? ExtractCommand(JsonObject? input)
    {
        if (input is null) return null;
        foreach (var key in new[] { "command", "CommandLine", "cmd", "script" })
        {
            if (input.TryGetPropertyValue(key, out var node) && node is JsonValue val && val.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                return s;
        }
        return null;
    }

    private static string ExtractCompactOutcome(string? result, bool isError)
    {
        if (string.IsNullOrWhiteSpace(result))
            return isError ? "failed" : "succeeded";

        var candidate = result.Trim();
        // If tool returned JSON wrapper (e.g. {"ExitCode":1,"StdErr":"..."}), pull concise diagnostic text.
        if (candidate.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(candidate);
                var root = doc.RootElement;
                var parts = new List<string>(3);
                if (root.TryGetProperty("ExitCode", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number)
                    parts.Add($"exit {codeEl.GetInt32()}");
                if (root.TryGetProperty("StdErr", out var errEl) && errEl.ValueKind == JsonValueKind.String)
                {
                    var line = FirstDiagnosticLine(errEl.GetString());
                    if (!string.IsNullOrWhiteSpace(line)) parts.Add(line);
                }
                if (parts.Count < 2 && root.TryGetProperty("StdOut", out var outEl) && outEl.ValueKind == JsonValueKind.String)
                {
                    var line = FirstDiagnosticLine(outEl.GetString());
                    if (!string.IsNullOrWhiteSpace(line)) parts.Add(line);
                }
                if (parts.Count > 0)
                    return ClipSingleLine(string.Join(" — ", parts), MaxCommandSummaryChars);
            }
            catch (JsonException) { }
        }

        var diag = FirstDiagnosticLine(candidate);
        return ClipSingleLine(string.IsNullOrWhiteSpace(diag) ? (isError ? "failed" : "succeeded") : diag, MaxCommandSummaryChars);
    }

    private static string? FirstDiagnosticLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Select(static l => l.Trim())
            .Where(static l => l.Length > 0)
            .ToArray();
        if (lines.Length == 0) return null;

        var errorLine = lines.FirstOrDefault(static l =>
            l.Contains("error ", StringComparison.OrdinalIgnoreCase)
            || l.Contains("failed", StringComparison.OrdinalIgnoreCase)
            || l.Contains("exception", StringComparison.OrdinalIgnoreCase)
            || l.Contains("passed!", StringComparison.OrdinalIgnoreCase)
            || l.Contains("total tests:", StringComparison.OrdinalIgnoreCase));
        return errorLine ?? lines[^1];
    }

    private static string ClipSingleLine(string text, int maxChars)
    {
        var single = Regex.Replace(text, @"\s+", " ").Trim();
        return single.Length <= maxChars ? single : single[..maxChars].TrimEnd() + " ...";
    }
}

/// <summary>
/// Phase 1 zero-LLM retrieval lane surfacing the active conversation's live-revalidated working set
/// (recently edited/read files with on-disk change/removal detection, plus latest build/test command
/// outcomes) so follow-up turns do not lose track of active files or recent errors after compaction.
/// </summary>
public sealed class CodingWorkingSetContextLane(
    string workspaceRoot,
    string? conversationId,
    CodingWorkingSetStore store,
    CodingContextEngineOptions options,
    Func<string, bool>? isExcluded = null) : IContextRetrievalLane
{
    private static readonly Regex FollowUpWorkIntentPattern = new(
        @"\b(?:continue|remaining|still|failing|failure|error|errors|test|tests|build|fix|fixed|broken|earlier|previous|last|that\s+file|those\s+files|what\s+we|working\s+on|next\s+step|verify)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public string Name => CodingContextLaneNames.WorkingSet;
    public int Phase => 1;
    public int Order => 7;

    public async Task CollectAsync(ContextLaneExecutionContext context, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return;

        var snapshot = store.TryGetSnapshot(conversationId, workspaceRoot);
        if (snapshot is null)
            return;

        var cleanQuery = ContextQueryAnalyzer.StripSyntheticAnnotations(context.Request.Query);
        var anchors = ContextQueryAnalyzer.ExtractStrictAnchors(cleanQuery);
        var queryTokens = CodingMarkdownCache.Tokenize(cleanQuery)
            .Where(static t => t.Length >= 3 && !WorkingSetGenericTokens.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var workspaceId = CodingWorkspaceScopeId.ForWorkspace(workspaceRoot);
        var maxFileBytes = Math.Max(options.MaxMarkdownFileBytes, options.MaxCodeFileBytes);

        // Live-revalidate every working-set file against disk SHA-256 right now.
        var fileLines = new List<string>(8);
        string? firstSafeRelativePath = null;
        var matchedAnyAnchor = false;
        var matchedAnyQueryToken = false;
        var anyDiskMutationDetected = false;

        foreach (var file in snapshot.Files.Take(8))
        {
            ct.ThrowIfCancellationRequested();
            if (isExcluded?.Invoke(file.RelativePath) == true) continue;
            if (!await PromptEvidence.MayNameAsync(root, file.RelativePath, ct).ConfigureAwait(false)) continue;

            firstSafeRelativePath ??= file.RelativePath;

            var liveSha = CodingMarkdownCache.TryComputeLiveSha256(file.FullPath, maxFileBytes);
            string diskStatus;
            if (liveSha is null && !File.Exists(file.FullPath))
            {
                diskStatus = "REMOVED FROM DISK — do not rely on earlier contents";
                anyDiskMutationDetected = true;
            }
            else if (!string.IsNullOrWhiteSpace(file.ObservedSha256)
                     && !string.IsNullOrWhiteSpace(liveSha)
                     && !string.Equals(file.ObservedSha256, liveSha, StringComparison.OrdinalIgnoreCase))
            {
                diskStatus = "MODIFIED ON DISK SINCE LAST READ — re-read with fs.read_file";
                anyDiskMutationDetected = true;
            }
            else
            {
                diskStatus = file.LastAction;
            }

            var line = $"- {file.RelativePath} ({diskStatus})";
            fileLines.Add(line);

            if (anchors.HasStrictNamedAnchors && ContextQueryAnalyzer.MatchesStrictAnchor(file.RelativePath, anchors))
                matchedAnyAnchor = true;
            if (queryTokens.Any(t => ContextQueryAnalyzer.SpecificTermMatches(file.RelativePath, t)))
                matchedAnyQueryToken = true;
        }

        var commandLines = new List<string>(3);
        foreach (var cmd in snapshot.Commands.Take(3))
        {
            if (PromptEvidence.ContainsCredential(cmd.Command) || PromptEvidence.ContainsCredential(cmd.Summary))
                continue;
            var status = cmd.Failed ? "FAILED" : "OK";
            var displayCmd = cmd.Command.Length <= 110 ? cmd.Command : cmd.Command[..110].TrimEnd() + " ...";
            var line = $"- `{displayCmd}` -> {status}: {cmd.Summary}";
            commandLines.Add(line);

            if (anchors.HasStrictNamedAnchors && ContextQueryAnalyzer.MatchesStrictAnchor(line, anchors))
                matchedAnyAnchor = true;
            if (queryTokens.Any(t => ContextQueryAnalyzer.SpecificTermMatches(line, t)))
                matchedAnyQueryToken = true;
        }

        if (fileLines.Count == 0 && commandLines.Count == 0)
            return;

        // Fail closed on strict literal anchors (e.g. absent nonce or unrelated symbol) and quoted-only queries.
        var hasFollowUpIntent = FollowUpWorkIntentPattern.IsMatch(cleanQuery);
        if (anchors.HasStrictNamedAnchors && !matchedAnyAnchor)
            return;
        if (!matchedAnyQueryToken && !hasFollowUpIntent)
            return;

        var sb = new StringBuilder(384);
        sb.Append(hasFollowUpIntent
            ? "[Session working set — active files and recent build/test work to continue, proceed, fix, or verify]"
            : "[Session working set]");
        if (fileLines.Count > 0)
        {
            sb.Append("\nActive files:");
            foreach (var l in fileLines) sb.Append('\n').Append(l);
        }
        if (commandLines.Count > 0)
        {
            sb.Append("\nRecent commands:");
            foreach (var l in commandLines) sb.Append('\n').Append(l);
        }

        var text = sb.ToString();
        if (PromptEvidence.ContainsCredential(text))
            return;
        if (anchors.HasQuotedOnlyAnchors && !ContextQueryAnalyzer.MatchesAnyQuotedPhrase(text, anchors.QuotedPhrases))
            return;

        var latestUtc = snapshot.Files.Select(static f => f.LastTouchedUtc)
            .Concat(snapshot.Commands.Select(static c => c.ExecutedUtc))
            .DefaultIfEmpty(DateTimeOffset.UtcNow)
            .Max();

        var itemId = $"workset:{conversationId}";
        var sourceId = $"workset-src:{conversationId}";
        var summaryExcerpt = fileLines.Count > 0
            ? $"{fileLines.Count} active file(s)" + (commandLines.Count > 0 ? $", {commandLines.Count} recent command(s)" : "")
            : $"{commandLines.Count} recent command(s)";

        context.Sources.Add(new ContextSource
        {
            Id = sourceId,
            Kind = "working-set",
            Title = $"Session working set ({summaryExcerpt})",
            AccountId = workspaceId,
            RecordId = firstSafeRelativePath ?? string.Empty,
            Uri = firstSafeRelativePath is not null
                ? Path.Combine(root, firstSafeRelativePath.Replace('/', Path.DirectorySeparatorChar))
                : null,
            ObservedAt = latestUtc,
            Excerpt = summaryExcerpt
        });

        var relevance = matchedAnyAnchor || anyDiskMutationDetected ? 0.84 : matchedAnyQueryToken ? 0.76 : 0.64;
        context.Items.Add(new ContextItem
        {
            Id = itemId,
            Kind = "coding-working-set",
            Text = text,
            Relevance = relevance,
            Confidence = 0.88,
            ObservedAt = latestUtc,
            SourceIds = [sourceId],
            Tags =
            [
                ContextPackTrimmer.GroupTagPrefix + "working-set:" + conversationId,
                ContextPackTrimmer.LaneTagPrefix + "working-set"
            ]
        });
    }

    private static readonly HashSet<string> WorkingSetGenericTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "src", "lib", "app", "test", "tests", "file", "files", "read", "edit", "edited", "failed",
        "error", "errors", "build", "run", "code", "work", "working", "active", "recent", "disk"
    };
}
