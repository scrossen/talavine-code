using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Security;
using SwarmCore.Agent.InstructionChat;
using SwarmCore.Coding.Procedures;
using SwarmCore.Coding.Secrets;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Crystals;

/// <summary>
/// Workspace confinement, reparse-point blocking, and Zero-Secret validation helpers shared across
/// <see cref="MarkdownCrystalCompiler"/>, <see cref="MarkdownCrystalRunner"/>, and <see cref="IMarkdownCrystalStore"/>.
/// </summary>
public static partial class MarkdownCrystalSecurity
{
    private const string SecretSentinel = "__SWARMCORE_MD_CRYSTAL_SECRET_SENTINEL__";

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    public static bool TryResolveConfinedPath(
        string repositoryRoot,
        string candidatePath,
        IReadOnlyList<string>? protectedPaths,
        out string physicalPath,
        out string relativePath,
        out string? error,
        bool allowRootItself = false)
    {
        physicalPath = string.Empty;
        relativePath = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(repositoryRoot))
        {
            error = "Repository root is required.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            error = "A workspace file path is required.";
            return false;
        }

        string logicalRoot;
        string physicalRoot;
        try
        {
            logicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
            if (!Directory.Exists(logicalRoot))
            {
                error = $"Repository root does not exist: '{repositoryRoot}'.";
                return false;
            }
            physicalRoot = Path.TrimEndingDirectorySeparator(
                SandboxPathResolver.CanonicalPath(SandboxPathResolver.ResolvePhysicalPath(logicalRoot)));
        }
        catch (Exception ex)
        {
            error = $"Failed to resolve repository root: {ex.Message}";
            return false;
        }

        if (candidatePath.IndexOf('\0') >= 0)
        {
            error = "Path contains NUL byte.";
            return false;
        }

