using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwarmCode.Hosting.Settings;
using SwarmCore.Agent.Procedures;

namespace SwarmCode.Hosting.Projects;

/// <summary>Host persistence for the shared procedure engine. CAS protects revisions across independent hosts.</summary>
public sealed class FileAppProcedureStore(SwarmCodeDataPaths paths) : IAgentProcedureStore
{
    private string? TaskDirectory { get; init; }
    private string DirectoryPath => TaskDirectory ?? Path.Combine(paths.RootDirectory, "app-procedures");
    internal static FileAppProcedureStore ForTask(SwarmCodeDataPaths paths, string id)
    {
        StorageIds.Validate(id);
        return new(paths) { TaskDirectory = Path.Combine(paths.SessionsDirectory, id + ".setup-procedures") };
    }

    internal static void DeleteTask(SwarmCodeDataPaths paths, string id)
    {
        var directory = new DirectoryInfo(ForTask(paths, id).DirectoryPath);
        if (!directory.Exists) return;
        if (!directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            foreach (var file in directory.EnumerateFiles()) file.Delete();
        directory.Delete(); // This store owns only direct files. Never descend into a linked or unexpected directory.
    }
    private string FilePath(AgentProcedureKey key) => Path.Combine(DirectoryPath,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(key)))) + ".json");

    public Task<AgentProcedureHistory?> GetAsync(AgentProcedureKey key, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var json = SettingsJsonFile.Read(FilePath(key));
        return Task.FromResult(json["history"]?.Deserialize<AgentProcedureHistory>(SettingsJsonFile.Json));
    }
    public Task<bool> CompareExchangeAsync(AgentProcedureKey key, long expectedVersion, AgentProcedureHistory replacement, CancellationToken ct = default)
        => CompareExchangeAsync(key, expectedVersion, replacement, () => true, ct);
    internal Task<bool> CompareExchangeAsync(AgentProcedureKey key, long expectedVersion, AgentProcedureHistory replacement,
        Func<bool> current, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (replacement.Key != key || replacement.Version != expectedVersion + 1) throw new ArgumentException("Invalid procedure revision.");
        return Task.FromResult(SettingsJsonFile.MutateIf(FilePath(key), json =>
        {
            var prior = json["history"]?.Deserialize<AgentProcedureHistory>(SettingsJsonFile.Json);
            if ((prior?.Version ?? 0) != expectedVersion || !current()) return false;
            json["history"] = JsonSerializer.SerializeToNode(replacement, SettingsJsonFile.Json);
            return true;
        }));
    }
    public Task<IReadOnlyList<AgentProcedureHistory>> ListAsync(string profileId, string agentId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(DirectoryPath))
            return Task.FromResult<IReadOnlyList<AgentProcedureHistory>>([]);

        var rows = new List<AgentProcedureHistory>();
        foreach (var path in Directory.EnumerateFiles(DirectoryPath, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var h = SettingsJsonFile.Read(path)["history"]?.Deserialize<AgentProcedureHistory>(SettingsJsonFile.Json);
                if (h?.Key.ProfileId == profileId && h.Key.AgentId == agentId)
                    rows.Add(h);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Isolate malformed or transient files so one damaged procedure does not hide valid procedures.
            }
        }
        return Task.FromResult<IReadOnlyList<AgentProcedureHistory>>(rows);
    }

    public IDisposable AcquireRunLease(string appId)
    {
        if (!Guid.TryParseExact(appId, "N", out _)) throw new ArgumentException("Invalid app identity.");
        Directory.CreateDirectory(DirectoryPath);
        try { return new FileStream(Path.Combine(DirectoryPath, appId + ".running"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new InvalidOperationException("This app is already starting or running in another Talavine Code window."); }
    }
}
