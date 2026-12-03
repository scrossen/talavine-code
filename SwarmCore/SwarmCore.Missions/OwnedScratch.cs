using System.Diagnostics;
using System.Text.Json;
using SwarmCore.Abstractions.IO;
using SwarmCore.Agent.Runtime;

namespace SwarmCore.Missions;

/// <summary>
/// Where a worker's own scratch may live. <see cref="PrefixRoots"/> are owned wholesale (profile scratch, this host's test
/// temp); under a <see cref="ClaimRoots"/> folder only an immediate child the worker claimed first (<see cref="ClaimOwnedTool"/>)
/// or a <see cref="ManagedScratch"/> directory counts as owned. Hosts supply absolute paths.
/// </summary>
public interface IOwnedScratchRoots
{
    IReadOnlyList<string> PrefixRoots { get; }
    IReadOnlyList<string> ClaimRoots { get; }
}

/// <summary>A claim the host recorded when a goal took a scratch folder; the file marker inside the folder is only a breadcrumb.</summary>
public sealed record OwnedScratchClaim(string Path, string GoalId, string ConversationId, DateTime ClaimedUtc, string? Reason);

/// <summary>
/// Host-owned registry of scratch claims, kept outside every workspace and, where the host lists it as protected, behind the
/// path resolver's fence so a tool path cannot mint ownership by writing a file. Hosts persist it (profile data); tests use memory.
/// </summary>
public interface IOwnedScratchClaims
{
    OwnedScratchClaim? Find(string physicalPath);
    /// <summary>Records the claim; false when another claimant already holds the path.</summary>
    bool TryRecord(OwnedScratchClaim claim);
    void Release(string physicalPath);
}

/// <summary>Shared rules for claimed and owned scratch: markers, git fences, protected names and liveness.</summary>
public static class OwnedScratch
{
    public const string ClaimMarkerFileName = ".owned-by-goal";
    public const string OwnerLeaseFileName = ".owner-lease";
    /// <summary>Names that make a tree not scratch, wherever they appear inside it. A lease is judged by liveness, not by name.</summary>
    public static readonly IReadOnlySet<string> ProtectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".git", ".gitmodules", ".gitattributes", "secrets.db", "profiles.json", "services.db" };

    public sealed record ClaimMarker(string GoalId, string ConversationId, DateTime ClaimedUtc, string? Reason);

    /// <summary>Claimed folders are namespaced by their claimant so two actors never share a name: goal-&lt;id8&gt;-name or chat-&lt;conv8&gt;-name.</summary>
    public static string ClaimPrefix((string GoalId, string ConversationId) claimant)
        => claimant.GoalId.Length > 0 ? "goal-" + Head(claimant.GoalId) + "-" : "chat-" + Head(claimant.ConversationId) + "-";

    private static string Head(string value) => new(value.Where(char.IsLetterOrDigit).Take(8).ToArray());

    /// <summary>True when the registry entry, the breadcrumb marker and the caller agree on the claimant.</summary>
    public static bool ClaimMatches(OwnedScratchClaim claim, ClaimMarker? marker, (string GoalId, string ConversationId) claimant)
        => marker is not null && marker.GoalId == claim.GoalId && marker.ConversationId == claim.ConversationId
            && (claim.GoalId.Length > 0 ? claim.GoalId == claimant.GoalId
                : claimant.GoalId.Length == 0 && claim.ConversationId.Length > 0 && claim.ConversationId == claimant.ConversationId);

    public static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The caller's goal and conversation identity from the ambient turn; a claim records it and a removal must match it.</summary>
    public static (string GoalId, string ConversationId) Claimant()
    {
        var turn = AsyncLocalCurrentTurnContextAccessor.Ambient;
        return (turn?.GoalMessageGoalId?.ToString("N") ?? turn?.MissionObjectiveId?.ToString("N") ?? "", turn?.ConversationId ?? "");
    }

    public static ClaimMarker? ReadClaim(string directory)
    {
        var path = Path.Combine(directory, ClaimMarkerFileName);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<ClaimMarker>(File.ReadAllText(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static bool IsUnder(string physicalPath, string physicalRoot, bool allowEqual = false)
    {
        var withSep = physicalRoot.EndsWith(Path.DirectorySeparatorChar) ? physicalRoot : physicalRoot + Path.DirectorySeparatorChar;
        return physicalPath.StartsWith(withSep, PathComparison) || allowEqual && string.Equals(physicalPath, physicalRoot, PathComparison);
    }

    public static string? SafePhysical(string path)
    {
        try { return SandboxPathResolver.ResolvePhysicalPath(path); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException) { return null; }
    }

    public static bool IsLink(string path)
        => (File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    /// <summary>A lease another process still holds (advisory on Unix; the lock is the signal).</summary>
    public static bool HasLiveLease(string directory)
    {
        var lease = Path.Combine(directory, OwnerLeaseFileName);
        if (!File.Exists(lease)) return false;
        try { using var _ = new FileStream(lease, FileMode.Open, FileAccess.Read, FileShare.None); return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    /// <summary>Why a directory on the way from the target up to (excluding) the owned root makes the target not removable, if anything.</summary>
    public static string? AncestorObjection(string physicalPath, string physicalRoot)
    {
        for (var current = Path.GetDirectoryName(physicalPath); current is not null && IsUnder(current, physicalRoot); current = Path.GetDirectoryName(current))
        {
            if (HasLiveLease(current)) return $"'{current}' is leased by a running process; its contents are not yours to remove yet.";
            var state = ManagedScratch.InspectOwner(current);
            if (state is ScratchOwnerState.OtherProcessAlive) return $"'{current}' is scratch another running process owns.";
            if (state is ScratchOwnerState.Retained) return $"'{current}' is retained scratch (a handoff kept on purpose).";
        }
        return null;
    }

    /// <summary>Inside a git repository a path is scratch only when git itself says it is ignored and holds nothing tracked. Any doubt refuses.</summary>
    public static string? GitObjection(string physicalPath)
    {
        var repository = FindRepositoryRoot(Path.GetDirectoryName(physicalPath) ?? physicalPath);
        if (repository is null) return null;
        if (Git(repository, "check-ignore", "-q", "--", physicalPath) is not { } ignored) return $"git could not confirm that '{physicalPath}' is ignored scratch; nothing was removed.";
        if (ignored.ExitCode != 0) return $"'{physicalPath}' is not ignored by git; a worker never removes tracked or unignored content.";
        if (Git(repository, "ls-files", "-z", "--", physicalPath) is not { ExitCode: 0 } tracked) return $"git could not confirm that '{physicalPath}' holds nothing tracked; nothing was removed.";
        return tracked.Output.Length > 0 ? $"'{physicalPath}' holds files tracked by git; tracked content is never removed as scratch." : null;
    }

    public static string? FindRepositoryRoot(string directory)
    {
        for (var current = directory; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            var git = Path.Combine(current, ".git");
            if (Directory.Exists(git) || File.Exists(git)) return current;
        }
        return null;
    }

    private static (int ExitCode, string Output)? Git(string repository, params string[] arguments)
    {
        try
        {
            var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = repository };
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("core.quotepath=off");
            foreach (var argument in arguments) psi.ArgumentList.Add(argument);
            // Always through the launcher: a raw Process.Start forks and can deadlock the Catalyst host.
            using var process = SwarmCore.Abstractions.Processes.ChildProcessLauncher.Start(psi);
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(15))) { try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } return null; }
            Task.WaitAll(output, error);
            return (process.ExitCode, output.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or AggregateException) { return null; }
    }
}
