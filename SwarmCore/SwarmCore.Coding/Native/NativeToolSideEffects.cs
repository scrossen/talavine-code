using System.Text.Json.Nodes;
using SwarmCore.Agent.Catalog;

namespace SwarmCore.Coding.Native;

/// <summary>Receipt classification of native built-in tools, never a permission grant.
/// Unknown and external MCP tools stay unclassified so the host verifies their outcome conservatively.</summary>
internal static class NativeToolSideEffects
{
    public static ToolSideEffect? Claude(string name) => name switch
    {
        "Edit" or "Write" or "MultiEdit" or "NotebookEdit" => ToolSideEffect.WritesLocal,
        "Read" or "Glob" or "Grep" => ToolSideEffect.ReadOnly,
        "Bash" or "PowerShell" => ToolSideEffect.Exec,
        _ when name.StartsWith(ClaudeBridgePrefix, StringComparison.Ordinal) => HostBridge(name[ClaudeBridgePrefix.Length..]),
        _ => null,
    };

    /// <summary>How Claude Code names a tool of SwarmCode's own MCP bridge.</summary>
    public const string ClaudeBridgePrefix = "mcp__" + McpServerLaunch.DefaultServerName + "__";

    /// <summary>How Gemini CLI and Grok Build name a tool of SwarmCode's own MCP bridge (<c>server__tool</c>).</summary>
    public const string DirectBridgePrefix = McpServerLaunch.DefaultServerName + "__";

    /// <summary>Extracts the host-bridge tool name when <paramref name="name"/> uses either bridge prefix.</summary>
    public static bool TryStripHostBridgePrefix(string name, out string bridgeToolName)
    {
        if (name.StartsWith(ClaudeBridgePrefix, StringComparison.Ordinal))
        {
            bridgeToolName = name[ClaudeBridgePrefix.Length..];
            return true;
        }
        if (name.StartsWith(DirectBridgePrefix, StringComparison.Ordinal))
        {
            bridgeToolName = name[DirectBridgePrefix.Length..];
            return true;
        }
        bridgeToolName = string.Empty;
        return false;
    }

    /// <summary>
    /// SwarmCode's own bridge tools (the host's catalog tools under their MCP names). Only the host bridge server is
    /// classified; any other MCP server stays unclassified.
    /// </summary>
    public static ToolSideEffect? HostBridge(string bridgeToolName) => bridgeToolName switch
    {
        BridgeNotebookEdit or "git_switch_branch" => ToolSideEffect.WritesLocal,
        "notebook_read" or "credentials_list" or "schedules_list" or "shell_background_output" or "shell_background_list"
            or "github_pr_status" or "github_pr_for_branch" or "agents_wait" or "agents_status" or "agents_list" => ToolSideEffect.ReadOnly,
        "run_with_secrets" or "shell_background_start" => ToolSideEffect.Exec,
        "git_push" or "github_pr_create" or "github_pr_comment" => ToolSideEffect.ExternalSend,
        _ => null,
    };

    /// <summary>The bridge's notebook edit: a repository file change like Claude's own NotebookEdit.</summary>
    public const string BridgeNotebookEdit = "notebook_edit";

    /// <summary>Codex reports every MCP call under one tool name; the server and tool are in its input.</summary>
    public static ToolSideEffect? Codex(string name, JsonObject? input)
        => name == CodexNativeLaneRunner.McpToolName && IsHostBridgeServer(input) && (string?)input!["tool"] is { } tool
            ? HostBridge(tool)
            : Codex(name);

    /// <summary>True for a Codex MCP call to SwarmCode's bridge whose tool changes repository files.</summary>
    public static bool IsCodexBridgeFileChange(string name, JsonObject? input)
        => name == CodexNativeLaneRunner.McpToolName && IsHostBridgeServer(input) && (string?)input!["tool"] == BridgeNotebookEdit;

    private static bool IsHostBridgeServer(JsonObject? input)
        => input is not null && string.Equals((string?)input["server"], McpServerLaunch.DefaultServerName, StringComparison.Ordinal);

    public static ToolSideEffect? Codex(string name) => name switch
    {
        CodexNativeLaneRunner.FileChangeToolName => ToolSideEffect.WritesLocal,
        CodexNativeLaneRunner.CommandToolName => ToolSideEffect.Exec,
        CodexNativeLaneRunner.WebSearchToolName => ToolSideEffect.ReadOnly,
        _ => null,
    };

    public static ToolSideEffect? Gemini(string name) => name switch
    {
        "write_file" or "replace"
            or "write_to_file" or "replace_file_content" or "multi_replace_file_content" or "sed_file" or "notebook_edit"
            => ToolSideEffect.WritesLocal,
        "read_file" or "read_many_files" or "list_directory" or "glob" or "search_file_content"
            or "view_file" or "list_dir" or "find_by_name" or "grep_search" or "search_web" or "read_url_content"
            => ToolSideEffect.ReadOnly,
        "run_shell_command" or "run_command" => ToolSideEffect.Exec,
        _ when TryStripHostBridgePrefix(name, out var bridgeTool) => HostBridge(bridgeTool),
        _ => null,
    };

    public static ToolSideEffect? Grok(string name, string? kind = null) => name switch
    {
        "write_file" or "edit_file" or "edit" or "create_file" or "apply_patch"
            or "str_replace" or "search_replace" or "delete_file" or "remove_file" or "notebook_edit"
            => ToolSideEffect.WritesLocal,
        "run_terminal_cmd" or "bash" or "shell" or "execute_command" => ToolSideEffect.Exec,
        "read_file" or "list_dir" or "grep" or "glob" or "find_files" or "search_files"
            or "web_search" or "x_search" or "fetch_url" or "read_url"
            => ToolSideEffect.ReadOnly,
        _ when TryStripHostBridgePrefix(name, out var bridgeTool) => HostBridge(bridgeTool),
        _ => kind?.Trim().ToLowerInvariant() switch
        {
            "edit" or "delete" or "write" => ToolSideEffect.WritesLocal,
            "execute" => ToolSideEffect.Exec,
            "read" or "search" => ToolSideEffect.ReadOnly,
            _ => null,
        },
    };
}