        // Reject NTFS Alternate Data Streams (any ':' after optional Windows drive-letter prefix)
        // and reject any path segment ending with a trailing dot or trailing whitespace (e.g. '.git.', '.env ').
        var rawScan = candidatePath;
        if (rawScan.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            rawScan = rawScan[8..];
        else if (rawScan.StartsWith(@"\\?\", StringComparison.Ordinal))
            rawScan = rawScan[4..];

        var drivePrefixLen = rawScan.Length >= 2 && char.IsAsciiLetter(rawScan[0]) && rawScan[1] == ':' ? 2 : 0;
        if (rawScan.IndexOf(':', drivePrefixLen) >= 0)
        {
            error = $"Path '{candidatePath}' contains a disallowed colon or NTFS alternate data stream.";
            return false;
        }

        foreach (var rawSeg in rawScan[drivePrefixLen..].Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawSeg is "." or "..")
                continue;
            if (string.IsNullOrWhiteSpace(rawSeg) || rawSeg.EndsWith('.') || char.IsWhiteSpace(rawSeg[^1]))
            {
                error = $"Path '{candidatePath}' contains a segment with a disallowed trailing dot or whitespace.";
                return false;
            }
        }

        var trimmed = candidatePath.Trim();

        string relNormalized;
        string logicalTarget;

        if (Path.IsPathRooted(trimmed))
        {
            try
            {
                logicalTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
            }
            catch (Exception ex)
            {
                error = $"Invalid path '{candidatePath}': {ex.Message}";
                return false;
            }

            if (IsUnderOrEqual(logicalTarget, logicalRoot, allowRootItself))
            {
                relNormalized = string.Equals(logicalTarget, logicalRoot, PathComparison)
                    ? "."
                    : Path.GetRelativePath(logicalRoot, logicalTarget).Replace('\\', '/');
            }
            else if (IsUnderOrEqual(logicalTarget, physicalRoot, allowRootItself))
            {
                relNormalized = string.Equals(logicalTarget, physicalRoot, PathComparison)
                    ? "."
                    : Path.GetRelativePath(physicalRoot, logicalTarget).Replace('\\', '/');
                logicalTarget = relNormalized == "."
                    ? logicalRoot
                    : Path.Combine(logicalRoot, relNormalized.Replace('/', Path.DirectorySeparatorChar));
            }
            else
            {
                error = $"Path '{candidatePath}' escapes the repository root.";
                return false;
            }
        }
        else
        {
            var slashNormalized = trimmed.Replace('\\', '/');
            while (slashNormalized.StartsWith("./", StringComparison.Ordinal))
                slashNormalized = slashNormalized[2..];
            slashNormalized = slashNormalized.TrimEnd('/');

            if (slashNormalized.Length == 0 || slashNormalized == ".")
            {
                if (!allowRootItself)
                {
                    error = "Path must target a file or subdirectory inside the repository.";
                    return false;
                }
                relNormalized = ".";
                logicalTarget = logicalRoot;
            }
            else
            {
                if (slashNormalized.StartsWith('/') || Path.IsPathRooted(slashNormalized))
                {
                    error = $"Path '{candidatePath}' must stay inside the repository root.";
                    return false;
                }
                var segments = slashNormalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Any(static s => s == ".." || s == "."))
                {
                    error = $"Path '{candidatePath}' contains disallowed traversal segments.";
                    return false;
                }
                relNormalized = string.Join('/', segments);
                try
                {
                    logicalTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(logicalRoot, relNormalized)));
                }
                catch (Exception ex)
                {
                    error = $"Invalid path '{candidatePath}': {ex.Message}";
                    return false;
                }
                if (!IsUnderOrEqual(logicalTarget, logicalRoot, allowRootItself))
                {
                    error = $"Path '{candidatePath}' escapes the repository root.";
                    return false;
                }
            }
        }

        // Reject reparse points (symlinks / junctions) on EVERY intermediate component inside the repo and on the target itself.
        if (relNormalized != ".")
        {
            var segments = relNormalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var walk = logicalRoot;
            foreach (var seg in segments)
            {
                walk = Path.Combine(walk, seg);
                if (CodingCrystalPathSecurity.IsExistingReparsePoint(walk))
                {
                    error = $"Reparse point / symlink is not allowed in path '{relNormalized}'.";
                    return false;
                }
            }
        }

        string resolvedPhysical;
        try
        {
            resolvedPhysical = Path.TrimEndingDirectorySeparator(
                SandboxPathResolver.CanonicalPath(SandboxPathResolver.ResolvePhysicalPath(logicalTarget)));
        }
        catch (Exception ex)
        {
            error = $"Failed to resolve physical path for '{candidatePath}': {ex.Message}";
            return false;
        }

        if (!IsUnderOrEqual(resolvedPhysical, physicalRoot, allowRootItself))
        {
            error = $"Resolved path for '{candidatePath}' escapes the repository root.";
            return false;
        }

        var canonicalRelative = string.Equals(resolvedPhysical, physicalRoot, PathComparison)
            ? "."
            : Path.GetRelativePath(physicalRoot, resolvedPhysical).Replace('\\', '/');

        if (canonicalRelative != ".")
        {
            if (CodingCrystalPathSecurity.IsExistingReparsePoint(resolvedPhysical))
            {
                error = $"Reparse point / symlink is not allowed at '{canonicalRelative}'.";
                return false;
            }

            if (CodingCrystalPathSecurity.IsBlockedPath(relNormalized, resolvedPhysical, protectedPaths)
                || CodingCrystalPathSecurity.IsBlockedPath(canonicalRelative, resolvedPhysical, protectedPaths))
            {
                error = $"Path '{canonicalRelative}' is blocked or protected.";
                return false;
            }
        }

        physicalPath = resolvedPhysical;
        relativePath = canonicalRelative;
        return true;
    }

    private static bool IsUnderOrEqual(string target, string root, bool allowEqual)
    {
        if (string.Equals(target, root, PathComparison))
            return allowEqual;
        return target.StartsWith(root + Path.DirectorySeparatorChar, PathComparison);
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant)]
    private static partial Regex JwtTokenRegex();

    [GeneratedRegex(
        @"(?<![A-Za-z0-9])[A-Za-z0-9_]*_(?:PASSWORD|PASSWD|PWD|SECRET|TOKEN|API_KEY|ACCESS_KEY|PRIVATE_KEY|CLIENT_SECRET)\s*[:=]\s*(?:""(?<dq>[^""\r\n]+)""|'(?<sq>[^'\r\n]+)'|(?<bare>[^\s,;]+))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrefixedEnvCredentialRegex();

    [GeneratedRegex(@"^(?:<[^<>]{1,64}>|\{\{[^}]{1,64}\}\}|\$[A-Za-z_][A-Za-z0-9_]*|\$\{[A-Za-z_][A-Za-z0-9_]*\}|%[A-Za-z_][A-Za-z0-9_]*%|\.{2,}|…|\*{2,}|x{3,})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderSecretRegex();

    private static readonly HashSet<string> PlaceholderSecretLiterals = new(StringComparer.OrdinalIgnoreCase)
    {
        "tbd", "n/a", "na", "none", "null", "redacted", "[redacted]", "placeholder", "example", "changeme", "your-key", "your-token", "your-secret", "your-password",
    };

    /// <summary>Returns true when <paramref name="value"/> matches any credential or secret pattern.</summary>
    public static bool ContainsSecret(string? value)
        => DescribeSecret(value) is not null;

    /// <summary>Scrubs all detected credential literals, vendor tokens, and JWTs from output text.</summary>
    public static string ScrubOutput(string? value, string marker = "[redacted]")
    {
        if (string.IsNullOrEmpty(value)) return value ?? string.Empty;
        var scrubbed = CredentialPatterns.Scrub(value, marker);
        var shapeRedacted = SecretMessageScrubber.Redact(scrubbed, SecretScrubOptions.Governed);
        if (shapeRedacted.Changed)
            scrubbed = shapeRedacted.Text;
        scrubbed = JwtTokenRegex().Replace(scrubbed, marker);
        scrubbed = PrefixedEnvCredentialRegex().Replace(scrubbed, m =>
        {
            var rawVal = m.Groups["dq"].Success ? m.Groups["dq"].Value
                : m.Groups["sq"].Success ? m.Groups["sq"].Value
                : m.Groups["bare"].Value;
            if (!IsNonPlaceholderSecretValue(rawVal)) return m.Value;
            var sepIdx = m.Value.IndexOfAny(['=', ':']);
            return sepIdx >= 0 ? m.Value[..(sepIdx + 1)] + marker : marker;
        });
        return scrubbed;
    }

    [GeneratedRegex(@"\{\{\s*secret\s*:\s*[A-Za-z0-9_.:<>-]+\s*\}\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretReferenceTemplateRegex();

    [GeneratedRegex(@"\bAuthorization\s*:\s*(?:Bearer|Basic)\s+(?:base64\([^)\r\n]*<[A-Za-z0-9_.-]+>[^)\r\n]*\)|<[A-Za-z0-9_.-]+>)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DocAuthHeaderPlaceholderRegex();

    private static string BlankSecretReferenceTemplates(string value)
    {
        var s = SecretReferenceTemplateRegex().Replace(CredentialPatterns.BlankSecretReferences(value), string.Empty);
        return DocAuthHeaderPlaceholderRegex().Replace(s, string.Empty);
    }

    /// <summary>Describes the detected secret category, or returns null when clean.</summary>
    public static string? DescribeSecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var blanked = BlankSecretReferenceTemplates(value);
        var described = CredentialPatterns.Describe(blanked);
        if (described is not null) return described;
        if (!string.Equals(CredentialPatterns.Scrub(blanked, SecretSentinel), blanked, StringComparison.Ordinal))
            return "credential literal";

        if (JwtTokenRegex().IsMatch(blanked))
            return "JWT token";

        var shapeDetected = CredentialShapeDetector.Detect(blanked);
        if (shapeDetected.Count > 0)
            return $"credential ({shapeDetected[0].Name})";

        var scrubbed = SecretMessageScrubber.Redact(blanked, SecretScrubOptions.Governed);
        if (scrubbed.CredentialsDetected)
            return "credential literal";

        foreach (Match m in PrefixedEnvCredentialRegex().Matches(blanked))
        {
            var rawVal = m.Groups["dq"].Success ? m.Groups["dq"].Value
                : m.Groups["sq"].Success ? m.Groups["sq"].Value
                : m.Groups["bare"].Value;
            if (IsNonPlaceholderSecretValue(rawVal))
                return "prefixed credential assignment";
        }

        return null;
    }

    private static bool IsCredentialTableKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        var trimmed = key.Trim();
        // Bare "API" or "... API" headers in documentation tables name an API surface rather than a secret key.
        if (trimmed.Equals("api", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(" api", StringComparison.OrdinalIgnoreCase))
            return false;
        return CredentialPatterns.IsCredentialProperty(trimmed);
    }

    private static bool IsNonPlaceholderSecretValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var blanked = CredentialPatterns.BlankSecretReferences(value).Trim();
        if (blanked.Length == 0) return false;
        // Strip surrounding backticks or quotes used in Markdown tables/prose.
        blanked = blanked.Trim('`', '"', '\'').Trim();
        if (blanked.Length == 0) return false;
        if (blanked.Contains("://", StringComparison.Ordinal)) return false;
        if (MarkdownCrystalCompiler.MarkdownLinkRegex().IsMatch(blanked)) return false;
        if (PlaceholderSecretLiterals.Contains(blanked)) return false;
        if (PlaceholderSecretRegex().IsMatch(blanked)) return false;
        return true;
    }

    /// <summary>Scans every extracted text, data, check, step, and frontmatter field of a compiled Crystal for secrets.</summary>
    public static bool TryFindSecret(
        MarkdownCrystalDocument doc,
        out string location,
        out string reason,
        IReadOnlyDictionary<string, string>? frontmatterValues = null)
    {
        location = string.Empty;
        reason = string.Empty;

        static bool Check(string? text, string loc, out string foundLoc, out string foundReason)
        {
            var r = DescribeSecret(text);
            if (r is not null)
            {
                foundLoc = loc;
                foundReason = r;
                return true;
            }
            foundLoc = string.Empty;
            foundReason = string.Empty;
            return false;
        }

        if (Check(doc.Name, "name", out location, out reason)) return true;
        if (Check(doc.Description, "description", out location, out reason)) return true;
        if (Check(doc.Source.File, "source.file", out location, out reason)) return true;

        for (var i = 0; i < doc.Triggers.Count; i++)
        {
            if (Check(doc.Triggers[i], $"triggers[{i}]", out location, out reason)) return true;
        }

        if (frontmatterValues is not null)
        {
            foreach (var (k, v) in frontmatterValues)
            {
                if (Check(k, $"frontmatter.{k}", out location, out reason)) return true;
                if (Check(v, $"frontmatter.{k}", out location, out reason)) return true;
                if (CredentialPatterns.IsCredentialProperty(k) && !string.IsNullOrWhiteSpace(CredentialPatterns.BlankSecretReferences(v)))
                {
                    location = $"frontmatter.{k}";
                    reason = "credential frontmatter property";
                    return true;
                }
            }
        }

        foreach (var (k, spec) in doc.Inputs)
        {
            if (Check(k, $"inputs.{k}", out location, out reason)) return true;
            if (Check(spec.Description, $"inputs.{k}.description", out location, out reason)) return true;
            if (Check(spec.DefaultValue, $"inputs.{k}.defaultValue", out location, out reason)) return true;
            if (spec.Choices is not null)
            {
                for (var i = 0; i < spec.Choices.Count; i++)
                {
                    if (Check(spec.Choices[i], $"inputs.{k}.choices[{i}]", out location, out reason)) return true;
                }
            }
        }

        for (var i = 0; i < doc.Checks.Count; i++)
        {
            var chk = doc.Checks[i];
            if (Check(chk.FileExists, $"checks[{i}].fileExists", out location, out reason)) return true;
            if (Check(chk.DirExists, $"checks[{i}].dirExists", out location, out reason)) return true;
            if (Check(chk.EnvSet, $"checks[{i}].envSet", out location, out reason)) return true;
        }

        if (Check(doc.Data.Title, "data.title", out location, out reason)) return true;
        for (var i = 0; i < doc.Data.Sections.Count; i++)
        {
            var sec = doc.Data.Sections[i];
            if (Check(sec.Heading, $"data.sections[{i}].heading", out location, out reason)) return true;
            for (var j = 0; j < sec.Items.Count; j++)
            {
                if (Check(sec.Items[j], $"data.sections[{i}].items[{j}]", out location, out reason)) return true;
            }
        }

        for (var i = 0; i < doc.Data.Tables.Count; i++)
        {
            var tbl = doc.Data.Tables[i];
            if (Check(tbl.Heading, $"data.tables[{i}].heading", out location, out reason)) return true;
            for (var h = 0; h < tbl.Headers.Count; h++)
            {
                if (Check(tbl.Headers[h], $"data.tables[{i}].headers[{h}]", out location, out reason)) return true;
            }
            if (tbl.KeyValueRows is not null)
            {
                foreach (var (k, v) in tbl.KeyValueRows)
                {
                    if (Check(k, $"data.tables[{i}].keyValueRows[{k}]", out location, out reason)) return true;
                    if (Check(v, $"data.tables[{i}].keyValueRows[{k}]", out location, out reason)) return true;
                    if (IsCredentialTableKey(k) && IsNonPlaceholderSecretValue(v))
                    {
                        location = $"data.tables[{i}].keyValueRows[{k}]";
                        reason = "credential table value";
                        return true;
                    }
                }
            }
            if (tbl.Rows is not null)
            {
                for (var r = 0; r < tbl.Rows.Count; r++)
                {
                    var row = tbl.Rows[r];
                    foreach (var (k, v) in row)
                    {
                        if (Check(k, $"data.tables[{i}].rows[{r}].{k}", out location, out reason)) return true;
                        if (Check(v, $"data.tables[{i}].rows[{r}].{k}", out location, out reason)) return true;
                        if (IsCredentialTableKey(k) && IsNonPlaceholderSecretValue(v))
                        {
                            location = $"data.tables[{i}].rows[{r}].{k}";
                            reason = "credential table column";
                            return true;
                        }
                    }
                    // Also check original table headers mapped by slug key in case header text contains credential keywords.
                    for (var h = 0; h < tbl.Headers.Count; h++)
                    {
                        if (!IsCredentialTableKey(tbl.Headers[h])) continue;
                        var colKey = MarkdownCrystalCompiler.SlugKey(tbl.Headers[h], $"col_{h + 1}");
                        if (row.TryGetValue(colKey, out var cellVal) && IsNonPlaceholderSecretValue(cellVal))
                        {
                            location = $"data.tables[{i}].rows[{r}].{colKey}";
                            reason = "credential table column";
                            return true;
                        }
                    }
                }
            }
        }

        for (var i = 0; i < doc.Data.Links.Count; i++)
        {
            var link = doc.Data.Links[i];
            if (Check(link.Label, $"data.links[{i}].label", out location, out reason)) return true;
            if (Check(link.Path, $"data.links[{i}].path", out location, out reason)) return true;
            if (Check(link.Section, $"data.links[{i}].section", out location, out reason)) return true;
        }

        if (doc.Data.JsonBlocks is not null)
        {
            foreach (var (k, v) in doc.Data.JsonBlocks)
            {
                if (Check(k, $"data.jsonBlocks.{k}", out location, out reason)) return true;
                if (Check(v, $"data.jsonBlocks.{k}", out location, out reason)) return true;
            }
        }

        if (doc.Data.YamlBlocks is not null)
        {
            foreach (var (blockKey, map) in doc.Data.YamlBlocks)
            {
                foreach (var (k, v) in map)
                {
                    if (Check(k, $"data.yamlBlocks.{blockKey}.{k}", out location, out reason)) return true;
                    if (Check(v, $"data.yamlBlocks.{blockKey}.{k}", out location, out reason)) return true;
                    if (CredentialPatterns.IsCredentialProperty(k) && !string.IsNullOrWhiteSpace(CredentialPatterns.BlankSecretReferences(v)))
                    {
                        location = $"data.yamlBlocks.{blockKey}.{k}";
                        reason = "credential YAML property";
                        return true;
                    }
                }
            }
        }

        for (var i = 0; i < doc.Steps.Count; i++)
        {
            var step = doc.Steps[i];
            if (Check(step.Command, $"steps[{i}].command", out location, out reason)) return true;
            if (Check(step.Path, $"steps[{i}].path", out location, out reason)) return true;
            if (step.Arguments is { Count: > 0 })
            {
                for (var j = 0; j < step.Arguments.Count; j++)
                {
                    if (Check(step.Arguments[j], $"steps[{i}].arguments[{j}]", out location, out reason)) return true;
                }
                if (CredentialPatterns.CredentialArgumentValues(step.Arguments).Count > 0)
                {
                    location = $"steps[{i}].arguments";
                    reason = "credential CLI argument";
                    return true;
                }
            }
        }

        return false;
    }
}

/// <summary>
/// Pure C#, zero-LLM deterministic compiler that transforms a workspace Markdown file (<c>.md</c>/<c>.markdown</c>)
/// into a validated, zero-secret <see cref="MarkdownCrystalDocument"/>.
/// </summary>
public static partial class MarkdownCrystalCompiler
{
    public const long MaxMarkdownBytes = 2L * 1024 * 1024; // 2 MiB

    private static readonly HashSet<string> ShellLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "bash", "sh", "shell", "zsh", "pwsh", "powershell",
    };

    private static readonly HashSet<string> MutatingCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "rm", "mv", "cp", "mkdir", "rmdir", "touch", "chmod", "chown", "tee", "dd", "ln", "install", "sed", "patch",
        "del", "erase", "copy", "xcopy", "robocopy", "move", "ren", "rename", "rd", "md",
        "remove-item", "new-item", "set-content", "add-content", "out-file", "copy-item", "move-item",
    };

    private static readonly HashSet<string> MutatingGitSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "add", "commit", "push", "pull", "merge", "rebase", "reset", "checkout", "switch",
        "restore", "rm", "mv", "clean", "stash", "cherry-pick", "revert", "am", "apply",
        "submodule", "worktree", "filter-branch", "gc", "prune", "config", "remote",
        "tag", "branch", "notes", "replace",
    };

    private static readonly HashSet<string> GitOptionsTakingValue = new(StringComparer.Ordinal)
    {
        "-C", "-c", "--git-dir", "--work-tree", "--namespace", "--super-prefix", "--config-env", "--exec-path",
    };

    internal static string? FindGitSubcommand(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i].Trim();
            if (arg.Length == 0) continue;
            if (GitOptionsTakingValue.Contains(arg))
            {
                i++; // skip option value
                continue;
            }
            if (arg.StartsWith('-')) continue;
            return arg;
        }
        return null;
    }

    internal static bool IsMutatingGitSubcommand(string subcommand)
        => !string.IsNullOrWhiteSpace(subcommand) && MutatingGitSubcommands.Contains(subcommand);

    private static readonly HashSet<string> PackageManagerCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "npm", "pnpm", "yarn", "pip", "pip3", "dotnet", "cargo", "brew", "winget",
    };

    private static readonly HashSet<string> MutatingPackageSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "install", "add", "publish", "uninstall", "remove", "update", "push", "upgrade",
    };

    [GeneratedRegex(@"^---\r?\n([\s\S]*?)\r?\n---(?:\r?\n|$)", RegexOptions.CultureInvariant)]
    private static partial Regex FrontmatterRegex();

    [GeneratedRegex(@"^(`{3,}|~{3,})\s*([A-Za-z0-9_-]*)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex FenceStartRegex();

    [GeneratedRegex(@"^(#{1,6})\s+(.+?)\s*#*\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^:?-{2,}:?$", RegexOptions.CultureInvariant)]
    private static partial Regex TableSeparatorCellRegex();

    [GeneratedRegex(@"^(?:[-*+]|\d+\.)\s+(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"\[([^\]\r\n]+)\]\(([^)\r\n]+)\)", RegexOptions.CultureInvariant)]
    internal static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"`([^`\r\n]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.-]*:", RegexOptions.CultureInvariant)]
    private static partial Regex UriSchemeRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvNameRegex();

    [GeneratedRegex(@"(?:path|file|dir|folder|module|target|src|script|config|output|dest|destination|input|artifact)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PathHintRegex();

    [GeneratedRegex(@"<([A-Za-z_][A-Za-z0-9_-]{0,63})>", RegexOptions.CultureInvariant)]
    private static partial Regex AnglePlaceholderRegex();

    [GeneratedRegex(@"\{\{\s*(?:inputs\.)?([A-Za-z_][A-Za-z0-9_-]{0,63})\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex MustachePlaceholderRegex();

    [GeneratedRegex(@"^([A-Za-z_][A-Za-z0-9_-]*)\s*:\s*(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex YamlKeyValueRegex();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{1,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidSlugRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRunRegex();

    /// <summary>
    /// Deterministically compiles a workspace-confined Markdown file into a <see cref="MarkdownCrystalDocument"/>
    /// with zero LLM calls, strict path/reparse-point confinement, and Zero-Secret validation.
    /// </summary>
    public static MarkdownCrystalDocument CompileFile(
        string repositoryRoot,
        string markdownFilePath,
        string? explicitName = null,
        IReadOnlyList<string>? protectedPaths = null)
    {
        if (!MarkdownCrystalSecurity.TryResolveConfinedPath(
                repositoryRoot, markdownFilePath, protectedPaths,
                out var physicalPath, out var relPath, out var resolveError))
        {
            throw new UnauthorizedAccessException(resolveError ?? $"Path '{markdownFilePath}' is outside the repository or blocked.");
        }

        var ext = Path.GetExtension(physicalPath);
        if (!ext.Equals(".md", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".markdown", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Markdown Crystal source must have a .md or .markdown extension: '{relPath}'.", nameof(markdownFilePath));
        }

        if (!File.Exists(physicalPath))
            throw new FileNotFoundException($"Markdown file not found: '{relPath}'.", physicalPath);

        if (CodingCrystalPathSecurity.IsExistingReparsePoint(physicalPath))
            throw new UnauthorizedAccessException($"Reparse point / symlink is not allowed: '{relPath}'.");

        var fileInfo = new FileInfo(physicalPath);
        if (fileInfo.Length > MaxMarkdownBytes)
            throw new InvalidOperationException($"Markdown file '{relPath}' ({fileInfo.Length} bytes) exceeds maximum allowed size of {MaxMarkdownBytes} bytes.");

        var rawBytes = File.ReadAllBytes(physicalPath);
        if (Array.IndexOf(rawBytes, (byte)0) >= 0)
            throw new InvalidOperationException($"Markdown file '{relPath}' appears to be binary (contains NUL bytes).");

        var sourceLastWriteUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(physicalPath), TimeSpan.Zero);
        var sha256 = Convert.ToHexString(SHA256.HashData(rawBytes)).ToLowerInvariant();
        var markdownText = Encoding.UTF8.GetString(rawBytes);
        if (markdownText.Length > 0 && markdownText[0] == '\uFEFF')
            markdownText = markdownText[1..];

        var source = new MarkdownCrystalSource(
            File: relPath,
            Sha256: sha256,
            SourceLastWriteUtc: sourceLastWriteUtc,
            CompiledUtc: DateTimeOffset.UtcNow,
            SourceByteLength: rawBytes.Length);

        var (frontmatter, frontmatterScalars, body) = ExtractFrontmatter(markdownText);
        var mdDir = Path.GetDirectoryName(relPath)?.Replace('\\', '/') ?? string.Empty;
        var parsed = ParseMarkdownStructure(body, mdDir);

        // Slug derivation: explicitName -> frontmatter.name -> repo-relative path without extension.
        var relWithoutExt = StripExtension(relPath);
        var pathFallbackSlug = SlugifyName(relWithoutExt, "compiled-crystal");
        string name;
        if (!string.IsNullOrWhiteSpace(explicitName))
            name = SlugifyName(explicitName, pathFallbackSlug);
        else if (TryGetFrontmatterString(frontmatter, "name", out var fmName))
            name = SlugifyName(fmName, pathFallbackSlug);
        else
            name = pathFallbackSlug;

        var description = TryGetFrontmatterString(frontmatter, "description", out var fmDesc)
            ? fmDesc.Trim()
            : (!string.IsNullOrWhiteSpace(parsed.FirstParagraph)
                ? parsed.FirstParagraph.Trim()
                : (!string.IsNullOrWhiteSpace(parsed.FirstHeading)
                    ? parsed.FirstHeading.Trim()
                    : $"Compiled from {relPath}"));

        var fileStem = Path.GetFileNameWithoutExtension(relPath);
        var triggers = BuildTriggers(frontmatter, parsed.FirstHeading, name, fileStem);

        // Extract tables (2-col key-value maps and N-col row lists)
        var tables = new List<MarkdownCrystalTable>();
        var usedTableKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tbl in parsed.Tables)
        {
            var baseKey = SlugKey(tbl.Heading, "table");
            var key = AllocateUniqueKey(usedTableKeys, baseKey);
            if (tbl.Headers.Count == 2)
            {
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var row in tbl.Rows)
                {
                    if (row.Count >= 2 && row[0].Length > 0)
                        map[row[0]] = row[1];
                }
                tables.Add(new MarkdownCrystalTable(key, tbl.Heading, tbl.Headers, KeyValueRows: map));
            }
            else
            {
                var colKeys = tbl.Headers.Select((h, idx) => SlugKey(h, $"col_{idx + 1}")).ToArray();
                var rowList = new List<IReadOnlyDictionary<string, string>>(tbl.Rows.Count);
                foreach (var row in tbl.Rows)
                {
                    var obj = new Dictionary<string, string>(StringComparer.Ordinal);
                    for (var c = 0; c < colKeys.Length; c++)
                        obj[colKeys[c]] = c < row.Count ? row[c] : string.Empty;
                    rowList.Add(obj);
                }
                tables.Add(new MarkdownCrystalTable(key, tbl.Heading, tbl.Headers, Rows: rowList));
            }
        }

        // Extract JSON / YAML fenced data blocks
        Dictionary<string, string>? jsonBlocks = null;
        Dictionary<string, IReadOnlyDictionary<string, string>>? yamlBlocks = null;
        var usedJsonKeys = new HashSet<string>(StringComparer.Ordinal);
        var usedYamlKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var blk in parsed.FencedBlocks)
        {
            if (blk.Lang.Equals("json", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var docJson = JsonDocument.Parse(blk.Content);
                    jsonBlocks ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    var key = AllocateUniqueKey(usedJsonKeys, SlugKey(blk.Heading, "json_data"));
                    jsonBlocks[key] = JsonSerializer.Serialize(docJson.RootElement);
                }
                catch (JsonException)
                {
                    // Ignore illustrative/non-strict JSON blocks.
                }
            }
            else if (blk.Lang.Equals("yaml", StringComparison.OrdinalIgnoreCase)
                     || blk.Lang.Equals("yml", StringComparison.OrdinalIgnoreCase))
            {
                var (_, scalars) = ParseSimpleYaml(blk.Content);
                if (scalars.Count > 0)
                {
                    yamlBlocks ??= new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
                    var key = AllocateUniqueKey(usedYamlKeys, SlugKey(blk.Heading, "yaml_data"));
                    yamlBlocks[key] = scalars;
                }
            }
        }

        // Extract workspace-verified fileExists / dirExists / envSet checks from prose + table text + frontmatter
        var checks = ExtractChecks(parsed.ProseText, repositoryRoot, protectedPaths, frontmatter);

        // Merge workspace-verified inline path references into links (preserving dedup)
        var mergedLinks = new List<MarkdownCrystalLink>(parsed.Links);
        var seenLinkPaths = new HashSet<string>(
            mergedLinks.Select(static l => l.Path),
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var chk in checks)
        {
            var p = chk.FileExists ?? chk.DirExists;
            if (!string.IsNullOrWhiteSpace(p) && seenLinkPaths.Add(p))
            {
                mergedLinks.Add(new MarkdownCrystalLink(Path.GetFileName(p), p, "Inline reference"));
            }
        }

        // Extract procedural steps from fenced shell blocks
        var shellBlocks = parsed.FencedBlocks
            .Where(static b => ShellLanguages.Contains(b.Lang))
            .ToList();
        var (steps, stepInputs, detectedWrites) = CompileShellBlocksToSteps(shellBlocks);

        string kind;
        IReadOnlyDictionary<string, MarkdownCrystalInputSpec> inputs;
        bool writes;
        bool confirm;

        if (steps.Count > 0)
        {
            kind = MarkdownCrystalKinds.Steps;
            inputs = stepInputs;
            writes = TryGetFrontmatterBool(frontmatter, "writes", out var fmWrites) && fmWrites || detectedWrites;
            confirm = TryGetFrontmatterBool(frontmatter, "confirm", out var fmConfirm) && fmConfirm;
        }
        else if (tables.Count > 0 || parsed.Sections.Count > 0 || mergedLinks.Count > 0
            || jsonBlocks is { Count: > 0 } || yamlBlocks is { Count: > 0 })
        {
            kind = MarkdownCrystalKinds.Knowledge;
            inputs = new Dictionary<string, MarkdownCrystalInputSpec>(StringComparer.Ordinal)
            {
                ["query"] = new("string", Required: false, Description: "Keyword search across tables, sections, and links."),
                ["section"] = new("string", Required: false, Description: "Filter by section id or heading."),
                ["verifyLinks"] = new("boolean", Required: false, Description: "Verify every extracted local link exists on disk."),
            };
            writes = false;
            confirm = false;
        }
        else
        {
            throw new InvalidOperationException($"Markdown file '{relPath}' has no extractable sections, tables, links, structured data, or executable shell blocks.");
        }

        var data = new MarkdownCrystalData(
            Title: !string.IsNullOrWhiteSpace(parsed.FirstHeading) ? parsed.FirstHeading : fileStem,
            SourceFile: relPath,
            Sections: parsed.Sections,
            Tables: tables,
            Links: mergedLinks,
            JsonBlocks: jsonBlocks,
            YamlBlocks: yamlBlocks);

        var crystal = new MarkdownCrystalDocument
        {
            Crystal = MarkdownCrystalKinds.SchemaVersion,
            Name = name,
            Description = description,
            Kind = kind,
            Source = source,
            Triggers = triggers,
            Inputs = inputs,
            Checks = checks,
            Data = data,
            Steps = steps,
            Writes = writes,
            Confirm = confirm,
        };

        // Strict Zero-Secret scan over all extracted text, data, steps, and frontmatter.
        if (MarkdownCrystalSecurity.TryFindSecret(crystal, out var secretLoc, out var secretReason, frontmatterScalars))
        {
            throw new InvalidOperationException(
                $"Secret detected in '{relPath}' at {secretLoc} ({secretReason}). Markdown Crystals must never embed credentials or secrets.");
        }

        return crystal;
    }

    public static string SlugifyName(string? raw, string fallback = "compiled-crystal")
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var sb = new StringBuilder(Math.Min(raw.Length, 64));
        var lastDash = false;
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash && sb.Length > 0)
            {
                sb.Append('-');
                lastDash = true;
            }
            if (sb.Length >= 64) break;
        }
        var slug = sb.ToString().Trim('-');
        if (slug.Length == 1)
            slug = $"md-{slug}";
        return ValidSlugRegex().IsMatch(slug) ? slug : fallback;
    }

    public static string SlugKey(string? raw, string fallback = "data")
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var sb = new StringBuilder(Math.Min(raw.Length, 48));
        var lastUnderscore = false;
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                sb.Append(ch);
                lastUnderscore = false;
            }
            else if (!lastUnderscore && sb.Length > 0)
            {
                sb.Append('_');
                lastUnderscore = true;
            }
            if (sb.Length >= 48) break;
        }
        var key = sb.ToString().Trim('_');
        return key.Length > 0 ? key : fallback;
    }

    internal static string? NormalizeLocalLinkPath(string? rawTarget, string? baseRelativeDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(rawTarget)) return null;
        var t = rawTarget.Trim();
        if (t.Length == 0 || t.StartsWith('#')) return null;
        if (UriSchemeRegex().IsMatch(t)) return null;

        if (t.StartsWith('<') && t.EndsWith('>') && t.Length > 2)
            t = t[1..^1].Trim();

        // Strip optional Markdown link title suffix (e.g. path "title").
        var wsIdx = FindWhitespaceIndex(t);
        if (wsIdx > 0) t = t[..wsIdx];

        // Strip #anchor and ?query fragments.
        var hashIdx = t.IndexOf('#');
        if (hashIdx >= 0) t = t[..hashIdx];
        var qIdx = t.IndexOf('?');
        if (qIdx >= 0) t = t[..qIdx];

        t = t.Trim().Replace('\\', '/');
        if (t.Length == 0 || t.Contains('<') || t.Contains('{') || t.Contains('*')) return null;

        // Resolve relative ../ or ./ against the markdown file's subdirectory when applicable.
        if (!string.IsNullOrEmpty(baseRelativeDirectory)
            && (t.StartsWith("../", StringComparison.Ordinal) || t.StartsWith("./", StringComparison.Ordinal)))
        {
            var stack = new List<string>(baseRelativeDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries));
            foreach (var seg in t.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg == ".") continue;
                if (seg == "..")
                {
                    if (stack.Count == 0) return null; // Escapes repo root
                    stack.RemoveAt(stack.Count - 1);
                }
                else
                {
                    stack.Add(seg);
                }
            }
            t = string.Join('/', stack);
        }
        else
        {
            while (t.StartsWith("./", StringComparison.Ordinal))
                t = t[2..];
        }

        t = t.TrimEnd('/');
        if (t.Length == 0 || t.StartsWith('/')) return null;
        return t;
    }

    private static int FindWhitespaceIndex(string s)
    {
        for (var i = 0; i < s.Length; i++)
            if (char.IsWhiteSpace(s[i])) return i;
        return -1;
    }

    private static string StripExtension(string relPath)
    {
        var lastSlash = relPath.LastIndexOf('/');
        var lastDot = relPath.LastIndexOf('.');
        return lastDot > lastSlash ? relPath[..lastDot] : relPath;
    }

    private static string AllocateUniqueKey(HashSet<string> used, string baseKey)
    {
        if (used.Add(baseKey)) return baseKey;
        var idx = 2;
        while (!used.Add($"{baseKey}_{idx}")) idx++;
        return $"{baseKey}_{idx}";
    }

    private static (Dictionary<string, object> Parsed, Dictionary<string, string> Scalars, string Body) ExtractFrontmatter(string markdown)
    {
        var m = FrontmatterRegex().Match(markdown);
        if (!m.Success)
            return (new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), markdown);

        var (parsed, scalars) = ParseSimpleYaml(m.Groups[1].Value);
        return (parsed, scalars, markdown[m.Length..]);
    }

    private static (Dictionary<string, object> Parsed, Dictionary<string, string> Scalars) ParseSimpleYaml(string text)
    {
        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var scalars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = text.Split(["\r\n", "\n"], StringSplitOptions.None);
        string? currentListKey = null;

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            if (currentListKey is not null && trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                var item = StripQuotes(trimmed[2..]);
                if (result.TryGetValue(currentListKey, out var existing) && existing is List<string> list)
                {
                    list.Add(item);
                    scalars[$"{currentListKey}[{list.Count - 1}]"] = item;
                }
                continue;
            }

            var kv = YamlKeyValueRegex().Match(trimmed);
            if (!kv.Success)
            {
                currentListKey = null;
                continue;
            }

            var key = kv.Groups[1].Value;
            var valStr = kv.Groups[2].Value.Trim();
            if (valStr.Length == 0)
            {
                result[key] = new List<string>();
                currentListKey = key;
            }
            else if (valStr.StartsWith('[') && valStr.EndsWith(']'))
            {
                currentListKey = null;
                var inner = valStr[1..^1].Trim();
                var items = inner.Length == 0
                    ? new List<string>()
                    : inner.Split(',').Select(StripQuotes).Where(static s => s.Length > 0).ToList();
                result[key] = items;
                for (var i = 0; i < items.Count; i++)
                    scalars[$"{key}[{i}]"] = items[i];
            }
            else if (valStr.Equals("true", StringComparison.OrdinalIgnoreCase)
                     || valStr.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                currentListKey = null;
                var b = valStr.Equals("true", StringComparison.OrdinalIgnoreCase);
                result[key] = b;
                scalars[key] = b ? "true" : "false";
            }
            else
            {
                currentListKey = null;
                var stripped = StripQuotes(valStr);
                result[key] = stripped;
                scalars[key] = stripped;
            }
        }

        return (result, scalars);
    }

    private static string StripQuotes(string s)
    {
        var t = s.Trim();
        if (t.Length >= 2 && ((t[0] == '"' && t[^1] == '"') || (t[0] == '\'' && t[^1] == '\'')))
            return t[1..^1];
        return t;
    }

    private static bool TryGetFrontmatterString(Dictionary<string, object> fm, string key, out string value)
    {
        if (fm.TryGetValue(key, out var raw) && raw is string s && !string.IsNullOrWhiteSpace(s))
        {
            value = s;
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static bool TryGetFrontmatterBool(Dictionary<string, object> fm, string key, out bool value)
    {
        if (fm.TryGetValue(key, out var raw) && raw is bool b)
        {
            value = b;
            return true;
        }
        value = false;
        return false;
    }

    private static IReadOnlyList<string> BuildTriggers(
        Dictionary<string, object> frontmatter,
        string? firstHeading,
        string name,
        string fileStem)
    {
        if (frontmatter.TryGetValue("triggers", out var raw))
        {
            if (raw is List<string> list && list.Count > 0)
                return list.Select(static s => s.Trim()).Where(static s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (raw is string single && !string.IsNullOrWhiteSpace(single))
                return [single.Trim()];
        }

        var set = new List<string>();
        void AddUnique(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            var lower = candidate.Trim().ToLowerInvariant();
            if (!set.Contains(lower, StringComparer.OrdinalIgnoreCase))
                set.Add(lower);
        }

        AddUnique(firstHeading);
        AddUnique(name.Replace('-', ' '));
        if (!string.Equals(fileStem, name, StringComparison.OrdinalIgnoreCase))
            AddUnique(fileStem);
        return set;
    }

    private sealed record RawTable(string? Heading, IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string>> Rows);
    private sealed record RawFencedBlock(string Lang, string Content, string? Heading);
    private sealed record ParsedMarkdown(
        string? FirstHeading,
        string? FirstParagraph,
        IReadOnlyList<RawTable> Tables,
        IReadOnlyList<RawFencedBlock> FencedBlocks,
        IReadOnlyList<MarkdownCrystalSection> Sections,
        IReadOnlyList<MarkdownCrystalLink> Links,
        string ProseText);

    private sealed class MutableSection(string id, string heading, int level)
    {
        public string Id { get; } = id;
        public string Heading { get; } = heading;
        public int Level { get; } = level;
        public List<string> Items { get; } = [];
    }

    private static ParsedMarkdown ParseMarkdownStructure(string body, string mdDir)
    {
        var lines = body.Split(["\r\n", "\n"], StringSplitOptions.None);
        string? firstHeading = null;
        string? firstParagraph = null;
        string? currentHeading = null;

        var tables = new List<RawTable>();
        var fencedBlocks = new List<RawFencedBlock>();
        var proseLines = new List<string>();
        var sections = new List<MutableSection>();
        var links = new List<MarkdownCrystalLink>();
        var seenLinkPaths = new HashSet<string>(
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        var currentSection = new MutableSection("overview", "Overview", 1);
        sections.Add(currentSection);

        var paragraphBuf = new List<string>();
        string? bulletBuf = null;

        void FlushParagraph()
        {
            if (paragraphBuf.Count == 0) return;
            var text = WhitespaceRunRegex().Replace(string.Join(' ', paragraphBuf), " ").Trim();
            if (text.Length > 0) currentSection.Items.Add(text);
            paragraphBuf.Clear();
        }

        void FlushBullet()
        {
            if (bulletBuf is null) return;
            var text = WhitespaceRunRegex().Replace(bulletBuf, " ").Trim();
            if (text.Length > 0) currentSection.Items.Add(text);
            bulletBuf = null;
        }

        var i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            // 1. Fenced code block.
            var fenceMatch = FenceStartRegex().Match(trimmed);
            if (fenceMatch.Success)
            {
                FlushParagraph();
                FlushBullet();
                var markerChar = fenceMatch.Groups[1].Value[0];
                var markerLen = fenceMatch.Groups[1].Value.Length;
                var lang = fenceMatch.Groups[2].Value.ToLowerInvariant();
                var contentLines = new List<string>();
                i++;
                while (i < lines.Length)
                {
                    if (IsClosingFence(lines[i], markerChar, markerLen))
                    {
                        i++;
                        break;
                    }
                    contentLines.Add(lines[i]);
                    i++;
                }
                fencedBlocks.Add(new RawFencedBlock(lang, string.Join('\n', contentLines), currentHeading));
                continue;
            }

            // 2. Heading.
            var headingMatch = HeadingRegex().Match(line);
            if (headingMatch.Success)
            {
                FlushParagraph();
                FlushBullet();
                var level = headingMatch.Groups[1].Value.Length;
                var title = headingMatch.Groups[2].Value.Trim();
                if (level == 1 && firstHeading is null) firstHeading = title;
                // Stop scanning intro paragraph once we reach the first ## subheading.
                if (level >= 2 && firstParagraph is null) firstParagraph = string.Empty;
                currentHeading = title;
                currentSection = new MutableSection(SlugKey(title, $"section_{sections.Count}"), title, level);
                sections.Add(currentSection);
                i++;
                continue;
            }

            // 3. Markdown table.
            if (line.Contains('|') && i + 1 < lines.Length && IsTableSeparator(lines[i + 1]))
            {
                FlushParagraph();
                FlushBullet();
                var headers = SplitTableRow(line);
                var rows = new List<IReadOnlyList<string>>();
                i += 2;
                while (i < lines.Length && lines[i].Contains('|') && lines[i].Trim().Length > 0)
                {
                    var rawRow = lines[i];
                    ExtractMarkdownLinksFromText(rawRow, currentHeading, mdDir, links, seenLinkPaths);
                    rows.Add(SplitTableRow(rawRow));
                    i++;
                }
                tables.Add(new RawTable(currentHeading, headers, rows));
                continue;
            }

            // 4. Prose / bullets.
            proseLines.Add(line);
            ExtractMarkdownLinksFromText(line, currentHeading, mdDir, links, seenLinkPaths);

            if (trimmed.Length == 0)
            {
                FlushParagraph();
                FlushBullet();
            }
            else
            {
                var bulletMatch = BulletRegex().Match(trimmed);
                if (bulletMatch.Success)
                {
                    FlushParagraph();
                    FlushBullet();
                    bulletBuf = bulletMatch.Groups[1].Value.Trim();
                }
                else if (bulletBuf is not null && line.Length >= 2 && line[0] == ' ' && line[1] == ' ')
                {
                    bulletBuf += " " + trimmed;
                }
                else
                {
                    FlushBullet();
                    paragraphBuf.Add(trimmed);
                }

                if (firstParagraph is null && !trimmed.StartsWith('-') && !trimmed.StartsWith('*'))
                    firstParagraph = trimmed;
            }

            i++;
        }

        FlushParagraph();
        FlushBullet();

        var nonEmptySections = sections
            .Where(static s => s.Items.Count > 0)
            .Select(static s => new MarkdownCrystalSection(s.Id, s.Heading, s.Level, s.Items))
            .ToArray();

        return new ParsedMarkdown(
            FirstHeading: firstHeading,
            FirstParagraph: firstParagraph,
            Tables: tables,
            FencedBlocks: fencedBlocks,
            Sections: nonEmptySections,
            Links: links,
            ProseText: string.Join('\n', proseLines));
    }

    private static bool IsClosingFence(string line, char markerChar, int minLen)
    {
        var trimmed = line.Trim();
        if (trimmed.Length < minLen) return false;
        foreach (var ch in trimmed)
            if (ch != markerChar) return false;
        return true;
    }

    private static IReadOnlyList<string> SplitTableRow(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|')) trimmed = trimmed[1..];
        if (trimmed.EndsWith('|')) trimmed = trimmed[..^1];
        return trimmed.Split('|').Select(static c => c.Trim()).ToArray();
    }

    private static bool IsTableSeparator(string line)
    {
        var cells = SplitTableRow(line);
        return cells.Count >= 2 && cells.All(static c => TableSeparatorCellRegex().IsMatch(c));
    }

    private static void ExtractMarkdownLinksFromText(
        string text,
        string? sectionHeading,
        string mdDir,
        List<MarkdownCrystalLink> links,
        HashSet<string> seenPaths)
    {
        foreach (Match m in MarkdownLinkRegex().Matches(text))
        {
            var label = m.Groups[1].Value.Trim();
            var target = NormalizeLocalLinkPath(m.Groups[2].Value, mdDir);
            if (target is null || !seenPaths.Add(target)) continue;
            links.Add(new MarkdownCrystalLink(label, target, sectionHeading ?? "Overview"));
        }
    }

    private static IReadOnlyList<MarkdownCrystalCheck> ExtractChecks(
        string proseText,
        string repositoryRoot,
        IReadOnlyList<string>? protectedPaths,
        Dictionary<string, object> frontmatter)
    {
        var checks = new List<MarkdownCrystalCheck>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddCheck(MarkdownCrystalCheck chk)
        {
            var key = $"{chk.FileExists ?? ""}|{chk.DirExists ?? ""}|{chk.EnvSet ?? ""}";
            if (seen.Add(key))
                checks.Add(chk);
        }

        if (frontmatter.TryGetValue("env", out var envRaw))
        {
            var envList = envRaw switch
            {
                List<string> l => l,
                string s => new List<string> { s },
                _ => null,
            };
            if (envList is not null)
            {
                foreach (var envName in envList)
                {
                    var trimmed = envName.Trim();
                    if (EnvNameRegex().IsMatch(trimmed))
                        AddCheck(new MarkdownCrystalCheck(EnvSet: trimmed));
                }
            }
        }

        foreach (Match m in InlineCodeRegex().Matches(proseText))
        {
            var token = m.Groups[1].Value.Trim();
            while (token.StartsWith("./", StringComparison.Ordinal))
                token = token[2..];
            token = token.TrimEnd('/');

            if (token.Length == 0 || token.Any(char.IsWhiteSpace)
                || token.Contains('<') || token.Contains('{') || token.Contains('*'))
                continue;
            if (token.StartsWith('-') || UriSchemeRegex().IsMatch(token))
                continue;

            if (!MarkdownCrystalSecurity.TryResolveConfinedPath(
                    repositoryRoot, token, protectedPaths,
                    out var absPath, out var relPath, out _))
                continue;

            if (relPath == ".") continue;
            if (File.Exists(absPath))
                AddCheck(new MarkdownCrystalCheck(FileExists: relPath));
            else if (Directory.Exists(absPath))
                AddCheck(new MarkdownCrystalCheck(DirExists: relPath));
        }

        return checks;
    }

    private static (IReadOnlyList<MarkdownCrystalStep> Steps, IReadOnlyDictionary<string, MarkdownCrystalInputSpec> Inputs, bool Writes)
        CompileShellBlocksToSteps(IReadOnlyList<RawFencedBlock> shellBlocks)
    {
        var steps = new List<MarkdownCrystalStep>();
        var inputs = new Dictionary<string, MarkdownCrystalInputSpec>(StringComparer.Ordinal);
        var writes = false;

        foreach (var block in shellBlocks)
        {
            var lines = block.Content.Split(["\r\n", "\n"], StringSplitOptions.None);
            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;

                var tokens = TokenizeShellLine(line);
                if (tokens.Count == 0) continue;

                var cmd = tokens[0];
                var rawArgs = tokens.Skip(1).Select(t => NormalizePlaceholders(t, inputs)).ToArray();
                var saveAs = $"step_{steps.Count + 1}";

                if (cmd.Equals("cat", StringComparison.OrdinalIgnoreCase) && rawArgs.Length == 1)
                {
                    steps.Add(new MarkdownCrystalStep("readFile", saveAs, Path: rawArgs[0]));
                }
                else if (cmd.Equals("ls", StringComparison.OrdinalIgnoreCase) && rawArgs.All(static a => !a.StartsWith('-')))
                {
                    steps.Add(new MarkdownCrystalStep("listFiles", saveAs, Path: rawArgs.Length > 0 ? rawArgs[0] : "."));
                }
                else if (cmd.Equals("git", StringComparison.OrdinalIgnoreCase))
                {
                    var sub = FindGitSubcommand(rawArgs);
                    if (sub is not null && MutatingGitSubcommands.Contains(sub))
                        writes = true;
                    steps.Add(new MarkdownCrystalStep("git", saveAs, Command: "git", Arguments: rawArgs, ExpectedExitCode: 0));
                }
                else
                {
                    var baseCmd = Path.GetFileName(cmd).ToLowerInvariant();
                    if (baseCmd.EndsWith(".exe", StringComparison.Ordinal) || baseCmd.EndsWith(".cmd", StringComparison.Ordinal))
                        baseCmd = baseCmd[..^4];
                    if (MutatingCommands.Contains(baseCmd))
                        writes = true;
                    if (PackageManagerCommands.Contains(baseCmd)
                        && rawArgs.Any(static a => MutatingPackageSubcommands.Contains(a)))
                        writes = true;
                    steps.Add(new MarkdownCrystalStep("exec", saveAs, Command: cmd, Arguments: rawArgs, ExpectedExitCode: 0));
                }
            }
        }

        return (steps, inputs, writes);
    }

    private static List<string> TokenizeShellLine(string line)
    {
        var tokens = new List<string>();
        var cur = new StringBuilder();
        char? quote = null;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quote.HasValue)
            {
                if (ch == quote.Value) quote = null;
                else cur.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (cur.Length > 0)
                {
                    tokens.Add(cur.ToString());
                    cur.Clear();
                }
            }
            else
            {
                cur.Append(ch);
            }
        }

        if (cur.Length > 0)
            tokens.Add(cur.ToString());
        return tokens;
    }

    private static string NormalizePlaceholders(string token, Dictionary<string, MarkdownCrystalInputSpec> inputs)
    {
        var output = AnglePlaceholderRegex().Replace(token, m =>
        {
            var paramName = m.Groups[1].Value;
            RegisterInput(inputs, paramName);
            return $"{{{{inputs.{paramName}}}}}";
        });
        output = MustachePlaceholderRegex().Replace(output, m =>
        {
            var paramName = m.Groups[1].Value;
            RegisterInput(inputs, paramName);
            return $"{{{{inputs.{paramName}}}}}";
        });
        return output;
    }

    private static void RegisterInput(Dictionary<string, MarkdownCrystalInputSpec> inputs, string name)
    {
        if (inputs.ContainsKey(name)) return;
        var type = PathHintRegex().IsMatch(name) ? "path" : "string";
        inputs[name] = new MarkdownCrystalInputSpec(type, Required: true);
    }
}
