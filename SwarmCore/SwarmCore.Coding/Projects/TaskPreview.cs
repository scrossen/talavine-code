namespace SwarmCore.Coding.Projects;

public enum TaskPreviewViewport { Desktop, Mobile }
public sealed record TaskPreviewBinding(string ProfileId, string TaskId, string BindingId, string WorkingRoot, string CheckoutIdentity);
public sealed record TaskPreviewPlan(TaskPreviewBinding Binding, string? ApprovedPlan);
public sealed record TaskPreviewRun(TaskPreviewBinding Binding, Guid RunId, int ProcessId, DateTime ProcessStartedUtc, string Origin, string TargetId)
{
    public int ListenerId { get; init; }
    public DateTime ListenerStartedUtc { get; init; }
}
public sealed record TaskPreviewPoint(string ObservationId, double X, double Y);
public sealed record TaskPreviewElement(string Tag, string Role, string Label, double X, double Y, double Width, double Height);
public sealed record TaskPreviewFrame(TaskPreviewRun Run, TaskPreviewViewport Viewport, string ObservationId, DateTimeOffset CapturedAt,
    string Location, int Width, int Height, byte[] Png, TaskPreviewElement? Element);

/// <summary>One isolated read-only browser target. Dispose releases the target and its private browsing context.</summary>
public interface ITaskPreviewBrowser : IAsyncDisposable
{
    Task<string> OpenAsync(Uri url, CancellationToken ct);
    Task CheckAsync(TaskPreviewRun run, CancellationToken ct);
    Task CheckObservationAsync(TaskPreviewFrame frame, CancellationToken ct);
    Task<TaskPreviewFrame> CaptureAsync(TaskPreviewRun run, TaskPreviewViewport viewport, TaskPreviewPoint? point,
        TaskPreviewFrame? previous, CancellationToken ct);
}
