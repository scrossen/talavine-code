using System.Text.Json.Serialization;

namespace SwarmCore.Abstractions.LlmRouting;

/// <summary>One bounded native raster. The host owns artifact persistence and lifetime.</summary>
public sealed record LlmImageGenerationRequest(string Prompt)
{
    public string AspectRatio { get; init; } = "16:9";
    public int MaximumImageBytes { get; init; } = 12 * 1024 * 1024;
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Prompt) || Prompt.Length > 32_000)
            throw new ArgumentException("An image prompt of 1–32000 characters is required.");
        if (AspectRatio is not ("1:1" or "16:9" or "9:16" or "4:3" or "3:4" or "3:2" or "2:3"))
            throw new ArgumentException("The image aspect ratio is unsupported.");
        if (MaximumImageBytes is < 1 or > 12 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(MaximumImageBytes));
    }
}

public sealed record LlmGeneratedImage(
    [property: JsonIgnore] byte[] Bytes, string MimeType, int Width, int Height, string Sha256);

/// <summary>Binary output is deliberately excluded from JSON/model transcripts.</summary>
public sealed record LlmImageGenerationResult(
    string Provider, string Model, LlmGeneratedImage Image, decimal? ProviderReportedCostUsd,
    int InputTokens, int OutputTokens, bool UsageMeasurementComplete);

/// <summary>Optional provider protocol; unsupported providers fail before execution.</summary>
public interface ILlmImageGenerationProvider
{
    Task<LlmImageProviderResponse> GenerateImageAsync(LlmImageGenerationRequest request, string model,
        Dictionary<string, object>? executionSettings = null);
}

public sealed record LlmImageProviderResponse(LlmGeneratedImage? Image, LlmResponse Usage);

/// <summary>Read-only current price envelope for one text-to-image request; grants no model or spend authority.</summary>
public sealed record LlmImagePriceQuote(string Provider, string Model, decimal UpperBoundUsd,
    string PriceVersion, DateTime ObservedAtUtc);

public interface ILlmImagePricingProvider
{
    /// <summary>Fails closed when a conservative current native-image tariff cannot be established.</summary>
    Task<LlmImagePriceQuote> GetImagePriceQuoteAsync(string model, CancellationToken cancellationToken = default);
}
