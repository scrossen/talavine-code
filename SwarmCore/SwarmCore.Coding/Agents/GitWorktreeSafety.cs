using SwarmCore.Coding.Tools;

namespace SwarmCore.Coding.Agents;

internal static class GitWorktreeSafety
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public static async Task<string?> CleanupBlockerAsync(string root, CancellationToken ct)
    {
        if (await HasActiveOperationAsync(root, ct).ConfigureAwait(false)) return "The worktree has a Git operation in progress. It was kept.";
        if (File.Exists(await TaskWorktreeFastForward.IndexPathAsync(root, ct).ConfigureAwait(false) + ".lock"))
            return "The worktree's Git index is locked. It was kept.";
        var (exit, output, error) = await GitProcess.RunAsync(root, ["ls-files", "--others", "--ignored", "--exclude-standard", "--directory", "-z"], Timeout, ct).ConfigureAwait(false);
        if (exit != 0) throw new InvalidOperationException(GitProcess.ErrorText(exit, output, error));
        return output.Length != 0 ? "The worktree contains ignored files. It was kept." : null;
    }

    public static async Task<bool> HasActiveOperationAsync(string root, CancellationToken ct)
    {
        var (exit, output, error) = await GitProcess.RunAsync(root, ["rev-parse", "--absolute-git-dir"], Timeout, ct).ConfigureAwait(false);
        if (exit != 0 || string.IsNullOrWhiteSpace(output)) throw new InvalidOperationException(GitProcess.ErrorText(exit, output, error));
        var gitDir = GitProcess.FirstLine(output);
        string[] markers = ["MERGE_HEAD", "MERGE_AUTOSTASH", "CHERRY_PICK_HEAD", "REVERT_HEAD", "REBASE_HEAD", "BISECT_START", "rebase-merge", "rebase-apply", "sequencer"];
        return markers.Select(marker => Path.Combine(gitDir, marker)).Any(path => File.Exists(path) || Directory.Exists(path));
    }
}
