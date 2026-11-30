using System.Diagnostics;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;

namespace SwarmCore.LlmRouting.Services;

public enum CodexImageJobLaunchMode { Enroll, InspectAccount, Generate, EnrollAccount }

/// <summary>A separate, opt-in subscription image job. Ordinary text CLI controls are unchanged.</summary>
public static class CodexImageJobLaunchPolicy
{
    public const string QualifiedVersion = "0.164.0";
    public const string QualifiedExecutableSha256 = "6f267830b029ee25d9339864aa867cd45de9f8fd4c5ea007d2e63c13a0c66d36";
    public const string RemoteControlDisabledEnvironmentVariable = "CODEX_INTERNAL_APP_SERVER_REMOTE_CONTROL_DISABLED";
    private static readonly FrozenSet<string> OperatingSystemVariables = new[] {
        "SystemRoot", "WINDIR", "ProgramData", "ProgramFiles", "ProgramFiles(x86)",
        "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // Each mode starts with these controls. There is no image-enabled generic text lane.
    public static IReadOnlyList<string> DisabledFeatures { get; } = Array.AsReadOnly(new[] {
        "apps", "browser_annotation_api", "browser_use", "browser_use_external", "browser_use_full_cdp_access",
        "computer_use", "hooks", "code_mode", "code_mode_host", "code_mode_only", "shell_tool", "unified_exec",
        "shell_snapshot", "tool_call_mcp_elicitation", "mcp_2026_07_28", "plugins", "remote_plugin", "plugin_sharing",
        "multi_agent", "multi_agent_v2", "multi_agent_v2_dynamic_tools", "standalone_web_search", "view_image",
        "workspace_dependencies", "skill_mcp_dependency_install", "skill_search", "tool_suggest", "in_app_browser",
        "in_app_local_automation", "in_app_chat", "in_app_voice", "in_app_dictation", "in_app_updates",
        "auth_elicitation", "request_permissions_tool", "realtime_conversation", "goals", "memories",
        "external_agent_memory_import", "multi_env_copy_file", "agent_message_board", "unbounded_connection_retries",
        "local_thread_store_compression", "background_paginated_rollout_migration"
    });

    // This file belongs only to a newly enrolled app-owned CLI home. Never merge it into a user's CLI settings.
    public const string Configuration = """
        cli_auth_credentials_store = "file"
        forced_login_method = "chatgpt"
        model_provider = "openai"
        approval_policy = "never"
        sandbox_mode = "read-only"
        web_search = "disabled"
        project_doc_max_bytes = 0
        allow_login_shell = false
        [skills]
        include_instructions = false
        [skills.bundled]
        enabled = false
        [cloud.skills]
        enabled = false
        [orchestrator.mcp]
        enabled = false
        [memories]
        generate_memories = false
        use_memories = false
        dedicated_tools = false
        """;

    public static IReadOnlyList<string> Arguments(CodexImageJobLaunchMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        var args = new List<string>();
        foreach (var feature in DisabledFeatures) { args.Add("--disable"); args.Add(feature); }
        args.Add(mode == CodexImageJobLaunchMode.Generate ? "--enable" : "--disable"); args.Add("image_generation");
        // Canonical inspection must preserve its existing authentication selection. A forced mismatch
        // can sign an account out. Only a newly enrolled controlled home receives these restrictions.
        if (mode != CodexImageJobLaunchMode.InspectAccount)
            args.AddRange(["-c", "forced_login_method=\"chatgpt\"", "-c", "cli_auth_credentials_store=\"file\""]);
        // Pinned loader falls back to cwd and stops project-layer discovery there.
        args.AddRange(["-c", "project_root_markers=[]"]);
        args.AddRange(mode == CodexImageJobLaunchMode.Enroll ? ["login"] : ["app-server", "--stdio", "--strict-config"]);
        return args.AsReadOnly();
    }

    /// <summary>Pure final-launch check. The host separately owns account, profile, lease and count admission.</summary>
    public static void ValidatePreparedLaunch(ProcessStartInfo info, string executable, string home,
        string jobDirectory, CodexImageJobLaunchMode mode, IReadOnlyDictionary<string, string?> admittedEnvironment)
    {
        RequireEnvironment(admittedEnvironment, home, jobDirectory);
        if (info.UseShellExecute || info.Arguments.Length != 0 || !SamePath(info.FileName, executable)
            || !SamePath(info.WorkingDirectory, jobDirectory) || !info.ArgumentList.SequenceEqual(Arguments(mode))
            || info.Environment.Count != admittedEnvironment.Count
            || admittedEnvironment.Any(pair => !info.Environment.TryGetValue(pair.Key, out var actual) || actual != pair.Value)
            || !info.Environment.TryGetValue("CODEX_HOME", out var currentHome) || !SamePath(currentHome, home))
            throw new UnauthorizedAccessException("The image CLI launch changed after admission.");
    }

    /// <summary>Only OS locations and this job's homes survive. No tokens, proxies or provider configuration are inherited.</summary>
    public static IReadOnlyDictionary<string, string?> EnvironmentSnapshot(string home, string jobDirectory,
        IReadOnlyDictionary<string, string?> operatingSystemEnvironment)
    {
        home = Path.GetFullPath(home); jobDirectory = Path.GetFullPath(jobDirectory);
        var result = operatingSystemEnvironment.Where(pair => OperatingSystemVariables.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "CODEX_HOME" }) result[name] = home;
        foreach (var name in new[] { "TEMP", "TMP", "TMPDIR" }) result[name] = Path.Combine(jobDirectory, "tmp");
        result[RemoteControlDisabledEnvironmentVariable] = "1";
        result["LANG"] = "C.UTF-8";
        return result.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static void RequireEnvironment(IReadOnlyDictionary<string, string?> environment, string home, string directory)
    {
        var rebuilt = EnvironmentSnapshot(home, directory, environment);
        if (rebuilt.Count != environment.Count || rebuilt.Any(pair => !environment.TryGetValue(pair.Key, out var value) || value != pair.Value))
            throw new UnauthorizedAccessException("The image CLI environment is not the exact bounded owned-home environment.");
    }

    public static string ConfigurationSha256 => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Configuration)));

    private static bool SamePath(string? left, string? right) => left is not null && right is not null
        && Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Equals(Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
