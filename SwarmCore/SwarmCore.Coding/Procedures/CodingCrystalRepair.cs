using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwarmCore.Agent.Procedures;

namespace SwarmCore.Coding.Procedures;

public sealed partial class CodingCrystalService
{
    /// <summary>A failed preflight ran no steps. Rebind an unambiguous content-identical sibling
    /// and let the normal verifier authorize, execute and CAS-promote a child revision.</summary>
    public async Task<CrystalRunResult> ReplayWithRepairAsync(string scopeRoot, string slug, JsonObject? inputs,
        ICrystalHost host, CancellationToken ct, long? expectedVersion = null)
    {
        var scope = ScopeIdFor(scopeRoot);
        var failed = await _runtime.ReplayAsync(scope, slug, inputs, host, ct, expectedVersion).ConfigureAwait(false);
        if (failed.FailureCode != "precondition_failed" || failed.RepairPacket is not { FailedRevisionId: { } parent } packet
            || packet.ObservedOutcomes.Count != 0 || host.ResolveWorkspacePath is not { } resolve) return failed;
        var history = await _store.GetAsync(_runtime.KeyFor(scope, slug), ct).ConfigureAwait(false);
        if (history?.Version != failed.HistoryVersion || history.ActiveRevisionId is not null) return failed;
        var previous = history.Revisions.SingleOrDefault(r => r.Id == parent);
        if (previous?.LearnedTrigger is null || previous.VerifiedFileHashes is null) return failed;
        var document = packet.PreviousDefinition;
        var missing = previous.VerifiedFileHashes.Where(pair =>
            resolve(pair.Key) is { } path && !File.Exists(path)).ToArray();
        if (missing.Length != 1) return failed;
        var (oldPath, digest) = missing[0];
        string? replacement;
        try { replacement = await FindRenamedSiblingAsync(oldPath, digest, resolve, ct).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return failed; }
        if (replacement is null) return failed;
        var repaired = document with
        {
            Preconditions = document.Preconditions?.Select(p => p.Path == oldPath && p.Kind == CrystalPreconditionKind.FileExists
                ? p with { Path = replacement, Sha256 = digest } : p).ToArray(),
            Steps = document.Steps.Select(s => RebindFile(s, oldPath, replacement)).ToArray()
        };
        // Decline unsupported path encodings, e.g. --config=old.json. Do not discover a
        // partial rewrite by executing earlier steps of a multi-step workflow.
        if (repaired.Steps.SequenceEqual(document.Steps)
            || repaired.Steps.Any(step => HasStalePath(System.Text.Json.JsonSerializer.SerializeToNode(step), oldPath, replacement)))
            return failed;
        return await _runtime.LearnAndVerifyAsync(scope, repaired, inputs, host, ct, history.Version, parent,
            learnedTrigger: previous.LearnedTrigger).ConfigureAwait(false);
    }

    private static bool HasStalePath(JsonNode? node, string oldPath, string replacement) => node switch
    {
        JsonObject obj => obj.Any(pair => HasStalePath(pair.Value, oldPath, replacement)),
        JsonArray array => array.Any(value => HasStalePath(value, oldPath, replacement)),
        JsonValue value when value.TryGetValue<string>(out var text) =>
            text.Replace('\\', '/').Replace(replacement, "", StringComparison.Ordinal)
                .Contains(oldPath, StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private static async Task<string?> FindRenamedSiblingAsync(string relative, string digest,
        Func<string, string?> resolve, CancellationToken ct)
    {
        if (resolve(relative) is not { } previous || Path.GetDirectoryName(previous) is not { } directory
            || !Directory.Exists(directory)) return null;
        string? found = null;
        long remaining = 16 * 1024 * 1024;
        int inspected = 0;
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            ct.ThrowIfCancellationRequested();
            if (++inspected > 512) return null;
            var name = Path.GetFileName(path);
            if (!string.Equals(Path.GetExtension(name), Path.GetExtension(relative), StringComparison.OrdinalIgnoreCase)
                || !Regex.IsMatch(name, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]*\z")) continue;
            var candidate = relative[..(relative.LastIndexOf('/') + 1)] + name;
            if (resolve(candidate) is not { } safe || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) continue;
            await using var stream = File.OpenRead(safe);
            if ((remaining -= stream.Length) < 0) return null;
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)) != digest) continue;
            if (found is not null) return null;
            found = candidate;
        }
        return found;
    }

    private static CrystalStep RebindFile(CrystalStep step, string oldPath, string replacement)
    {
        var args = step.Arguments.DeepClone().AsObject();
        var changed = false;
        string RewriteCommand(string command)
        {
            if (!CrystalStructuralDiffer.TryTokenizeCommandWithSpans(command, out var tokens)) return command;
            foreach (var token in tokens.Skip(1).Reverse())
            {
                if (token.UnquotedText != oldPath && token.UnquotedText != "./" + oldPath) continue;
                var original = command[token.Start..token.End];
                command = command[..token.Start] + original.Replace(oldPath, replacement, StringComparison.Ordinal) + command[token.End..];
                changed = true;
            }
            return command;
        }
        var bindings = step.Bindings;
        if (step.ToolId == "shell.exec")
        {
            if (args["command"] is JsonValue command) args["command"] = RewriteCommand(command.GetValue<string>());
            if (args["argumentList"] is JsonArray list)
                for (int i = 0; i < list.Count; i++)
                    if ((string?)list[i] == oldPath) { list[i] = replacement; changed = true; }
            bindings = bindings?.Select(b => b.TargetPointer == "/command" && b.Template is { } template
                ? b with { Template = RewriteCommand(template) } : b).ToArray();
        }
        else if (step.ToolId == "fs.read_file" && (string?)args["path"] == oldPath)
        {
            args["path"] = replacement;
            changed = true;
        }
        return changed ? step with { Arguments = args, Bindings = bindings } : step;
    }
}
