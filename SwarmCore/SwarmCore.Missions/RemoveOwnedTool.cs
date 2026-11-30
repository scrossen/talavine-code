using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using SwarmCore.Abstractions.IO;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Continual;

namespace SwarmCore.Missions;

/// <summary>
/// Primitive: remove a file or directory tree the worker owns, without the destructive gate. Owned means: under a host prefix
/// root (profile scratch, this host's test temp), or inside a folder this goal claimed with <see cref="ClaimOwnedTool"/> under a
/// claim root, where the host's own claim record, the folder's name and its breadcrumb marker must all agree (a marker alone
/// proves nothing). Repository roots and git metadata, anything git does not call ignored, tracked files, links, protected
/// names, live leases, other processes' scratch, retained handoffs and oversized trees are refused. Native CLIs may refuse
/// <c>rm -rf</c>-style commands under their own policy; this is the sanctioned cleanup route, and it answers with an inventory receipt.
/// A refusal is an answer, not a failure: every admission, inventory and cap check runs before the first deletion and comes back
/// as a result with <see cref="Output.Refused"/> set and nothing touched (<see cref="Output.NoPhysicalAction"/>), so a receipt never
/// treats it as an unknown outcome. Only an exception after deletion started propagates, because then the outcome really is uncertain.
/// What this protects against is a mistaken tool path: a wrong name, a stale assumption, a folder that is evidence. It is not
/// a sandbox. A shell command or a full-access native lane acts with the person's own authority and can delete anything the
/// person can; the claim record, the protected host-state paths and the receipts make the sanctioned route the easy, audited one.
/// </summary>
public sealed class RemoveOwnedTool
{
    public const string ToolId = "fs.remove_owned";
    public const int DefaultMaxEntries = 20_000;
    public const long DefaultMaxBytes = 2L * 1024 * 1024 * 1024;

    public sealed class Input
    {
        [Description("File or directory to remove: under this host's scratch roots, or inside a folder you claimed with fs.claim_owned.")]
        public required string Path { get; set; }

        [Description("Why it is being removed (recorded in the receipt).")]
        public string? Reason { get; set; }

        [Description("Refuse when the tree holds more entries than this (default 20000; cannot raise the host cap).")]
        public int? MaxEntries { get; set; }

        [Description("Refuse when the tree holds more bytes than this (default 2 GiB; cannot raise the host cap).")]
        public long? MaxBytes { get; set; }
    }

    /// <summary>
    /// The inventory receipt of a removal, or a refusal. A refusal (<see cref="Error"/> set) was decided before the first deletion:
    /// the target, its tree and the claim record are exactly as they were, and for receipts it is no physical action.
    /// </summary>
    public sealed class Output : IToolExecutionEvidence
    {
        public required string Path { get; init; }
        /// <summary>True when the target is gone. False after a refusal (nothing was touched), or when something inside stayed locked:
        /// then <see cref="Error"/> is null, part of the tree may be gone, and nothing outside it was touched.</summary>
        public required bool Removed { get; init; }
        public int Files { get; init; }
        public int Entries { get; init; }
        public long Bytes { get; init; }
        /// <summary>Which root or claim admitted the removal; null when refused.</summary>
        public string? Ownership { get; init; }
        /// <summary>SHA-256 of the sorted relative listing taken before deletion: what was targeted, and what went when Removed is true. Null when refused.</summary>
        public string? ListingSha256 { get; init; }
        /// <summary>Why the removal was refused before anything was deleted; null when the removal ran.</summary>
        public string? Error { get; init; }
        /// <summary>True when the call was refused before its first deletion: nothing was removed, released or changed. Not a hold; choose another route or leave it.</summary>
        public bool Refused => Error is not null;
        [JsonIgnore] public bool Succeeded => Error is null;
        /// <summary>Every step is local and awaited: the removal ran to its end, or nothing ran at all.</summary>
        [JsonIgnore] public bool LocalProcessCompleted => true;
        /// <summary>Trusted in-process evidence: a refusal dispatched no physical action, so its receipt is recorded as not dispatched.</summary>
        [JsonIgnore] public bool NoPhysicalAction => Error is not null;
    }

