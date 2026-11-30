using System.Diagnostics;
using System.Net;
using SwarmCore.Abstractions.Processes;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCore.Coding.Projects;

public sealed partial class CodingAppRuntime
{
    public sealed record PreviewProcess(Guid Invocation, Uri Url, int ProcessId, DateTime ProcessStartedUtc,
        int ListenerId, DateTime ListenerStartedUtc, Action Check, Func<Task> StopAsync, Task Completion);

    /// <summary>Starts a new launch and returns after readiness. Cancellation during opening also drains its own process.</summary>
    public async Task<PreviewProcess> OpenPreviewAsync(CodingAppProject app, string approvedPlan,
        Func<CancellationToken, Task> authorize, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("Task preview cannot verify the local listener owner on this platform.");
        var run = new Run { Preview = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (!_runs.TryAdd(app.Id, run))
            {
                run.Dispose();
                throw new InvalidOperationException("This preview launch is already in progress.");
            }
        }
        _ = Task.Run(() => RunAsync(app, run, approvedPlan, authorize, CancellationToken.None));
        try { return await run.Preview.Task.WaitAsync(ct).ConfigureAwait(false); }
        catch { await StopRunAsync(run).ConfigureAwait(false); throw; }
    }

    private static async Task StopRunAsync(Run run)
    {
        try { run.Stop.Cancel(); } catch (ObjectDisposedException) { }
        await run.Task.ConfigureAwait(false);
    }

    private PreviewProcess CreatePreviewProcess(Run run, Process? launcher, ChildProcessLifetimeContainment? containment, Uri url)
    {
        if (launcher is null || containment is null) throw new InvalidOperationException("The launch process could not be identified.");
        var started = launcher.StartTime.ToUniversalTime();
        var listener = ReadListener(url, containment);
        void Check()
        {
            lock (_lifecycle)
            {
                if (run.Stop.IsCancellationRequested || run.Task.IsCompleted || launcher.HasExited
                    || listener != ReadListener(url, containment))
                    throw new InvalidOperationException("The preview process or its listener changed. Open a new preview.");
            }
        }
        return new(run.Invocation, url, launcher.Id, started, listener.Id, listener.StartedUtc, Check,
            () => StopRunAsync(run), run.Task);
    }

    private static (int Id, DateTime StartedUtc) ReadListener(Uri url, ChildProcessLifetimeContainment containment)
    {
        var listeners = SystemLocalPortListenerSource.Instance.GetListenerOwners(url.Port);
        var ids = listeners?.Select(row => row.ProcessId).Distinct().ToList();
        if (ids?.Count != 1 || !listeners!.Any(row => IPAddress.IsLoopback(row.Endpoint.Address)
            || row.Endpoint.Address.Equals(IPAddress.Any) || row.Endpoint.Address.Equals(IPAddress.IPv6Any)))
            throw new InvalidOperationException("The preview port does not have one verified local listener.");
        using var owner = Process.GetProcessById(ids[0]);
        if (!containment.OwnsProcess(owner)) throw new InvalidOperationException("Another process owns the preview port.");
        return (owner.Id, owner.StartTime.ToUniversalTime());
    }
}
