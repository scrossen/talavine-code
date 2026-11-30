using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.LocalRuntime;

public enum OllamaToolProbeVerdict { Failed, Passed }

public sealed record OllamaToolProbeKey(string Endpoint, string Model, string Digest, int Revision)
{
    // Bump when the request, tool or pass criteria change.
    public const int CurrentRevision = 1;

    public static OllamaToolProbeKey Create(string endpoint, string model, string digest) => new(
        ManagedOllamaArtifact.EndpointKey(OllamaSetupClient.ValidateEndpoint(endpoint)),
        ManagedOllamaArtifact.ModelKey(OllamaSetupClient.NormalizeModel(model)),
        EmbeddingModelIdentity.NormalizeDigest(digest) ?? throw new ArgumentException("The installed model's digest is required.", nameof(digest)),
        CurrentRevision);
}

public sealed record OllamaToolProbeResult(OllamaToolProbeVerdict Verdict, DateTimeOffset CompletedUtc, TimeSpan Duration)
{
    public OllamaModelTest AsModelTest() => Verdict == OllamaToolProbeVerdict.Passed
        ? new(true, "Passed a real local tool-call test. Coding quality still depends on the task.", Duration)
        : new(false, "The model did not return the requested tool call. Try another model or update Ollama.", Duration);
}

public sealed record OllamaToolProbeEvidence(OllamaToolProbeKey Key, OllamaToolProbeResult Result);
