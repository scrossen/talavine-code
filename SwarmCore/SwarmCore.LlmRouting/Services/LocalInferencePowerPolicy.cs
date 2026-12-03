using System.Runtime.InteropServices;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.Services;

/// <summary>Machine power admission shared by desktop apps, helpers and direct provider calls.</summary>
public sealed class LocalInferencePowerPolicy
{
    private readonly Func<PowerSource> _readPower;
    private readonly TimeSpan _pollInterval;
    public static LocalInferencePowerPolicy Default { get; } = new(ReadPowerSource);

    public LocalInferencePowerPolicy(Func<PowerSource> readPower, TimeSpan? pollInterval = null)
    {
        ArgumentNullException.ThrowIfNull(readPower);
        _readPower = readPower;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(2);
        if (_pollInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(pollInterval));
    }

    public void CheckAdmission(LlmInteractivity interactivity)
    {
        if (interactivity != LlmInteractivity.UserWaiting && _readPower() == PowerSource.Battery)
            throw new LocalInferenceBatteryPausedException();
    }

    /// <summary>Wait without invoking a provider or changing the selected route.</summary>
    public async Task WaitForExternalPowerAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        while (_readPower() == PowerSource.Battery)
            await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
    }

    public IDisposable Protect(LlmInteractivity interactivity, CancellationToken caller, out CancellationToken token)
    {
        caller.ThrowIfCancellationRequested();
        CheckAdmission(interactivity);
        if (interactivity == LlmInteractivity.UserWaiting)
        {
            token = caller;
            return new Noop();
        }
        var source = CancellationTokenSource.CreateLinkedTokenSource(caller);
        var timer = new Timer(_ =>
        {
            try { if (_readPower() == PowerSource.Battery) source.Cancel(); }
            catch (ObjectDisposedException) { }
        }, null, TimeSpan.Zero, _pollInterval);
        token = source.Token;
        return new Protection(timer, source);
    }

    public static PowerSource ReadPowerSource()
    {
        try { return ReadNativePowerSource(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            return PowerSource.Unknown;
        }
    }

    private static PowerSource ReadNativePowerSource()
    {
        if (OperatingSystem.IsWindows())
            return GetSystemPowerStatus(out var status) ? status.AcLineStatus switch
            { 0 => PowerSource.Battery, 1 => PowerSource.Plugged, _ => PowerSource.Unknown } : PowerSource.Unknown;
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst())
        {
            var info = IOPSCopyPowerSourcesInfo();
            if (info == IntPtr.Zero) return PowerSource.Unknown;
            try
            {
                var kind = IOPSGetProvidingPowerSourceType(info);
                var bytes = new byte[128];
                if (kind == IntPtr.Zero || !CFStringGetCString(kind, bytes, bytes.Length, 0x08000100))
                    return PowerSource.Unknown;
                var value = System.Text.Encoding.UTF8.GetString(bytes).TrimEnd('\0');
                return value switch { "Battery Power" => PowerSource.Battery, "AC Power" => PowerSource.Plugged, _ => PowerSource.Unknown };
            }
            finally { CFRelease(info); }
        }
        return PowerSource.Unknown;
    }

    private sealed class Noop : IDisposable { public void Dispose() { } }
    private sealed class Protection(Timer timer, CancellationTokenSource source) : IDisposable
    {
        public void Dispose() { timer.Dispose(); source.Dispose(); }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus
    {
        public byte AcLineStatus, BatteryFlag, BatteryPercent, Saver;
        public uint LifeTime, FullLifeTime;
    }
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerStatus status);
    [DllImport("/System/Library/Frameworks/IOKit.framework/IOKit")] private static extern IntPtr IOPSCopyPowerSourcesInfo();
    [DllImport("/System/Library/Frameworks/IOKit.framework/IOKit")] private static extern IntPtr IOPSGetProvidingPowerSourceType(IntPtr info);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")] private static extern void CFRelease(IntPtr value);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFStringGetCString(IntPtr value, byte[] buffer, nint size, uint encoding);
}
