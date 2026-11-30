using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwarmCore.Agent.Runtime;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Prompting;

/// <summary>
/// Injects repository instruction files (AGENTS.md, CLAUDE.md, ...) found from the
/// repository root upward (or the workspace's explicit instruction roots), plus a short
/// workspace header (branch, date). The repository is the turn's workspace: the one the
/// running coding turn selected, else the turn's <see cref="ContextInjectionRequest.WorkspaceRoot"/>,
/// else the host's <see cref="ICodingWorkspaceResolver"/> for the conversation. Without a
/// workspace it contributes nothing, so a host can list it for any profile.
/// </summary>
public sealed class RepoInstructionsInjector(
    IOptions<CodingOptions> options,
    IServiceScopeFactory? scopes = null,
    ActiveCodingWorkspaces? activeWorkspaces = null,
    TimeProvider? time = null,
    CodingCredentialIntakeContext? credentialIntake = null,
    IOptions<SandboxOptions>? sandboxOptions = null) : IContextInjector
{
    public const string InjectorName = "repoInstructions";

    public string Name => InjectorName;

    public async Task<string?> BuildAsync(ContextInjectionRequest request, CancellationToken ct = default)
    {
        var o = options.Value;
        var workspace = await ResolveWorkspaceAsync(request, ct).ConfigureAwait(false);
        var receipt = credentialIntake?.Get(request.ConversationId, request.ProfileId);
        if (workspace is null) return receipt?.Format();
        var root = workspace.FullRoot;
        var sb = new StringBuilder();
        sb.Append("## Workspace\n");
        sb.Append("- Root: ").Append(root).Append('\n');
        sb.Append("- Paths: use paths relative to this root; the file and git tools resolve them here. ")
          .Append("Any other directory you may see reported as your working directory (for example a model CLI's temporary folder) is not the project; never read or write project files there.\n");
        sb.Append("- Local file access (current host policy): ");
        if (request.ToolsWithheldByUser == true)
            sb.Append("The user withheld tools for this turn. Answer without inspecting local files.\n");
        else if (request.MissionObjectiveId is not null)
            sb.Append("This mission is limited to its current resource grants and effects; user-initiated authority does not grant access to every local path.\n");
        else if (sandboxOptions is null)
            sb.Append("No outside-workspace path policy was supplied here. Use the available tools and their actual results to establish access; do not assume unrestricted access or a repository-only sandbox.\n");
        else if (request.CommunicationScopeUserInitiated && sandboxOptions.Value.AllowAbsolutePathsOutsideTurnWorkspace)
            sb.Append("For this user-authorized turn, explicit absolute paths outside the workspace are allowed. Relative paths remain inside the workspace. Use available file tools or shell.exec to inspect task-relevant local paths on demand, including disk usage when requested. Current tool permissions and OS access controls still apply; do not claim a repository-only sandbox.\n");
        else
            sb.Append("File tools are limited to this workspace for this turn. Do not use shell or another tool to bypass that boundary.\n");
        sb.Append("- Date: ").Append((time ?? TimeProvider.System).GetLocalNow().ToString("yyyy-MM-dd")).Append('\n');
        var branch = await TryGitBranchAsync(root, ct).ConfigureAwait(false);
        if (branch is not null) sb.Append("- Git branch: ").Append(branch).Append('\n');

        var files = workspace.InstructionRoots.Count > 0
            ? DiscoverInstructionFiles(workspace.InstructionRoots.Select(r => Path.GetFullPath(r, root)), o.InstructionFileNames)
            : DiscoverInstructionFiles(root, o.InstructionFileNames);
        if (files.Count > 0)
        {
            sb.Append("\n## Repository instructions\n");
            var loaded = new List<(string Relative, string? Label, string? Text, string Decision)>();
            foreach (var file in files)
            {
                var directory = Path.GetDirectoryName(file)!;
                var name = Path.GetFileName(file);
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                var external = Path.IsPathRooted(relative) || relative.StartsWith("../", StringComparison.Ordinal);
                var label = external ? "Ancestor " + name : relative;
                var sourceRoot = external ? directory : root;
                var sourcePath = external ? name : relative;
                var capture = await PromptEvidence.MayNameAsync(sourceRoot, sourcePath, ct).ConfigureAwait(false)
                    ? await PromptEvidence.ReadAsync(sourceRoot, sourcePath, ct).ConfigureAwait(false)
                    : (Text: (string?)null, Decision: "Withheld");
                loaded.Add((relative, capture.Decision == "Withheld" ? null : label, capture.Text, capture.Decision));
            }
            // Reserve space for the innermost rules first, then append in actual precedence order.
            var budget = Math.Max(1000, o.MaxInstructionCharacters);
            var retained = new int[loaded.Count];
            for (var i = loaded.Count - 1; i >= 0; i--)
            {
                if (loaded[i].Text is not { } text || budget <= 0) continue;
                retained[i] = Math.Min(budget, text.Length);
                budget -= retained[i] + (retained[i] < text.Length ? "\n[truncated]".Length : 0);
            }
            for (var i = 0; i < loaded.Count; i++)
            {
                var entry = loaded[i];
                if (entry.Text is null || retained[i] == 0 && entry.Text.Length > 0)
                {
                    request.ObserveSource?.Invoke(new("Instruction", null, entry.Label, entry.Text is null ? entry.Decision : "Size limit", 0));
                    continue;
                }
                var clipped = retained[i] < entry.Text.Length;
                var body = entry.Text[..retained[i]];
                if (!clipped) body = body.TrimEnd();
                sb.Append("\n### ").Append(entry.Relative).Append('\n').Append(body);
                if (clipped) sb.Append("\n[truncated]");
                sb.Append('\n');
                request.ObserveSource?.Invoke(new("Instruction", null, entry.Label, clipped ? "Clipped" : "Included",
                    body.Length, body.Length > 0 ? 1 : null, PromptEvidence.LastLine(body)));
            }
        }
        if (receipt is not null) sb.Append("\n\n").Append(receipt.Format());
        return sb.ToString();
    }

    private async Task<CodingWorkspace?> ResolveWorkspaceAsync(ContextInjectionRequest request, CancellationToken ct)
    {
        if (activeWorkspaces?.Get(request.ConversationId) is { } active) return active;
        if (!string.IsNullOrWhiteSpace(request.WorkspaceRoot)) return new CodingWorkspace { RepositoryRoot = request.WorkspaceRoot };
        if (scopes is null || !options.Value.InstructionsFromWorkspaceResolver) return null;
        using var scope = scopes.CreateScope();
        return scope.ServiceProvider.GetService<ICodingWorkspaceResolver>() is { } resolver
            ? await resolver.ResolveAsync(request.ConversationId, ct).ConfigureAwait(false)
            : null;
    }

    /// <summary>Outermost directory first so the repository root's file lands last and wins on conflicts.</summary>
    internal static List<string> DiscoverInstructionFiles(string root, IReadOnlyList<string> names)
    {
        var dir = new DirectoryInfo(root);
        var chain = new List<string>();
        while (dir is not null) { chain.Add(dir.FullName); dir = dir.Parent; }
        chain.Reverse();
        return DiscoverInstructionFiles(chain, names);
    }

    /// <summary>Instruction files in exactly the given directories, in the given order.</summary>
    internal static List<string> DiscoverInstructionFiles(IEnumerable<string> directories, IReadOnlyList<string> names)
    {
        var found = new List<string>();
        foreach (var d in directories)
            foreach (var name in names)
            {
                var path = Path.Combine(d, name);
                if (File.Exists(path) && !found.Contains(path, StringComparer.OrdinalIgnoreCase)) found.Add(path);
            }
        return found;
    }

    private static async Task<string?> TryGitBranchAsync(string root, CancellationToken ct)
    {
        try
        {
            var psi = Tools.GitProcess.CreateStartInfo(root, ["rev-parse", "--abbrev-ref", "HEAD"]);
            using var p = Process.Start(psi);
            if (p is null) return null;
            try { p.StandardInput.Close(); } catch { /* best effort */ }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            var output = await p.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return p.ExitCode == 0 ? output.Trim() : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }
}

/// <summary>
/// SwarmCode's injector list: its single coding profile gets the repository-instruction
/// injector. A host with its own profiles lists <see cref="RepoInstructionsInjector.InjectorName"/>
/// in its own <see cref="IInjectorListProvider"/> for the profiles that code.
/// </summary>
public sealed class CodingInjectorListProvider(IOptions<CodingOptions>? options = null) : IInjectorListProvider
{
    private static readonly string[] Names = [RepoInstructionsInjector.InjectorName];

    public CodingInjectorListProvider() : this(null) { }

    /// <summary>The repository instructions first, then <see cref="CodingOptions.AdditionalInjectorNames"/> in order.</summary>
    public IReadOnlyList<string> GetForProfile(Guid profileId)
    {
        var extra = options?.Value.AdditionalInjectorNames;
        if (extra is not { Count: > 0 }) return Names;
        return Names.Concat(extra.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
