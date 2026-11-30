using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;

namespace SwarmCore.Coding.Agents;

/// <summary>
/// One JSON file per agent under a host directory, replaced atomically. The team writes only records its own
/// instance owns. A checked file baseline and directory lease reject competing writers and delete-then-save races.
/// </summary>
public sealed class JsonFileAgentTeamStore(string directory) : IAgentTeamStore
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, string?> _baselines = new(StringComparer.Ordinal);
    private readonly HashSet<string> _deleted = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public string Directory { get; } = Path.GetFullPath(directory);

    public async Task<IReadOnlyList<AgentRecord>> LoadAsync(CancellationToken ct)
    {
        if (!System.IO.Directory.Exists(Directory)) return [];
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var lease = await LeaseAsync(ct).ConfigureAwait(false);
            var records = new List<AgentRecord>();
            foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.json"))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var bytes = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
                    if (JsonSerializer.Deserialize<AgentRecord>(bytes, Json) is { } record
                        && AgentIds.IsValid(record.Id) && Path.GetFileNameWithoutExtension(file) == record.Id)
                    {
                        records.Add(record);
                        _baselines[record.Id] = Convert.ToHexString(SHA256.HashData(bytes));
                    }
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { /* skip an unreadable record */ }
            }
            return records;
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(AgentRecord record, CancellationToken ct)
    {
        var path = PathFor(record.Id);
        System.IO.Directory.CreateDirectory(Directory);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using var lease = await LeaseAsync(ct).ConfigureAwait(false);
            await CheckBaselineAsync(record.Id, path, ct).ConfigureAwait(false);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(record, Json);
            await using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
            _baselines[record.Id] = Convert.ToHexString(SHA256.HashData(bytes));
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            finally { _gate.Release(); }
        }
    }

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        var path = PathFor(id);
        System.IO.Directory.CreateDirectory(Directory);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var lease = await LeaseAsync(ct).ConfigureAwait(false);
            await CheckBaselineAsync(id, path, ct).ConfigureAwait(false);
            if (File.Exists(path)) File.Delete(path);
            _deleted.Add(id);
        }
        finally { _gate.Release(); }
    }

    private async Task CheckBaselineAsync(string id, string path, CancellationToken ct)
    {
        var actual = File.Exists(path) ? Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false))) : null;
        if (_deleted.Contains(id) || actual != _baselines.GetValueOrDefault(id))
            throw new InvalidOperationException("The saved agent changed or was deleted. Reload before writing it.");
    }

    // One small lock file belongs to this profile's agent store for its lifetime, not one file per retry.
    private async Task<FileStream> LeaseAsync(CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(Path.Combine(Directory, ".write.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (started.Elapsed < TimeSpan.FromSeconds(5))
            { await Task.Delay(20, ct).ConfigureAwait(false); }
        }
    }

    private string PathFor(string id)
    {
        if (!AgentIds.IsValid(id)) throw new ArgumentException("Invalid agent id.", nameof(id));
        return Path.Combine(Directory, id + ".json");
    }
}

/// <summary>Agent ids are conversation ids: 1-128 ASCII letters, digits, '-', '_' or '.', no leading '.', no "..".</summary>
public static class AgentIds
{
    public static bool IsValid(string? id)
        => !string.IsNullOrEmpty(id) && id.Length <= 128 && id[0] != '.' && !id.Contains("..", StringComparison.Ordinal)
           && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
