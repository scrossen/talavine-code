namespace SwarmCore.Coding.Computer;

/// <summary>Generic Chrome clients, including other local hosts, must not act through a preview's private debugging endpoint.</summary>
internal static class PreviewBrowserReservation
{
    // The owned listener serves both browser and individual page WebSockets on multiple loopback aliases.
    private static string Name(string endpoint) => "Local\\TalavineCodePreviewPort-" + new Uri(endpoint).Port;

    public static IDisposable Hold(string endpoint)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Preview endpoint ownership is unavailable.");
        return new EventWaitHandle(false, EventResetMode.ManualReset, Name(endpoint));
    }

    public static void CheckGeneric(string endpoint)
    {
        if (!OperatingSystem.IsWindows() || !EventWaitHandle.TryOpenExisting(Name(endpoint), out var reservation)) return;
        reservation.Dispose();
        throw new ComputerOperationException("This browser belongs to a task preview. Use that task's preview controls.");
    }
}
