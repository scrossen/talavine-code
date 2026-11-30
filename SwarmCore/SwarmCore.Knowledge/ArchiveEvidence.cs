using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SwarmCore.Knowledge;

public sealed record ArchiveMemberLocation(int Entry, string Name, string Sha256);
public sealed record ArchiveEvidenceMember(IReadOnlyList<ArchiveMemberLocation> Location, byte[] Bytes)
{
    public string Name => Location[^1].Name;
    public string Sha256 => Location[^1].Sha256;
    public string Locator => JsonSerializer.Serialize(Location);
}

/// <summary>Visits every ZIP member, including nested archives and duplicate names.
/// Entry names are evidence labels, never filesystem paths. Hosts own authorization
/// and leaf readers. No entry-count, aggregate-size or nesting cutoff certifies a
/// partial archive as complete; cancellation and decoding failures propagate.</summary>
public static class ArchiveEvidence
{
    public static bool IsArchive(string name) => string.Equals(Path.GetExtension(name), ".zip", StringComparison.OrdinalIgnoreCase);

    public static async IAsyncEnumerable<ArchiveEvidenceMember> ReadAsync(byte[] original,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var stack = new Stack<Frame>();
        try
        {
            ct.ThrowIfCancellationRequested();
            stack.Push(new(original, []));
            while (stack.TryPeek(out var frame))
            {
                ct.ThrowIfCancellationRequested();
                if (frame.Next == frame.Archive.Entries.Count)
                {
                    stack.Pop().Dispose();
                    continue;
                }
                var entry = frame.Archive.Entries[frame.Next++];
                // Keep ordinal positions, including directories, so duplicate paths
                // remain distinguishable and locators refer to the original ZIP.
                if (entry.FullName.EndsWith('/') && entry.Length == 0) continue;
                byte[] bytes;
                try
                {
                    await using var input = entry.Open();
                    using var output = new MemoryStream();
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                    bytes = output.ToArray();
                    if (bytes.LongLength != entry.Length || Crc32(bytes) != entry.Crc32)
                        throw new InvalidDataException("Archive member length or CRC does not match its directory record.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new InvalidDataException($"Cannot read archive entry {frame.Next}: {JsonSerializer.Serialize(entry.FullName)}.", ex);
                }
                var location = frame.Location.Append(new ArchiveMemberLocation(frame.Next, entry.FullName,
                    Convert.ToHexStringLower(SHA256.HashData(bytes)))).ToArray();
                if (IsArchive(entry.FullName))
                {
                    // Explicit stack avoids process-stack overflow for deep nesting.
                    try { stack.Push(new(bytes, location)); }
                    catch (InvalidDataException ex)
                    { throw new InvalidDataException($"Nested archive is unreadable: {JsonSerializer.Serialize(location)}.", ex); }
                }
                else yield return new(location, bytes);
            }
        }
        finally { while (stack.TryPop(out var frame)) frame.Dispose(); }
    }

    public static async Task<string> ReadTextAsync(byte[] original,
        Func<ArchiveEvidenceMember, CancellationToken, Task<string>> readMember, CancellationToken ct = default)
    {
        var text = new StringBuilder("[ZIP archive: member names and ordinals are container locators, not rendered page numbers.]\n");
        var members = 0;
        await foreach (var member in ReadAsync(original, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            text.AppendLine("[Archive member: " + member.Locator + "]");
            try
            {
                var content = member.Bytes.Length == 0 ? "[Empty member: zero original bytes]"
                    : await readMember(member, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(content)) throw new InvalidDataException("Member produced no readable content.");
                text.AppendLine(content).AppendLine("[End archive member]");
                members++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { throw new InvalidDataException($"Archive review is incomplete at {member.Locator}: {ex.Message}", ex); }
        }
        if (members == 0) text.AppendLine("[Archive contains no file members]");
        return text.ToString();
    }

    private sealed class Frame : IDisposable
    {
        private readonly MemoryStream stream;
        public ZipArchive Archive { get; }
        public ArchiveMemberLocation[] Location { get; }
        public int Next { get; set; }
        public Frame(byte[] bytes, ArchiveMemberLocation[] location)
        {
            stream = new(bytes, writable: false);
            try { Archive = new(stream, ZipArchiveMode.Read, leaveOpen: true); }
            catch { stream.Dispose(); throw; }
            Location = location;
        }
        public void Dispose() { Archive.Dispose(); stream.Dispose(); }
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        var value = (uint)i;
        for (var bit = 0; bit < 8; bit++) value = (value & 1) == 0 ? value >> 1 : (value >> 1) ^ 0xedb88320u;
        return value;
    }).ToArray();
    private static uint Crc32(byte[] bytes)
    {
        var value = uint.MaxValue;
        foreach (var b in bytes) value = CrcTable[(value ^ b) & 255] ^ (value >> 8);
        return ~value;
    }
}
