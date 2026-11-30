using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Continual;

namespace SwarmCore.Missions;

/// <summary>
/// Primitive: claim a new scratch folder directly under a host claim root (test results, build folder) for this goal, so
/// <see cref="RemoveOwnedTool"/> may remove it later. The host records the claim outside every workspace; the folder is
/// namespaced by its claimant; only a new or empty folder can be claimed, so a worker never takes over content by claiming it.
/// A refusal is an answer, not a failure: every check runs before anything is recorded or created and comes back as a result
/// with <see cref="Output.Refused"/> set (<see cref="Output.NoPhysicalAction"/>). Only an exception after the record or folder
/// exists propagates, because then the outcome really is uncertain.
/// </summary>
public sealed class ClaimOwnedTool
{
    public const string ToolId = "fs.claim_owned";

    public sealed class Input
    {
        [Description("A claim root, for example TestResults or .build (this host lists its claim roots in the refusal message).")]
        public required string Root { get; set; }

        [Description("Short folder name for the fixture or probe; the host prefixes it with your goal identity and returns the full path.")]
        public required string Name { get; set; }

        [Description("What the folder is for (recorded with the claim).")]
        public string? Reason { get; set; }
    }

    /// <summary>The claimed folder, or a refusal. A refusal (<see cref="Error"/> set) was decided before any record or folder was created.</summary>
    public sealed class Output : IToolExecutionEvidence
    {
        /// <summary>The claimed folder, relative to the workspace when the root was given relative; use it as-is. Null when refused.</summary>
        public string? Path { get; init; }
        public bool Created { get; init; }
        /// <summary>Why the claim was refused before any record or folder was created; null when the claim stands.</summary>
        public string? Error { get; init; }
        /// <summary>True when the call was refused before recording or creating anything. Not a hold; choose another name or root, or leave it.</summary>
        public bool Refused => Error is not null;
        [JsonIgnore] public bool Succeeded => Error is null;
        /// <summary>Every step is local and awaited: the claim was recorded and created, or nothing ran at all.</summary>
        [JsonIgnore] public bool LocalProcessCompleted => true;
        /// <summary>Trusted in-process evidence: a refusal dispatched no physical action, so its receipt is recorded as not dispatched.</summary>
        [JsonIgnore] public bool NoPhysicalAction => Error is not null;
    }

    private readonly ISandboxPathResolver _sandbox;
    private readonly IOwnedScratchRoots? _roots;
    private readonly IOwnedScratchClaims? _claims;

    public ClaimOwnedTool(ISandboxPathResolver sandbox, IOwnedScratchRoots? roots = null, IOwnedScratchClaims? claims = null)
    {
        _sandbox = sandbox;
        _roots = roots;
        _claims = claims;
    }

    public ToolDescriptor Descriptor => ToolDescriptor.Create<Input, Output>(
        toolId: ToolId,
        enforcesMissionResourceBoundary: true,
        ownerAgentId: "primitive",
        description: "Claim a new scratch folder directly under one of this host's claim roots (the workspace's TestResults or .build folder) for this goal, "
            + "so fs.remove_owned can remove it later. Give the root and a short name; the host creates <root>/goal-<id>-<name>, records the claim "
            + "itself and returns the path. Create fixtures, probes and reproduction folders this way before filling them; an existing folder with "
            + "content is never claimed, and a repository cloned inside a claim cannot be removed by the worker. A refusal comes back as a result "
            + "with Refused=true and the reason in Error: nothing was recorded or created, and it is not a hold.",
        cost: ToolCostClass.Cheap,
        sideEffect: ToolSideEffect.WritesLocal,
        keywords: ["claim", "scratch", "fixture", "probe", "own", "folder"],
        invoke: async (input, ct) =>
        {
            if (_claims is null) return Refusal("This host records no scratch claims; fixtures cannot be claimed here.");
            var claimant = OwnedScratch.Claimant();
            if (claimant.GoalId.Length == 0 && claimant.ConversationId.Length == 0)
                return Refusal("Only a goal or conversation turn can claim scratch.");
            var name = (input.Name ?? "").Trim();
            if (name.Length is 0 or > 60 || name.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_' or '.')) || name.StartsWith('.'))
                return Refusal("name must be 1-60 letters, digits, '-', '_' or '.', not starting with '.'.");
            string rootAbs;
            try { rootAbs = _sandbox.Resolve(input.Root, MissionEffect.Inspect); }
            catch (Exception ex) when (ex is UnauthorizedAccessException and not ToolCallNotDispatchedException || ex is ArgumentException) { return Refusal(ex.Message); }
            var physicalRoot = OwnedScratch.SafePhysical(rootAbs);
            var known = (_roots?.ClaimRoots ?? []).Select(OwnedScratch.SafePhysical).FirstOrDefault(r => r is not null && string.Equals(r, physicalRoot, OwnedScratch.PathComparison));
            if (known is null)
                return Refusal($"'{input.Root}' is not a claim root; claim roots are: {string.Join(", ", _roots?.ClaimRoots ?? [])}.");
            var folderName = OwnedScratch.ClaimPrefix(claimant) + name;
            var relative = Path.Combine(input.Root, folderName);
            string abs;
            try { abs = _sandbox.Resolve(relative, MissionEffect.Modify); }
            catch (Exception ex) when (ex is UnauthorizedAccessException and not ToolCallNotDispatchedException || ex is ArgumentException) { return Refusal(ex.Message); }
            await MissionPrimitiveFence.ValidateAsync(ct);
            if (File.Exists(abs) || OwnedScratch.IsLink(abs)) return Refusal($"'{relative}' is a file or a link; a claim is a folder.");
            var physical = OwnedScratch.SafePhysical(abs) ?? abs;
            var existing = _claims.Find(physical);
            var marker = OwnedScratch.ReadClaim(abs);
            var created = !Directory.Exists(abs);
            if (!created)
            {
                if (existing is not null && !OwnedScratch.ClaimMatches(existing, marker, claimant))
                    return Refusal($"'{relative}' is already claimed by another goal.");
                if (existing is null && Directory.EnumerateFileSystemEntries(abs).Any())
                    return Refusal($"'{relative}' exists and is not empty; a claim never takes over existing content. Choose a new name.");
            }
            var claim = new OwnedScratchClaim(physical, claimant.GoalId, claimant.ConversationId, DateTime.UtcNow, input.Reason);
            if (existing is null && !_claims.TryRecord(claim)) return Refusal($"'{relative}' was claimed by another goal first.");
            // From here on the record exists and the folder is being created, so a failure propagates: the outcome is no longer known.
            Directory.CreateDirectory(abs);
            var markerPath = Path.Combine(abs, OwnedScratch.ClaimMarkerFileName);
            var breadcrumb = new OwnedScratch.ClaimMarker(claimant.GoalId, claimant.ConversationId, (existing ?? claim).ClaimedUtc, input.Reason);
            var temporary = markerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(breadcrumb));
            try { File.Move(temporary, markerPath, overwrite: false); }
            catch (IOException)
            {
                File.Delete(temporary);
                if (!OwnedScratch.ClaimMatches(_claims.Find(physical) ?? claim, OwnedScratch.ReadClaim(abs), claimant))
                    throw new UnauthorizedAccessException($"'{relative}' was claimed by another goal first.");
            }
            var reported = Path.IsPathRooted(input.Root) ? abs : Path.GetRelativePath(_sandbox.Root, abs);
            return new Output { Path = reported, Created = created };
        });

    /// <summary>A refusal decided before anything was recorded or created: the exact reason, no physical action.</summary>
    private static Output Refusal(string reason) => new() { Error = reason };
}
