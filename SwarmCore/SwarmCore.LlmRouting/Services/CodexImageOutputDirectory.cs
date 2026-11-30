using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.Services;

/// <summary>
/// Windows owned-output adapter. The host first admits the controlled CLI home and supplies its existing
/// decoded-pixel validator. This adapter never reads authentication, guesses attachment URLs or resizes originals.
/// Accepted byte limits do not claim to limit the native tool's physical writes.
/// </summary>
internal sealed class CodexImageOutputDirectory : IDisposable
{
    private readonly string _home, _threadId, _threadDirectory;
    private readonly List<(SafeFileHandle Handle, string Path)> _directories = new();
    private readonly object _lifetime = new();
    private int _readers;
    private bool _disposed;

    internal CodexImageOutputDirectory(string admittedHome, string threadId)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("This host needs an equivalent secure native-output adapter.");
        CodexImageJobProtocol.RequireId(threadId);
        if (!Path.IsPathFullyQualified(admittedHome)) throw new ArgumentException("The host must supply its admitted absolute CLI home.");
        _home = Path.GetFullPath(admittedHome); _threadId = threadId;
        _threadDirectory = Path.Combine(_home, "generated_images", threadId);
        try
        {
            HoldAncestors(_home);
            var generated = Path.Combine(_home, "generated_images");
            Directory.CreateDirectory(generated); HoldDirectory(generated);
            // CreateDirectory is intentionally exclusive for this exact native thread. An old output is never adopted.
            if (!CreateDirectoryW(_threadDirectory, IntPtr.Zero))
                throw new IOException("The native thread output already exists or could not be owned.");
            HoldDirectory(_threadDirectory);
        }
        catch { Dispose(); throw; }
    }

    internal async Task<LlmGeneratedImage> ReadOriginalAsync(CodexImageJobOutput output, int maximumBytes,
        Func<byte[], LlmGeneratedImage> validateDecodedOriginal, CancellationToken ct)
    {
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RequireDirectories();
            _readers++;
        }
        try
        {
            var accepted = await ReadOriginalCoreAsync(output, maximumBytes, validateDecodedOriginal, ct).ConfigureAwait(false);
            lock (_lifetime)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ct.ThrowIfCancellationRequested();
                RequireDirectories();
                return accepted;
            }
        }
        finally
        {
            lock (_lifetime)
                if (--_readers == 0 && _disposed) CloseDirectories();
        }
    }

    private async Task<LlmGeneratedImage> ReadOriginalCoreAsync(CodexImageJobOutput output, int maximumBytes,
        Func<byte[], LlmGeneratedImage> validateDecodedOriginal, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(validateDecodedOriginal);
        if (maximumBytes is < 1 or > 12 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        if (output.ThreadId != _threadId) throw new UnauthorizedAccessException("Another native thread cannot supply this job's pixels.");
        CodexImageJobProtocol.RequireId(output.TurnId); CodexImageJobProtocol.RequireId(output.ItemId);
        var expected = Path.Combine(_threadDirectory, output.ItemId + ".png");
        if (output.SavedPath is { } path && (!Path.IsPathFullyQualified(path) || !SamePath(path, expected)))
            throw new UnauthorizedAccessException("The typed native image points outside its exact owned call output.");
        await using var file = output.SavedPath is not null
            ? new FileStream(expected, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous) : null;
        byte[] bytes;
        if (file is not null)
        {
            RequireHandle(file.SafeFileHandle, expected, directory: false);
            if (file.Length is < 1 || file.Length > maximumBytes) throw new InvalidDataException("The native image exceeds its accepted original-byte limit.");
            bytes = new byte[checked((int)file.Length)]; await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            RequireHandle(file.SafeFileHandle, expected, directory: false);
        }
        else bytes = DecodeInline(output.InlineBase64, maximumBytes);
        if (!string.IsNullOrEmpty(output.InlineBase64)
            && !bytes.AsSpan().SequenceEqual(DecodeInline(output.InlineBase64, maximumBytes)))
            throw new InvalidDataException("Inline and saved native image originals disagree.");
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        // Existing host codec validation may decompress bounded rows; keep that CPU work off a UI dispatcher.
        var accepted = await Task.Run(() => validateDecodedOriginal(bytes.ToArray()), ct).ConfigureAwait(false);
        if (accepted.MimeType != "image/png" || accepted.Sha256 != hash || !accepted.Bytes.AsSpan().SequenceEqual(bytes))
            throw new InvalidDataException("The image validator changed the original pixels or their proof.");
        if (file is not null) RequireHandle(file.SafeFileHandle, expected, directory: false);
        return accepted;
    }

    private static byte[] DecodeInline(string? encoded, int maximumBytes)
    {
        if (string.IsNullOrEmpty(encoded) || encoded.Length > ((long)maximumBytes + 2) / 3 * 4)
            throw new InvalidDataException("No bounded inline original was supplied.");
        var bytes = Convert.FromBase64String(encoded);
        if (bytes.Length is < 1 || bytes.Length > maximumBytes) throw new InvalidDataException("The inline image exceeds its accepted original-byte limit.");
        return bytes;
    }

    private void HoldAncestors(string path)
    {
        for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            HoldDirectory(current);
    }

    private void HoldDirectory(string path)
    {
        RejectLinks(path);
        var handle = CreateFileW(path, 0x80, 0x1 | 0x2, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid) { handle.Dispose(); throw new IOException("The native image directory could not be leased."); }
        try { RequireHandle(handle, path, directory: true); _directories.Add((handle, path)); }
        catch { handle.Dispose(); throw; }
    }

    private static void RejectLinks(string path)
    {
        for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("A linked directory cannot own native image outputs.");
    }

    private static void RequireHandle(SafeFileHandle handle, string expected, bool directory)
    {
        var name = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, name, (uint)name.Capacity, 0);
        if (length is 0 || length >= name.Capacity || !GetFileInformationByHandle(handle, out var info)
            || (info.Attributes & 0x400) != 0 || directory && (info.Attributes & 0x10) == 0
            || !directory && (info.Links != 1 || (info.Attributes & 0x10) != 0))
            throw new UnauthorizedAccessException("The native output handle has no exact regular-file identity.");
        var actual = name.ToString();
        if (actual.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) actual = @"\\" + actual[8..];
        else if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) actual = actual[4..];
        if (!SamePath(actual, expected)) throw new UnauthorizedAccessException("The native output handle changed its physical location.");
    }

    private static bool SamePath(string left, string right) => Path.GetFullPath(left).Equals(Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
    public void Dispose()
    {
        lock (_lifetime)
        {
            if (_disposed) return;
            _disposed = true;
            if (_readers == 0) CloseDirectories();
        }
        // Profile job history owns retention. Never delete an uncertain original in a read/dispose path.
    }

    private void RequireDirectories()
    {
        foreach (var (handle, path) in _directories) RequireHandle(handle, path, directory: true);
    }

    private void CloseDirectories()
    {
        foreach (var (handle, _) in _directories.AsEnumerable().Reverse()) handle.Dispose();
        _directories.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Information
    {
        public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out Information information);
}
