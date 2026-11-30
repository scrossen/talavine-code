using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

[assembly: InternalsVisibleTo("SwarmCore.Missions.Tests")]

namespace SwarmCore.Missions;

/// <summary>Ephemeral input-admission evidence. Raw frames and hashes never enter diagnostics.</summary>
internal sealed class BrowserLayoutSnapshot
{
    private readonly string[] frames;

    // Preserve the existing byte-for-byte admission fingerprint.
    public string Fingerprint { get; }

    public BrowserLayoutSnapshot(IEnumerable<string> frames)
    {
        this.frames = frames.ToArray();
        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", this.frames))));
    }

    public BrowserLayoutChangeKind ChangesFrom(BrowserLayoutSnapshot before)
    {
        if (Fingerprint == before.Fingerprint) return BrowserLayoutChangeKind.None;
        try
        {
            var previous = Project(before.frames);
            var next = Project(frames);
            var changes = BrowserLayoutChangeKind.None;
            for (var i = 0; i < previous.Length; i++)
                if (!previous[i].AsSpan().SequenceEqual(next[i]))
                    changes |= (BrowserLayoutChangeKind)(1 << i);
            return changes == BrowserLayoutChangeKind.None ? BrowserLayoutChangeKind.Unknown : changes;
        }
        catch (Exception)
        {
            // Analysis is best effort and must never replace a guard failure or its action envelope.
            return BrowserLayoutChangeKind.Unknown;
        }
    }

    private static byte[][] Project(IReadOnlyList<string> frames)
    {
        // Classification must be cheaper than accepting arbitrary page-sized diagnostic payloads.
        // This limit affects diagnostics only; admission still uses every original fingerprint byte.
        if (frames.Count > 64 || frames.Sum(frame => (long)frame.Length) > 2 * 1024 * 1024)
            throw new JsonException();
        var hashes = Enumerable.Range(0, 6).Select(_ => IncrementalHash.CreateHash(HashAlgorithmName.SHA256)).ToArray();
        try
        {
            foreach (var frame in frames)
            {
                using var document = JsonDocument.Parse(frame);
                var root = document.RootElement;
                if (root.GetArrayLength() != 8) throw new JsonException();
                if (root[7].GetArrayLength() > 4096) throw new JsonException();
                foreach (var hash in hashes) hash.AppendData([255]); // Frame/order boundary, outside JSON UTF-8.
                Append(hashes[0], root[0]); Append(hashes[0], root[1]);
                for (var i = 2; i < 7; i++) Append(hashes[1], root[i]);
                foreach (var node in root[7].EnumerateArray())
                {
                    if (node.GetArrayLength() != 16) throw new JsonException();
                    for (var i = 2; i < 6; i++) Append(hashes[i], node[0]);
                    Append(hashes[2], node[1]); Append(hashes[2], node[2]);
                    for (var i = 3; i < 7; i++) Append(hashes[3], node[i]);
                    for (var i = 7; i < 13; i++) Append(hashes[4], node[i]);
                    for (var i = 13; i < 16; i++) Append(hashes[5], node[i]);
                }
            }
            return hashes.Select(h => h.GetHashAndReset()).ToArray();
        }
        finally { foreach (var hash in hashes) hash.Dispose(); }

        static void Append(IncrementalHash hash, JsonElement value)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(value.GetRawText()));
            hash.AppendData([0]); // JSON cannot contain a literal NUL.
        }
    }
}