    private readonly ISandboxPathResolver _sandbox;
    private readonly IOwnedScratchRoots? _roots;
    private readonly IOwnedScratchClaims? _claims;

    public RemoveOwnedTool(ISandboxPathResolver sandbox, IOwnedScratchRoots? roots = null, IOwnedScratchClaims? claims = null)
    {
        _sandbox = sandbox;
        _roots = roots;
        _claims = claims;
    }

    public ToolDescriptor Descriptor => ToolDescriptor.Create<Input, Output>(
        toolId: ToolId,
        enforcesMissionResourceBoundary: true,
        ownerAgentId: "primitive",
        description: "Remove a file or directory tree you own: anything under this host's scratch roots, or a folder you claimed with fs.claim_owned under "
            + "a claim root (TestResults, .build) and its contents. Never a repository root or git metadata (a repository cloned inside your claim stays), "
            + "anything git does not call ignored, tracked files, links, secrets or profiles, scratch another running process owns, or a retained handoff. "
            + "Returns the entry count, bytes and a listing hash as the receipt. Use this instead of rm -rf or Remove-Item -Recurse, which a native CLI's "
            + "own policy may refuse; anything outside owned scratch is refused. A refusal comes back as a result with Refused=true and the reason in "
            + "Error: it was decided before the first deletion, nothing was removed, and it is not a hold.",
        cost: ToolCostClass.Moderate,
        sideEffect: ToolSideEffect.WritesLocal,
        keywords: ["delete", "remove", "cleanup", "scratch", "fixture", "artifacts", "rm"],
        invoke: async (input, ct) =>
        {
            string abs;
            try { abs = _sandbox.Resolve(input.Path, MissionEffect.Remove); }
            catch (Exception ex) when (ex is UnauthorizedAccessException and not ToolCallNotDispatchedException || ex is ArgumentException) { return Refusal(input.Path, ex.Message); }
            await MissionPrimitiveFence.ValidateAsync(ct);
            if (Admit(abs, out var ownership) is { } objection) return Refusal(input.Path, objection);
            var maxEntries = Math.Min(input.MaxEntries ?? DefaultMaxEntries, DefaultMaxEntries);
            var maxBytes = Math.Min(input.MaxBytes ?? DefaultMaxBytes, DefaultMaxBytes);
            var claimedUtc = ownership.StartsWith("claim:", StringComparison.Ordinal) ? _claims?.Find(ownership["claim:".Length..])?.ClaimedUtc : null;
            if (Inventory(abs, maxEntries, maxBytes, claimedUtc, out var notScratch) is not { } inventory) return Refusal(input.Path, notScratch);
            // From here on something may be gone, so a failure propagates: the outcome is no longer known.
            bool removed;
            if (Directory.Exists(abs)) removed = ManagedScratch.TryDeleteTree(abs);
            else
            {
                try { File.SetAttributes(abs, File.GetAttributes(abs) & ~FileAttributes.ReadOnly); File.Delete(abs); removed = true; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { removed = false; }
            }
            removed = removed && !Directory.Exists(abs) && !File.Exists(abs);
            if (removed && ownership.StartsWith("claim:", StringComparison.Ordinal) && string.Equals(OwnedScratch.SafePhysical(abs) ?? abs, ownership["claim:".Length..], OwnedScratch.PathComparison))
                _claims?.Release(ownership["claim:".Length..]);
            return new Output { Path = input.Path, Removed = removed, Files = inventory.Files, Entries = inventory.Entries, Bytes = inventory.Bytes,
                Ownership = ownership, ListingSha256 = inventory.ListingSha256 };
        }) with
        {
            // Outside owned scratch the call is refused by Admit; the Destructive label only drives permission modes and receipts.
            ResolveSideEffect = value => value is Input candidate && TryResolveQuietly(candidate.Path) is { } path && Ownership(path) is not null
                ? ToolSideEffect.WritesLocal : ToolSideEffect.Destructive,
        };

    /// <summary>A refusal decided before the first deletion: the exact reason, nothing removed, no physical action.</summary>
    private static Output Refusal(string path, string reason) => new() { Path = path, Removed = false, Error = reason };

    private string? TryResolveQuietly(string path)
    {
        try { return _sandbox.Resolve(path, MissionEffect.Remove); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or IOException or MissionActionSkippedException) { return null; }
    }

    /// <summary>Null when the physical path may be removed now; otherwise the reason it may not. Every doubt refuses.</summary>
    internal string? Admit(string physicalPath, out string ownership)
    {
        ownership = "";
        if (!Directory.Exists(physicalPath) && !File.Exists(physicalPath)) return $"'{physicalPath}' does not exist; nothing to remove.";
        if (OwnedScratch.IsLink(physicalPath)) return $"'{physicalPath}' is a link; name its real target instead, and only if that target is owned.";
        var name = Path.GetFileName(physicalPath);
        if (OwnedScratch.ProtectedNames.Contains(name) || name is ManagedScratch.MarkerFileName or OwnedScratch.ClaimMarkerFileName or OwnedScratch.OwnerLeaseFileName)
            return $"'{physicalPath}' is git metadata, a secret store, a profile, a lease or an ownership marker; it is never removed by a worker.";
        if (SandboxPathResolver.IsGitMetadata(physicalPath, Path.GetPathRoot(physicalPath)!)) return $"'{physicalPath}' is git metadata; it is never removed by a worker.";
        if (Directory.Exists(physicalPath))
        {
            if (Directory.Exists(Path.Combine(physicalPath, ".git")) || File.Exists(Path.Combine(physicalPath, ".git")))
                return $"'{physicalPath}' is a repository or worktree root; it is never removed by a worker.";
            if (OwnedScratch.HasLiveLease(physicalPath)) return $"'{physicalPath}' is leased by a running process; it is not yours to remove yet.";
            var state = ManagedScratch.InspectOwner(physicalPath);
            if (state is ScratchOwnerState.OtherProcessAlive) return $"'{physicalPath}' is scratch another running process owns.";
            if (state is ScratchOwnerState.Retained) return $"'{physicalPath}' is retained scratch (a handoff kept on purpose).";
        }
        if (Ownership(physicalPath, out var root) is not { } owner)
            return $"'{physicalPath}' is outside every owned scratch root and no claim or scratch marker of yours covers it; removing it is destructive and needs the person's approval.";
        if (root is not null && OwnedScratch.AncestorObjection(physicalPath, root) is { } ancestor) return ancestor;
        if (OwnedScratch.GitObjection(physicalPath) is { } git) return git;
        ownership = owner;
        return null;
    }

    internal string? Ownership(string physicalPath) => Ownership(physicalPath, out _);

    /// <summary>The prefix root or claim that makes a location the worker's own, or null when it is not. A damaged registry counts as not owned.</summary>
    private string? Ownership(string physicalPath, out string? physicalRoot)
    {
        physicalRoot = null;
        try
        {
            foreach (var root in _roots?.PrefixRoots ?? [])
            {
                var physical = OwnedScratch.SafePhysical(root);
                if (physical is null || !OwnedScratch.IsUnder(physicalPath, physical)) continue;
                physicalRoot = physical;
                return "scratch-root:" + physical;   // the root itself is never a match: IsUnder requires a child
            }
            if (_claims is null) return null;
            var claimant = OwnedScratch.Claimant();
            foreach (var root in _roots?.ClaimRoots ?? [])
            {
                var physical = OwnedScratch.SafePhysical(root);
                if (physical is null || !OwnedScratch.IsUnder(physicalPath, physical)) continue;
                // The claimed unit is the immediate child of the claim root; everything beneath it belongs to that claim.
                var relative = physicalPath[(physical.Length + 1)..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                if (first.Length == 0) continue;
                physicalRoot = physical;
                var claimed = Path.Combine(physical, first);
                // Three things must agree: the host's own record, the namespaced folder name and the breadcrumb marker.
                if (!first.StartsWith(OwnedScratch.ClaimPrefix(claimant), StringComparison.Ordinal)) return null;
                if (_claims.Find(claimed) is not { } claim) return null;
                return OwnedScratch.ClaimMatches(claim, OwnedScratch.ReadClaim(claimed), claimant) ? "claim:" + claimed : null;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or NullReferenceException) { return null; }
    }

    private sealed record Listing(int Files, int Entries, long Bytes, string ListingSha256);

    /// <summary>
    /// The listing taken before deletion, or null with <paramref name="objection"/> set when the tree turns out not to be scratch after all:
    /// a link or protected name inside it, content older than the claim, another process's scratch or lease, or more than the caps allow. Reads only.
    /// </summary>
    private static Listing? Inventory(string physicalPath, int maxEntries, long maxBytes, DateTime? claimedUtc, out string objection)
    {
        objection = "";
        // Content moved into a claim after the fact keeps its birth time (and extraction with preserved timestamps lowers it), so anything
        // born before the claim is not the claim's own. This applies to claims only; prefix scratch roots are the host's own by definition.
        var oldestAllowed = claimedUtc?.AddMinutes(-5);
        const string moved = " existed before this claim; content moved or extracted with old timestamps into a claim is not scratch. Extract with fresh timestamps (tar -m, unzip -DD) or remove the fresh entries one by one.";
        if (oldestAllowed is { } floor && File.Exists(physicalPath) && File.GetCreationTimeUtc(physicalPath) < floor)
        {
            objection = $"'{physicalPath}'" + moved;
            return null;
        }
        var listing = new List<string>();
        int files = 0, entries = 0; long bytes = 0;
        if (File.Exists(physicalPath)) { files = entries = 1; bytes = new FileInfo(physicalPath).Length; listing.Add(Path.GetFileName(physicalPath)); }
        else
        {
            var root = physicalPath.EndsWith(Path.DirectorySeparatorChar) ? physicalPath : physicalPath + Path.DirectorySeparatorChar;
            if (Walk(new DirectoryInfo(physicalPath)) is { } refusal)
            {
                objection = refusal;
                return null;
            }
            // The first reason the tree is not scratch, or null when every entry passed.
            string? Walk(DirectoryInfo directory)
            {
                foreach (var entry in directory.EnumerateFileSystemInfos())
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) return $"'{entry.FullName}' is a link inside the tree; remove links by their real target or leave the tree.";
                    if (OwnedScratch.ProtectedNames.Contains(entry.Name)) return $"'{entry.FullName}' is git metadata, a secret store or a profile inside the tree; the tree is not scratch.";
                    if (oldestAllowed is { } born && entry.CreationTimeUtc < born) return $"'{entry.FullName}'" + moved;
                    if (entry is DirectoryInfo child)
                    {
                        if (child.FullName != physicalPath && ManagedScratch.InspectOwner(child.FullName) is ScratchOwnerState.OtherProcessAlive or ScratchOwnerState.Retained)
                            return $"'{child.FullName}' inside the tree is scratch another process owns or a retained handoff.";
                        if (child.FullName != physicalPath && OwnedScratch.HasLiveLease(child.FullName)) return $"'{child.FullName}' inside the tree is leased by a running process.";
                    }
                    listing.Add(entry.FullName[root.Length..].Replace('\\', '/'));
                    if (++entries > maxEntries) return $"'{physicalPath}' holds more than {maxEntries} entries; split the removal or raise the host cap.";
                    if (entry is DirectoryInfo grandchild)
                    {
                        if (Walk(grandchild) is { } nested) return nested;
                        continue;
                    }
                    files++; bytes += ((FileInfo)entry).Length;
                    if (bytes > maxBytes) return $"'{physicalPath}' holds more than {maxBytes} bytes; split the removal or raise the host cap.";
                }
                return null;
            }
        }
        listing.Sort(StringComparer.Ordinal);
        return new(files, entries, bytes, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', listing)))).ToLowerInvariant());
    }
}
