using System.Net.Http.Json;
using System.Text.Json;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.Providers;

public partial class OpenRouterLlmProvider
{
    // Official protocol: https://openrouter.ai/docs/guides/overview/multimodal/image-generation
    // A single native raster, no remote URL following and no provider/model substitution.
    public async Task<LlmImageProviderResponse> GenerateImageAsync(LlmImageGenerationRequest request, string model,
        Dictionary<string, object>? executionSettings = null)
    {
        request.Validate();
        if (string.IsNullOrWhiteSpace(model)) throw new ArgumentException("An exact image model is required.");
        var ct = LlmReservedExecutionSettings.GetRequestCancellationToken(executionSettings);
        ct.ThrowIfCancellationRequested();
        using var client = HttpClientFactory.CreateClient();
        ApplyDefaultRequestHeaders(client, await GetApiKeyAsync().ConfigureAwait(false));
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/images")
        {
            Content = JsonContent.Create(new { model, prompt = request.Prompt, n = 1,
                aspect_ratio = request.AspectRatio, stream = false,
                provider = new { allow_fallbacks = false } })
        };
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var usage = new LlmResponse { Content = "Image generation response metadata.", Provider = ProviderName, Model = model,
            WasSuccessful = false, HttpStatusCode = (int)response.StatusCode };
        if (!response.IsSuccessStatusCode)
        {
            usage.ErrorMessage = $"Image provider returned HTTP {(int)response.StatusCode}.";
            return new(null, usage);
        }
        var maximumJsonBytes = checked(request.MaximumImageBytes * 4 / 3 + 256 * 1024);
        if (response.Content.Headers.ContentLength > maximumJsonBytes)
            throw new InvalidDataException("Image provider response exceeds the bounded contract.");
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[32 * 1024];
        while (true)
        {
            var read = await source.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > maximumJsonBytes) throw new InvalidDataException("Image provider response exceeds the bounded contract.");
            buffer.Write(chunk, 0, read);
        }
        using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
        return ParseImageResponse(document.RootElement, request, usage);
    }

    internal static LlmImageProviderResponse ParseImageResponse(JsonElement root, LlmImageGenerationRequest request, LlmResponse usage)
    {
        if (root.TryGetProperty("usage", out var measured) && measured.ValueKind == JsonValueKind.Object)
        {
            var inputPresent = measured.TryGetProperty("prompt_tokens", out var input) && input.TryGetInt32(out var inputTokens) && inputTokens >= 0;
            var outputPresent = measured.TryGetProperty("completion_tokens", out var output) && output.TryGetInt32(out var outputTokens) && outputTokens >= 0;
            usage.InputTokens = inputPresent ? input.GetInt32() : 0;
            usage.OutputTokens = outputPresent ? output.GetInt32() : 0;
            usage.TotalTokens = usage.InputTokens + usage.OutputTokens;
            if (measured.TryGetProperty("cost", out var cost) && cost.TryGetDecimal(out var dollars) && dollars >= 0)
            { usage.ProviderReportedCostUsd = dollars; usage.EstimatedCost = dollars; }
            usage.UsageMeasurementComplete = inputPresent && outputPresent && usage.ProviderReportedCostUsd.HasValue;
        }
        try
        {
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() != 1)
                throw new InvalidDataException("Image provider did not return exactly one native raster.");
            var item = data[0];
            if (!item.TryGetProperty("b64_json", out var encoded) || encoded.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Image provider returned no inline raster bytes.");
            var text = encoded.GetString()!;
            if (text.Length > checked((request.MaximumImageBytes + 2) / 3 * 4))
                throw new InvalidDataException("Image provider raster exceeds the byte limit.");
            var bytes = Convert.FromBase64String(text);
            if (bytes.Length == 0 || bytes.Length > request.MaximumImageBytes)
                throw new InvalidDataException("Image provider raster exceeds the byte limit.");
            var raster = InspectRaster(bytes);
            if (item.TryGetProperty("media_type", out var claimed) && claimed.GetString() != raster.MimeType)
                throw new InvalidDataException("Image provider raster MIME does not match its signature.");
            usage.WasSuccessful = true;
            return new(raster, usage);
        }
        catch (Exception error) when (error is InvalidDataException or FormatException or InvalidOperationException)
        {
            usage.WasSuccessful = false;
            usage.ErrorMessage = "Image output failed the native raster contract.";
            return new(null, usage); // Retain authoritative cost even for unusable output.
        }
    }

    internal static LlmGeneratedImage InspectRaster(byte[] bytes) => NativeRasterImagePolicy.InspectPng(bytes);
}
