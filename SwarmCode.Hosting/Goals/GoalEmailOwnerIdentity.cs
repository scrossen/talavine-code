using System.Security.Cryptography;
using System.Text;

namespace SwarmCode.Hosting.Goals;

/// <summary>One non-secret device-local marker per OS user, outside portable Code profile data.</summary>
internal static class GoalEmailOwnerIdentity
{
    private static readonly Lazy<string> LocalOwner = new(ReadOrCreate, LazyThreadSafetyMode.ExecutionAndPublication);
    internal static string ForProfile(string root) => Bind(root, LocalOwner.Value);
    internal static string Bind(string root, string localOwner) => Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes(localOwner + "\n" + Path.GetFullPath(root))));

    private static string ReadOrCreate() => ReadOrCreateAt(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SwarmCore", "goal-email-owner"));

    internal static string ReadOrCreateAt(string directory)
    {
        var lockName = "SwarmCodeEmailOwner" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(directory))));
        using var mutex = new Mutex(false, lockName);
        var held = false;
        try
        {
            try { held = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { held = true; }
            if (!held) throw new IOException("The email execution-owner marker is busy.");
            return ReadOrCreateLocked(directory);
        }
        finally { if (held) mutex.ReleaseMutex(); }
    }

    private static string ReadOrCreateLocked(string directory)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = Path.Combine(directory, "owner.id");
        string Read()
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("The email execution-owner marker must be a local regular file.");
            var value = File.ReadAllText(path).Trim();
            if (value.Length != 32 || value.Any(c => !Uri.IsHexDigit(c))) throw new InvalidDataException("The email execution-owner marker is invalid; it was not replaced.");
            return value;
        }
        if (File.Exists(path)) return Read();
        var temporary = Path.Combine(directory, ".owner-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N"))); stream.Flush(true);
            }
            // Publish fully written bytes without replacing a competing process's identity.
            try { File.Move(temporary, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { }
            return Read();
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
