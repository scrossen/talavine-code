namespace SwarmCore.Abstractions;

/// <summary>Marks a hosted startup service that registers capabilities for explicitly requested work.
/// Its startup must not dispatch work, resume tasks or start a background maintenance loop.</summary>
public interface IRuntimeCapabilityRegistration { }
