using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SwarmCore.Coding.Ide;
using SwarmCore.Missions;

namespace SwarmCore.Coding.RepositorySearch;

internal static class RepositoryFileEvidence
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HashSet<string> Generated = new(StringComparer.OrdinalIgnoreCase)
    { ".git", ".next", ".venv", "bin", "build", "coverage", "dist", "node_modules", "obj", "__pycache__", "target" };
    private static readonly HashSet<string> Binary = new(StringComparer.OrdinalIgnoreCase)
    { ".7z", ".bmp", ".dll", ".exe", ".gif", ".ico", ".jpeg", ".jpg", ".mov", ".mp3", ".mp4", ".o", ".pdf", ".png", ".so", ".sqlite", ".webp", ".woff", ".woff2", ".zip" };

    public static string? WorkingRelativePath(RepositoryIndexSource source, string checkoutPath)
    {
        var prefix = Path.GetRelativePath(source.CheckoutRoot, source.WorkingRoot).Replace('\\', '/');
        if (prefix == ".") return checkoutPath;
        return checkoutPath.StartsWith(prefix + "/", PathComparison) ? checkoutPath[(prefix.Length + 1)..] : null;
    }

    public static RepositoryFileExclusion? PathExclusion(string relativePath)
    {
        if (relativePath.Length is 0 or > 512 || Path.IsPathRooted(relativePath) || relativePath.Contains('\\')
            || relativePath.Contains(':') || relativePath.Contains('\uFFFD') || relativePath.Any(char.IsControl))
            return RepositoryFileExclusion.Unreadable;
        var segments = relativePath.Split('/');
        if (segments.Any(part => part is "" or "." or "..")) return RepositoryFileExclusion.Unreadable;
        if (segments.Take(segments.Length - 1).Any(Generated.Contains)) return RepositoryFileExclusion.Generated;
        return Binary.Contains(Path.GetExtension(relativePath)) ? RepositoryFileExclusion.Binary : null;
    }

    public static RepositoryFileExclusion? AncestorExclusion(string root, string relativePath,
        Dictionary<string, RepositoryFileExclusion?>? checkedDirectories = null)
    {
        var full = Path.GetFullPath(relativePath, root);
        if (!EditorPathPolicy.IsUnder(full, root)) return RepositoryFileExclusion.Linked;
        return Check(Path.GetDirectoryName(full)!);

        RepositoryFileExclusion? Check(string directory)
        {
            if (string.Equals(directory, root, PathComparison)) return null;
            if (checkedDirectories is not null && checkedDirectories.TryGetValue(directory, out var previous)) return previous;
            var exclusion = Check(Path.GetDirectoryName(directory)!);
            if (exclusion is null)
            {
                var info = new DirectoryInfo(directory);
                if (info.LinkTarget is not null || (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                    exclusion = RepositoryFileExclusion.Linked;
                else if (Path.Exists(Path.Combine(directory, ".git"))) exclusion = RepositoryFileExclusion.Submodule;
            }
            if (checkedDirectories is not null) checkedDirectories[directory] = exclusion;
            return exclusion;
        }
    }

    internal sealed record Capture(RepositoryIndexedFile? File, RepositoryFileExclusion? Exclusion, long BytesRead, string? Text = null);

    public static async Task<Capture> ReadAsync(
        string root, string relativePath, int maxBytes, long remainingBytes, CancellationToken ct, bool includeText = false, bool explicitReference = false)
    {
        if (PathExclusion(relativePath) is { } invalid && !(explicitReference && invalid == RepositoryFileExclusion.Generated))
            return new(null, invalid, 0);
        var full = Path.GetFullPath(relativePath, root);
        if (!EditorPathPolicy.IsUnder(full, root)) return new(null, RepositoryFileExclusion.Linked, 0);

        var read = 0;
        try
        {
            if (AncestorExclusion(root, relativePath) is { } boundary) return new(null, boundary, 0);
            if (!string.Equals(full, SandboxPathResolver.ResolvePhysicalPath(full), PathComparison))
                return new(null, RepositoryFileExclusion.Linked, 0);
            var info = new FileInfo(full);
            if (info.LinkTarget is not null || (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                return new(null, RepositoryFileExclusion.Linked, 0);
            if (!info.Exists) return new(null, RepositoryFileExclusion.Missing, 0);
            using var handle = Open(full);
            if (handle is null || handle.IsInvalid) return new(null, RepositoryFileExclusion.Unreadable, 0);
            if (!OpenedAt(handle, full)) return new(null, RepositoryFileExclusion.Linked, 0);
            var length = RandomAccess.GetLength(handle);
            if (length > maxBytes) return new(null, RepositoryFileExclusion.TooLarge, 0);
            if (length > remainingBytes) return new(null, RepositoryFileExclusion.Limit, 0);

            var buffer = ArrayPool<byte>.Shared.Rent(checked((int)length + 1));
            try
            {
                // The extra byte detects a file that grew during this read without crossing the file-size budget.
                while (read <= length)
                {
                    var count = await RandomAccess.ReadAsync(handle, buffer.AsMemory(read, (int)length + 1 - read), read, ct).ConfigureAwait(false);
                    if (count == 0) break;
                    read += count;
                }
                if (read != length || !OpenedAt(handle, full) || AncestorExclusion(root, relativePath) is not null
                    || !string.Equals(full, SandboxPathResolver.ResolvePhysicalPath(full), PathComparison))
                    return new(null, RepositoryFileExclusion.Unreadable, read);
                if (Array.IndexOf(buffer, (byte)0, 0, read) >= 0) return new(null, RepositoryFileExclusion.Binary, read);
                string? text = null;
                try
                {
                    if (includeText) text = Utf8.GetString(buffer, 0, read);
                    else _ = Utf8.GetCharCount(buffer, 0, read);
                }
                catch (DecoderFallbackException) { return new(null, RepositoryFileExclusion.Binary, read); }
                if (text is { Length: > 0 } && text[0] == '\uFEFF') text = text[1..];
                return new(new(relativePath, Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, read))), read), null, read, text);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        { return new(null, RepositoryFileExclusion.Unreadable, read); }
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static SafeFileHandle? Open(string full)
    {
        if (OperatingSystem.IsWindows())
            return File.OpenHandle(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
        var flags = OperatingSystem.IsLinux() ? 0x800 | 0x20000 | 0x80000 // NONBLOCK | NOFOLLOW | CLOEXEC
            : OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst() ? 0x4 | 0x100 | 0x1000000 : 0;
        if (flags == 0) return null;
        var descriptor = OpenUnix(full, flags);
        return descriptor < 0 ? null : new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
    }

    internal static bool OpenedAt(SafeFileHandle handle, string expected)
    {
        string? actual = null;
        if (OperatingSystem.IsWindows()) actual = WindowsFileIdentity.TryCanonicalize(handle);
        else if (OperatingSystem.IsLinux()) actual = new FileInfo($"/proc/self/fd/{handle.DangerousGetHandle().ToInt32()}").LinkTarget;
        else if (OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst())
        {
            var path = new byte[1024];
            const int getPath = 50;
            if (GetPath(handle, getPath, path) == 0 && Array.IndexOf(path, (byte)0) is > 0 and var length)
                actual = Encoding.UTF8.GetString(path, 0, length);
        }
        return actual is not null && string.Equals(actual, expected, PathComparison);
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenUnix([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int GetPath(SafeFileHandle handle, int operation, byte[] path);
}
