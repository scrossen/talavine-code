using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SwarmCore.Coding.Comparison;

namespace SwarmCode.Hosting.Comparison;

/// <summary>
/// Append-only, privacy-safe store of side-by-side winner picks under <see cref="SwarmCodeDataPaths.ComparisonWinsPath"/>.
/// Never stores prompts or answers—only routes, Context Engine state, blind flag, metrics, and chosen winner.
/// </summary>
public sealed class FileSideBySideWinStore
{
    private const int MaxRetainedEntries = 500;
    private const int CompactionThreshold = 600;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly object _gate = new();

    public FileSideBySideWinStore(SwarmCodeDataPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _path = paths.ComparisonWinsPath;
    }

    public void Record(SideBySideWinEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var line = JsonSerializer.Serialize(entry, Json);
        lock (_gate)
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.WriteLine(line);
            }
            CompactIfOversizedUnlocked();
        }
    }

    private void CompactIfOversizedUnlocked()
    {
        if (!File.Exists(_path)) return;
        var entries = LoadAllUnlocked();
        if (entries.Count <= CompactionThreshold) return;

        var retained = entries.Skip(entries.Count - MaxRetainedEntries).ToArray();
        var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                foreach (var item in retained)
                    writer.WriteLine(JsonSerializer.Serialize(item, Json));
            }
            File.Move(tmp, _path, overwrite: true);
        }
        catch (IOException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }
    }

    public Task RecordAsync(SideBySideWinEntry entry, CancellationToken ct = default)
        => Task.Run(() => Record(entry), ct);

    public IReadOnlyList<SideBySideWinEntry> LoadAll()
    {
        lock (_gate) return LoadAllUnlocked();
    }

    private List<SideBySideWinEntry> LoadAllUnlocked()
    {
        if (!File.Exists(_path)) return [];
        var entries = new List<SideBySideWinEntry>();
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var item = JsonSerializer.Deserialize<SideBySideWinEntry>(line, Json);
                if (item is not null) entries.Add(item);
            }
            catch (JsonException) { }
        }
        return entries;
    }

    public SideBySideWinSummary ReadSummary() => SideBySideWinSummary.Summarize(LoadAll());

    public Task<SideBySideWinSummary> ReadSummaryAsync(CancellationToken ct = default)
        => Task.Run(ReadSummary, ct);
}
