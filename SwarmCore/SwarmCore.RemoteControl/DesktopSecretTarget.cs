namespace SwarmCore.RemoteControl;

/// <summary>A host-owned code-signing requirement, never taken from a tool argument or window text.</summary>
public sealed record DesktopSecretRequirement(string MacCodeRequirement);

/// <summary>Short-lived native destination evidence. A fresh native check is required at delivery.</summary>
public sealed record DesktopSecretTarget(long WindowHandle, int ProcessId, long ProcessStartTicks,
    string RuntimeKey, string InstanceId, DesktopSecretRequirement Requirement, long ObservedTimestamp);

/// <summary>No secret, window text or native error text is included in a secret-delivery receipt.</summary>
public sealed record DesktopSecretDelivery(bool Succeeded, bool Dispatched, string Status);
