namespace SwarmCore.Abstractions.LlmRouting;

/// <summary>A scheduling deferral, never provider failure or permission for paid fallback.</summary>
public sealed class LocalInferenceBatteryPausedException() : OperationCanceledException(
    "Background local AI is paused while on battery. Pending work can resume when external power returns.");
