using System.Security.Cryptography;
using System.Text.Json;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding.Review;

namespace SwarmCode.Hosting;

/// <summary>Accessed only under the current task's checked catalog lease. The counter survives eviction.</summary>
internal sealed class TaskStructuredReviewStore(SwarmCodeDataPaths paths, WorkspaceSessionInfo session, string rootIdentity,
    string path, string? originalPath, GitReviewSide side)
{
    private sealed record Ledger(long Version, Dictionary<string, StructuredReviewState> Rows, long EvictedThrough = 0)
    {
        public StructuredReviewState At(string key) => Rows.GetValueOrDefault(key) ?? new(RunVersion: EvictedThrough, ViewedVersion: EvictedThrough);
    }
    private string Key => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        { session.Id, session.CreatedUtc, session.RepositoryRoot, session.WorkingRoot, session.TaskWorktree, rootIdentity, path, originalPath, side })));
    internal static string FileFor(SwarmCodeDataPaths paths, string task)
    {
        StorageIds.Validate(task);
        return Path.Combine(paths.SessionsDirectory, task + ".review-findings.json");
    }

    private Ledger Read()
    {
        var file = FileFor(paths, session.Id);
        try
        {
            if (new FileInfo(file).Length > 16 * 1024 * 1024) throw new InvalidDataException("The saved review file exceeds its size limit.");
            return AtomicJsonFile.Read<Ledger>(file) is { Version: >= 0, Rows.Count: <= 16 } ledger ? ledger
                : throw new InvalidDataException("The saved reviews could not be read.");
        }
        catch (FileNotFoundException) { return new(0, []); }
        catch (DirectoryNotFoundException) { return new(0, []); }
    }

    internal StructuredReviewState Observe() => Read().At(Key);
    internal StructuredReviewState Update(Func<StructuredReviewState, long, StructuredReviewState> change)
    {
        var ledger = Read();
        var key = Key;
        var next = checked(ledger.Version + 1);
        var state = change(ledger.At(key), next);
        if (ledger.Rows.Count == 16 && !ledger.Rows.ContainsKey(key))
        {
            ledger.Rows.Remove(ledger.Rows.MinBy(row => Math.Max(row.Value.ViewedVersion, row.Value.RunVersion)).Key);
            ledger = ledger with { EvictedThrough = next };
        }
        ledger.Rows[key] = state;
        AtomicJsonFile.Write(FileFor(paths, session.Id), ledger with { Version = next });
        return state;
    }
}
