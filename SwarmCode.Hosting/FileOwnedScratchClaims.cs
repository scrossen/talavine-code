using System.Text.Json;
using SwarmCore.Missions;

namespace SwarmCode.Hosting;

/// <summary>
/// Profile-owned record of scratch claims (<c>owned-claims.json</c>). It lives outside every workspace and the host's file tools
/// refuse to write it (a protected host-state path), so a tool-path mistake cannot mint a claim; a shell or full-access native
/// lane still acts with the person's own authority. One writer (this host); every change is a load, mutate, atomic replace
/// under a process lock.
/// </summary>
public sealed class FileOwnedScratchClaims(SwarmCodeDataPaths paths) : IOwnedScratchClaims
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _path = Path.Combine(paths.RootDirectory, "owned-claims.json");
    private readonly object _gate = new();

    public OwnedScratchClaim? Find(string physicalPath)
    {
        lock (_gate) return Read().FirstOrDefault(claim => string.Equals(claim.Path, physicalPath, OwnedScratch.PathComparison));
    }

    public bool TryRecord(OwnedScratchClaim claim)
    {
        lock (_gate)
        {
            var claims = Read();
            var existing = claims.FirstOrDefault(c => string.Equals(c.Path, claim.Path, OwnedScratch.PathComparison));
            if (existing is not null) return existing.GoalId == claim.GoalId && existing.ConversationId == claim.ConversationId;
            claims.Add(claim);
            Write(claims);
            return true;
        }
    }

    public void Release(string physicalPath)
    {
        lock (_gate)
        {
            var claims = Read();
            if (claims.RemoveAll(c => string.Equals(c.Path, physicalPath, OwnedScratch.PathComparison)) > 0) Write(claims);
        }
    }

    private List<OwnedScratchClaim> Read()
    {
        if (!File.Exists(_path)) return [];
        List<OwnedScratchClaim> claims;
        try { claims = JsonSerializer.Deserialize<List<OwnedScratchClaim>>(File.ReadAllText(_path), Json) ?? []; }
        catch (JsonException) { throw new InvalidDataException("The saved scratch claims are unreadable; no claim can be trusted until the file is repaired."); }
        if (claims.Any(claim => claim is null || claim.Path is null || claim.GoalId is null || claim.ConversationId is null || claim.ClaimedUtc == default))
            throw new InvalidDataException("The saved scratch claims are incomplete; no claim can be trusted until the file is repaired.");
        return claims;
    }

    private void Write(List<OwnedScratchClaim> claims)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(claims, Json));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, _path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
