using System.Diagnostics;
using System.Text;
using SwarmCore.Abstractions.Processes;

namespace SwarmCore.Coding.Agents;

/// <summary>Durable identity of the process that reserved a new checkout for a snapshot.</summary>
public sealed record TaskWorktreeSnapshotOwner(string OperationId, string Machine, int ProcessId, long StartedUtcTicks)
{
    public static TaskWorktreeSnapshotOwner CurrentProcess()
    {
        using var process = Process.GetCurrentProcess();
        return new(Guid.NewGuid().ToString("N"), Environment.MachineName, process.Id, process.StartTime.ToUniversalTime().Ticks);
    }

    internal bool IsValid => ProcessId > 0 && StartedUtcTicks > 0 && Guid.TryParseExact(OperationId, "N", out _)
        && string.Equals(Machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase);

    internal bool DefinitelyExited()
    {
        if (!IsValid) return false;
        try
        {
            using var process = Process.GetProcessById(ProcessId);
            return process.HasExited || process.StartTime.ToUniversalTime().Ticks != StartedUtcTicks;
        }
        catch (ArgumentException) { return true; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
}

/// <summary>Owns the new checkout's Git index and ref reservations until the catalog publishes the task.</summary>
internal sealed class TaskSnapshotCheckoutFence : IDisposable
{
    private readonly string _index;
    private readonly string _marker;
    private readonly string _markerText;
    private readonly IChildProcess _refs;
    private bool _disposed;

    private TaskSnapshotCheckoutFence(string index, string marker, string markerText, string privateIndex, IChildProcess refs)
        => (_index, _marker, _markerText, PrivateIndex, _refs) = (index, marker, markerText, privateIndex, refs);

    public string PrivateIndex { get; }

    public static async Task<TaskSnapshotCheckoutFence> AcquireAsync(string root, string expectedCommit,
        TaskWorktreeSnapshotOwner owner, CancellationToken ct)
    {
        if (!owner.IsValid || owner.ProcessId != Environment.ProcessId || owner.DefinitelyExited())
            throw new InvalidOperationException("The snapshot's publication owner changed. Review the current changes again.");
        var index = await TaskWorktreeFastForward.IndexPathAsync(root, ct).ConfigureAwait(false);
        if (File.Exists(index) && File.GetAttributes(index).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("The new checkout's Git index uses a filesystem link.");
        var marker = index + ".lock";
        var privateIndex = PrivateIndexPath(index, owner);
        var prepared = privateIndex + ".owner";
        var text = MarkerText(owner);
        IChildProcess? refs = null;
        try
        {
            await using (var reservation = new FileStream(prepared, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                await reservation.WriteAsync(Encoding.ASCII.GetBytes(text), ct).ConfigureAwait(false);
            File.Move(prepared, marker, overwrite: false);
            refs = await TaskWorktreeFastForward.HoldHeadAsync(root, expectedCommit, ct).ConfigureAwait(false);
            if (File.Exists(index)) File.Copy(index, privateIndex, overwrite: false);
            return new(index, marker, text, privateIndex, refs);
        }
        catch
        {
            try { if (refs is not null) TaskWorktreeFastForward.AbortHeldHead(refs); }
            finally
            {
                DeleteOwnedMarker(prepared, text);
                if (OwnsMarker(marker, text))
                {
                    File.Delete(privateIndex);
                    DeleteOwnedMarker(marker, text);
                }
            }
            throw;
        }
    }

    // Call under the catalog lease so a second host cannot retire the marker while this caller is checking it.
    public static async Task<bool> TryRecoverAsync(string root, string expectedCommit, TaskWorktreeSnapshotOwner owner, CancellationToken ct,
        bool reclaim = true)
    {
        if (!Guid.TryParseExact(owner.OperationId, "N", out _)) return false;
        var index = await TaskWorktreeFastForward.IndexPathAsync(root, ct).ConfigureAwait(false);
        var marker = index + ".lock";
        var text = MarkerText(owner);
        var privateIndex = PrivateIndexPath(index, owner);
        var prepared = privateIndex + ".owner";
        var privateLock = privateIndex + ".lock";
        bool Reserved() => Path.Exists(marker) || Path.Exists(privateLock) || Path.Exists(privateIndex) || Path.Exists(prepared);
        if (!Reserved()) return true;
        if (!reclaim || !owner.DefinitelyExited() || Path.Exists(privateLock)) return false;
        if (!Path.Exists(marker))
        {
            if (Path.Exists(privateIndex)) return false;
            DeleteOwnedMarker(prepared, text);
            return !Reserved();
        }
        // A Git child may still be finishing after its host exited. Leave it and any unexpected path alone.
        if (!OwnsMarker(marker, text) || (Path.Exists(prepared) && !OwnsMarker(prepared, text))
            || Directory.Exists(privateIndex) || new FileInfo(privateIndex).LinkTarget is not null) return false;
        var refs = await TaskWorktreeFastForward.HoldHeadAsync(root, expectedCommit, ct).ConfigureAwait(false);
        try
        {
            if (!OwnsMarker(marker, text) || Path.Exists(privateLock)) return false;
            File.Delete(privateIndex);
            DeleteOwnedMarker(prepared, text);
        }
        finally { TaskWorktreeFastForward.AbortHeldHead(refs); }
        DeleteOwnedMarker(marker, text);
        return !Reserved();
    }

    public void CheckOwnership()
    {
        if (_disposed || _refs.HasExited || !OwnsMarker(_marker, _markerText))
            throw new InvalidOperationException("The new checkout's Git reservation changed. Its files were kept.");
    }

    public void PublishIndex()
    {
        CheckOwnership();
        if (File.Exists(PrivateIndex)) File.Move(PrivateIndex, _index, overwrite: true);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { TaskWorktreeFastForward.AbortHeldHead(_refs); }
        finally
        {
            if (OwnsMarker(_marker, _markerText))
            {
                File.Delete(PrivateIndex);
                DeleteOwnedMarker(_marker, _markerText);
            }
        }
    }

    private static bool OwnsMarker(string path, string expected)
    {
        var file = new FileInfo(path);
        return file.Exists && file.Length == expected.Length && !file.Attributes.HasFlag(FileAttributes.ReparsePoint)
            && File.ReadAllBytes(path).AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(expected));
    }

    private static string PrivateIndexPath(string index, TaskWorktreeSnapshotOwner owner) => index + ".task-snapshot-" + owner.OperationId;
    private static string MarkerText(TaskWorktreeSnapshotOwner owner) => "Talavine task snapshot " + owner.OperationId + "\n";

    private static void DeleteOwnedMarker(string path, string expected)
    {
        if (OwnsMarker(path, expected)) File.Delete(path);
    }
}
