using System.Security.Cryptography;
using System.Text;

namespace SwarmCore.Agent.Runtime;

/// <summary>A host-selected exact document revision. A model can select only its id, never another path.</summary>
public sealed record DeclaredTextResource(string Id, string Title, string Path, string Sha256, long MaximumBytes = 524_288);
public sealed record DeclaredTextResourceScope(int SchemaVersion, Guid WorkspaceId, Guid CycleId, IReadOnlyList<DeclaredTextResource> Resources);
public sealed record DeclaredTextResourceContent(string Id, string Title, string Location, string Sha256, string Text);

public static class DeclaredTextResourceReader
{
    public static void Validate(DeclaredTextResourceScope scope)
    {
        if (scope.SchemaVersion != 1 || scope.WorkspaceId == Guid.Empty || scope.CycleId == Guid.Empty || scope.Resources is null || scope.Resources.Count > 200
            || scope.Resources.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != scope.Resources.Count
            || scope.Resources.Any(r => string.IsNullOrWhiteSpace(r.Id) || r.Id.Length > 120 || string.IsNullOrWhiteSpace(r.Title)
                || r.Title.Length > 1000 || string.IsNullOrWhiteSpace(r.Path) || r.Path.Length > 4000 || !System.IO.Path.IsPathFullyQualified(r.Path) || r.Sha256 is null || r.Sha256.Length != 64
                || r.Sha256.Any(c => !Uri.IsHexDigit(c)) || r.MaximumBytes is <= 0 or > 524_288))
            throw new InvalidOperationException("The declared text-resource grant is invalid.");
    }

    public static async Task<DeclaredTextResourceContent> ReadAsync(DeclaredTextResourceScope scope, string resourceId, CancellationToken ct)
    {
        Validate(scope);
        var resource = scope.Resources.SingleOrDefault(r => r.Id == resourceId)
            ?? throw new UnauthorizedAccessException("This resource id is not granted to the goal.");
        RejectLinks(resource.Path);
        var info = new FileInfo(resource.Path);
        if (!info.Exists || info.Length > resource.MaximumBytes) throw new IOException("The declared document is missing or too large.");
        var bytes = await File.ReadAllBytesAsync(resource.Path, ct);
        if (bytes.LongLength > resource.MaximumBytes || bytes.Contains((byte)0)) throw new IOException("The declared resource is not a bounded UTF-8 document.");
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(hash, resource.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The declared document changed. The host must grant its current revision before reading it.");
        return new(resource.Id, resource.Title, resource.Path, hash, new UTF8Encoding(false, true).GetString(bytes));
    }

    public static async Task<DeclaredTextResource?> CaptureAsync(string title, string path, CancellationToken ct)
    {
        if (!System.IO.Path.IsPathFullyQualified(path) || !File.Exists(path)) return null;
        RejectLinks(path); var info = new FileInfo(path);
        if (info.Length > 524_288) return null;
        var bytes = await File.ReadAllBytesAsync(path, ct);
        if (bytes.Length > 524_288 || bytes.Contains((byte)0)) return null;
        try { _ = new UTF8Encoding(false, true).GetString(bytes); } catch (DecoderFallbackException) { return null; }
        var full = System.IO.Path.GetFullPath(path);
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full))).ToLowerInvariant()[..24];
        return new(id, title, full, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    private static void RejectLinks(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        for (FileSystemInfo? item = new FileInfo(full); item is not null; item = item is FileInfo file ? file.Directory : ((DirectoryInfo)item).Parent)
            if (item.Exists && (item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("A declared document cannot traverse a linked path.");
    }
}
