using System.Diagnostics;
using SwarmCore.RemoteControl.Mac.Native;

namespace SwarmCore.RemoteControl.Mac;

public sealed partial class MacDesktopAutomation
{
    public static DesktopSecretRequirement CurrentProcessRequirement() => MacCodeIdentity.CurrentRequirement();
    public DesktopSecretTarget InspectSecretTarget(long windowHandle, string runtimeKey, string instanceId, DesktopSecretRequirement requirement)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            EnsureAccessibility();
            var key = ParseKey(runtimeKey);
            using var process = Process.GetProcessById(key.Pid);
            var target = new DesktopSecretTarget(windowHandle, key.Pid, process.StartTime.ToUniversalTime().Ticks,
                runtimeKey, instanceId, requirement, Stopwatch.GetTimestamp());
            using var element = new CfRef(RequireSecretElement(target));
            return target;
        }
    }

    public DesktopSecretDelivery DeliverSecret(DesktopSecretTarget target, string value)
    {
        if (target.ProcessId == Environment.ProcessId)
            return DesktopUiMutation.Run(_uiDispatcher, _gate, () => DeliverSecretOnThread(target, value));
        return DeliverSecretOnThread(target, value);
    }

    private DesktopSecretDelivery DeliverSecretOnThread(DesktopSecretTarget target, string value)
    {
        var dispatched = false;
        try
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                EnsureAccessibility();
                if (value.Length is < 1 or > 4096) return new(false, false, "invalid-secret-length");
                using var element = new CfRef(RequireSecretElement(target));
                // The AX reference is the original native instance. No global keyboard fallback, clipboard,
                // value readback, retry or submit is allowed on this path.
                using var text = new CfRef(Cf.CreateString(value));
                dispatched = true;
                var status = AX.AXUIElementSetAttributeValue(element.Value, _names["AXValue"], text.Value);
                return status == AX.kAXErrorSuccess
                    ? new(true, true, "issued-not-verified")
                    : new(false, true, "native-secret-delivery-refused");
            }
        }
        catch { return new(false, dispatched, "secret-destination-unavailable-or-changed"); }
    }

    /// <summary>Returns an owned reference only after every admission check; caller must release it.</summary>
    private nint RequireSecretElement(DesktopSecretTarget target)
    {
        if (Stopwatch.GetElapsedTime(target.ObservedTimestamp) is var age && (age < TimeSpan.Zero || age > TimeSpan.FromSeconds(15)))
            throw new DesktopAutomationException("The secret destination expired; observe it again.", FailureCategories.ControlGone);
        var key = ParseKey(target.RuntimeKey);
        CheckWindow(target.WindowHandle, key, target.RuntimeKey);
        using var process = Process.GetProcessById(target.ProcessId);
        if (key.Pid != target.ProcessId || process.StartTime.ToUniversalTime().Ticks != target.ProcessStartTicks
            || RequireWindowEntry((uint)target.WindowHandle).Pid != target.ProcessId
            || !MacCodeIdentity.Matches(target.ProcessId, target.Requirement.MacCodeRequirement))
            throw new DesktopAutomationException("The signed secret destination does not match.", FailureCategories.Permission);
        if (Resolve(key, target.RuntimeKey) is not { } resolved)
            throw new DesktopAutomationException("The secret field is no longer available.", FailureCategories.ControlGone);
        var element = resolved.Element;
        try
        {
            if (AX.AXUIElementGetPid(element, out var pid) != AX.kAXErrorSuccess || pid != target.ProcessId
                || string.IsNullOrEmpty(target.InstanceId) || ExistingInstance(key.WindowId, target.RuntimeKey, element) != target.InstanceId
                || ReadString(element, "AXSubrole") != "AXSecureTextField" || ReadBool(element, "AXEnabled") != true
                || !IsSettable(element, "AXValue"))
                throw new DesktopAutomationException("The destination must be the original enabled, settable native password field.", FailureCategories.Unsupported);
            // Native identity reads can block; reject a late result and a process replacement before delivery.
            if (Stopwatch.GetElapsedTime(target.ObservedTimestamp) > TimeSpan.FromSeconds(15) || process.HasExited
                || process.StartTime.ToUniversalTime().Ticks != target.ProcessStartTicks)
                throw new DesktopAutomationException("The secret destination changed during verification.", FailureCategories.ControlGone);
            return element;
        }
        catch { CF.Release(element); throw; }
    }
}
