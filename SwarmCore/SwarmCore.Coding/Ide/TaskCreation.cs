using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using SwarmCore.Coding.Agents;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Ide;

public sealed record TaskCreationCheckout(string Path, string Ref, string Commit, string Identity);
public sealed record TaskCreationPreview(string Workspace, string SourceId, TaskCheckout Destination,
    IReadOnlyList<TaskBranch> Branches, IReadOnlyList<TaskCreationCheckout> Checkouts);
public sealed record TaskCreationSelection(string SourceId, TaskCheckout Destination, string Mode,
    TaskBranch? Branch = null, TaskCreationCheckout? Checkout = null)
{
    public string Fingerprint(string workspace, string profileIdentity) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { profileIdentity, workspace, selection = this })));

    [System.Text.Json.Serialization.JsonIgnore]
    public bool Valid => SourceId is { Length: 64 } && SourceId.All(char.IsAsciiHexDigit)
        && Destination is { Path.Length: > 0 and <= IdeSelection.MaxPathChars, Ref.Length: <= 1024 }
        && Commit(Destination.Commit) && Mode switch
        {
            "local" => Branch is null && Checkout is null,
            "worktree" => Branch is { Ref.Length: > 0 and <= 1024 } && Commit(Branch.Commit) && Checkout is null,
            "existing" => Branch is null && Checkout is { Path.Length: > 0 and <= IdeSelection.MaxPathChars, Ref.Length: <= 1024,
                Identity.Length: 64 } && Checkout.Identity.All(char.IsAsciiHexDigit) && Commit(Checkout.Commit),
            _ => false,
        };

    private static bool Commit(string? value) => value is { Length: 40 or 64 } && value.All(char.IsAsciiHexDigit);
}

public sealed class TaskCreationException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

public interface IIdeTaskCreation
{
    Task<TaskCreationPreview> PreviewAsync(string workspace, CancellationToken ct);
    Task<IdeCompanionTask> CreateAsync(string workspace, Guid operationId, TaskCreationSelection selection, CancellationToken ct);
}

/// <summary>Bind physical directories, even when another checkout replaces one at the same pathname and commit.</summary>
public static class TaskCreationIdentity
{
    public static string Capture(params string[] directories) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(directories.Select(path =>
        {
            var physical = SandboxPathResolver.ResolvePhysicalPath(path);
            if (!Directory.Exists(physical)) throw new IOException("The selected checkout folder was removed.");
            return new { physical, fileId = DirectoryId(physical), birth = OperatingSystem.IsLinux() ? 0 : Directory.GetCreationTimeUtc(physical).Ticks };
        }).ToArray())));

    private static string DirectoryId(string path)
    {
        if (OperatingSystem.IsWindows())
            return WindowsFileIdentity.Get(path)?.ToString() ?? throw new IOException("Cannot identify the selected folder.");
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            // Linux statx has a stable ABI. Darwin's 64-bit stat starts with st_dev and st_ino at offsets 0 and 8.
            const int inodeAndBirth = 0x100 | 0x800;
            if (OperatingSystem.IsLinux() && statx(-100, path, 0, inodeAndBirth, buffer) == 0
                && (Marshal.ReadInt32(buffer) & inodeAndBirth) == inodeAndBirth)
                return $"{Marshal.ReadInt32(buffer,136)}:{Marshal.ReadInt32(buffer,140)}:{Marshal.ReadInt64(buffer,32)}:{Marshal.ReadInt64(buffer,80)}:{Marshal.ReadInt32(buffer,88)}";
            if ((OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst()) && stat(path, buffer) == 0)
                return $"{Marshal.ReadInt32(buffer)}:{Marshal.ReadInt64(buffer,8)}";
            throw new IOException("Cannot identify the selected folder.");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("libc")] private static extern int statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, IntPtr buffer);
    [DllImport("libc")] private static extern int stat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr buffer);
}
