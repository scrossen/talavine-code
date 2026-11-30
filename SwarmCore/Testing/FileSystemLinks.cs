using System.Diagnostics;
using System.Runtime.InteropServices;
using Xunit;

namespace SwarmCore.Testing;

/// <summary>
/// Link creation for reparse-point tests. Symbolic links need a privilege (or developer
/// mode) on Windows; a directory junction does not, so directory-shaped cases fall back to
/// one there. Whether each kind of link can be made is probed once at discovery, and the
/// <see cref="FileLinkFactAttribute"/> / <see cref="DirectoryLinkFactAttribute"/> tests are
/// reported as Skipped with that reason when it cannot, never as a silent pass. A test that
/// was not skipped creates its link with <see cref="CreateFileLink"/> or
/// <see cref="CreateDirectoryLink"/>, which throw, so a link failure is a real failure.
/// Linked into test projects from SwarmCore/Testing.
/// </summary>
internal static class FileSystemLinks
{
    private static readonly Lazy<string?> FileLinkProbe =
        new(() => Probe(directory: false), LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<string?> DirectoryLinkProbe =
        new(() => Probe(directory: true), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Null when file symlinks can be created here; otherwise why not.</summary>
    public static string? FileLinkUnavailableReason => FileLinkProbe.Value;

    /// <summary>Null when a directory link (symlink or junction) can be created here; otherwise why not.</summary>
    public static string? DirectoryLinkUnavailableReason => DirectoryLinkProbe.Value;

    public static void CreateFileLink(string linkPath, string targetPath)
    {
        if (!TryCreateFileLink(linkPath, targetPath, out var reason))
            throw new InvalidOperationException(reason);
    }

    public static void CreateDirectoryLink(string linkPath, string targetPath)
    {
        if (!TryCreateDirectoryLink(linkPath, targetPath, out var reason))
            throw new InvalidOperationException(reason);
    }

    private static bool TryCreateFileLink(string linkPath, string targetPath, out string reason)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            reason = "";
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            reason = $"file symlink not permitted here ({ex.GetType().Name}: {ex.Message})";
            return false;
        }
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath, out string reason)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            reason = "";
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && TryCreateJunction(linkPath, targetPath))
            {
                reason = "";
                return true;
            }

            reason = $"directory link not permitted here ({ex.GetType().Name}: {ex.Message})";
            return false;
        }
    }

    private static string? Probe(bool directory)
    {
        var root = Path.Combine(Path.GetTempPath(), "swarmcore-skill-link-probe", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var target = Path.Combine(root, "target");
            var link = Path.Combine(root, "link");
            string reason;
            if (directory)
            {
                Directory.CreateDirectory(target);
                return TryCreateDirectoryLink(link, target, out reason) ? null : reason;
            }

            File.WriteAllText(target, "probe");
            return TryCreateFileLink(link, target, out reason) ? null : reason;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool TryCreateJunction(string linkPath, string targetPath)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                ArgumentList = { "/c", "mklink", "/J", linkPath, targetPath },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (process is null) return false;
            process.WaitForExit(10_000);
            return process.ExitCode == 0 && new DirectoryInfo(linkPath).Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Skipped at discovery, with the reason, when file symlinks cannot be created here.</summary>
public sealed class FileLinkFactAttribute : FactAttribute
{
    public FileLinkFactAttribute()
    {
        if (FileSystemLinks.FileLinkUnavailableReason is { } reason)
            Skip = "Reparse-point test skipped: " + reason;
    }
}

/// <summary>Skipped at discovery, with the reason, when no directory link can be created here.</summary>
public sealed class DirectoryLinkFactAttribute : FactAttribute
{
    public DirectoryLinkFactAttribute()
    {
        if (FileSystemLinks.DirectoryLinkUnavailableReason is { } reason)
            Skip = "Reparse-point test skipped: " + reason;
    }
}
