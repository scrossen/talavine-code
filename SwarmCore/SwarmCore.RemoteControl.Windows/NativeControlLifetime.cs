namespace SwarmCore.RemoteControl.Windows;

/// <summary>
/// A native reference's lifetime token, not its reusable lookup key. The adapter supplies native liveness and
/// equality evidence. This object owns no extra native reference; it shares its containing remembered entry's life.
/// </summary>
internal sealed class NativeControlLifetime<T>(T element, string? instanceId = null)
{
    public T Element { get; } = element;
    public string InstanceId { get; } = instanceId ?? Guid.NewGuid().ToString("N");

    public static NativeControlLifetime<T> Observe(T element, NativeControlLifetime<T>? previous,
        Func<T, T, bool> sameLiveNativeElement) => new(element,
            previous is not null && sameLiveNativeElement(previous.Element, element) ? previous.InstanceId : null);
}

/// <summary>Native parent/equality operations are supplied by the adapter. Limits bound additional reads, not an in-flight native call.</summary>
internal static class NativeControlAncestry
{
    public static bool Reaches<T>(T element, T root, Func<T, T?> parent, Func<T, T, bool> same) where T : class
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var current = element;
        for (var depth = 0; depth < 64 && System.Diagnostics.Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(1); depth++)
        {
            if (same(current, root)) return true;
            current = parent(current);
            if (current is null) return false;
        }
        return false;
    }
}
