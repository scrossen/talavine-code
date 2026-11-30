using System.Security.Cryptography;
using System.Text.Json;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding.Commands;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace SwarmCode.Hosting;

// Reads and compare/exchanges run under the same cross-process catalog lease as deletion and dispatch.
internal sealed class TaskProjectCommandStore(SwarmCodeDataPaths paths, TaskCommandBinding binding)
{
    private string FileName => FileFor(paths, binding.TaskId);
    internal static string FileFor(SwarmCodeDataPaths paths, string id)
    {
        StorageIds.Validate(id);
        return Path.Combine(paths.SessionsDirectory, id + ".project-commands.json");
    }

    private static string Hash(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private string Key(ProjectCommandCandidate c) => Hash(new { paths.RootDirectory, binding.TaskId, binding.CreatedUtc,
        binding.DirectoryIdentity, binding.WorkingDirectory, binding.Worktree, c.RelativeDirectory, c.Id });
    private Dictionary<string, SavedTaskProjectCommand> Entries()
    {
        try { return AtomicJsonFile.Read<Dictionary<string, SavedTaskProjectCommand>>(FileName) ?? throw new InvalidDataException("Cannot read saved command definitions."); }
        catch (FileNotFoundException) { return []; }
    }

    public TaskProjectCommandRevision Load(ProjectCommandCandidate candidate)
        => Read(candidate, Entries().GetValueOrDefault(Key(candidate)));

    private TaskProjectCommandRevision Read(ProjectCommandCandidate candidate, SavedTaskProjectCommand? entry)
        => TaskProjectCommandRevision.Observe(candidate, Key(candidate), entry, binding.WorkingDirectory);

    public TaskProjectCommandRevision RequireCurrent(TaskProjectCommandRevision expected, ProjectCommandCandidate candidate)
    {
        var current = Load(candidate);
        current.RequireBaseline(expected);
        current.RequireRunnable();
        return current;
    }

    public TaskProjectCommandRevision Save(TaskProjectCommandRevision expected, ProjectCommandCandidate candidate, TaskProjectCommandDefinition definition)
    {
        // Copy caller-owned lists once. Persist precisely the checked argument and environment arrays.
        definition = definition with { Arguments = definition.Arguments.ToArray(), EnvironmentReferences = definition.EnvironmentReferences.ToArray() };
        definition.Check(candidate.DisplayName);
        var entries = Entries();
        var key = Key(candidate);
        var current = Read(candidate, entries.GetValueOrDefault(key));
        current.RequireBaseline(expected);
        if (entries.Count >= 256 && !entries.ContainsKey(key)) throw new InvalidOperationException("This task already has 256 command definitions.");
        var (_, identity) = definition.ObserveDirectory(binding.WorkingDirectory);
        var entry = new SavedTaskProjectCommand(checked(current.Revision + 1), candidate.MetadataFingerprint, identity, definition);
        entries[key] = entry;
        AtomicJsonFile.Write(FileName, entries);
        return Read(candidate, entry);
    }

}
