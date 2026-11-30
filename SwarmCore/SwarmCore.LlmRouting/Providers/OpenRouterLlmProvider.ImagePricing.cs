using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.Providers;

public partial class OpenRouterLlmProvider
{
    /// <summary>Public exact-model metadata only. Fresh on each request; no inference, credential or usage mutation.</summary>
    public async Task<LlmImagePriceQuote> GetImagePriceQuoteAsync(string model, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(model) || model.Length > 256 || !model.Contains('/')
            || model.Split('/').Any(p => p.Length == 0 || p is "." or "..")
            || model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '-' or '_' or '.' or ':')))
            throw new ArgumentException("An exact provider-qualified image model id is required.", nameof(model));
        var modelPath = string.Join('/', model.Split('/').Select(Uri.EscapeDataString));
        var uri = $"{BaseUrl}/models/{modelPath}/endpoints";
        using var client = HttpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(15);
        using var message = new HttpRequestMessage(HttpMethod.Get, uri);
        message.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        message.Headers.Accept.ParseAdd("application/json");
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        const int maximumBytes = 256 * 1024;
        if (response.Content.Headers.ContentLength > maximumBytes) throw new InvalidDataException("Image price metadata exceeds its bound.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream(); var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > maximumBytes) throw new InvalidDataException("Image price metadata exceeds its bound.");
            buffer.Write(chunk, 0, read);
        }
        var bytes = buffer.ToArray();
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            var bound = ReadImagePriceUpperBound(document.RootElement, model);
            var versionInput = Encoding.UTF8.GetBytes("openrouter-native-image-price/v1\n" + uri + "\n");
            var version = Convert.ToHexString(SHA256.HashData(versionInput.Concat(bytes).ToArray())).ToLowerInvariant();
            return new(ProviderName, model, bound, version, DateTime.UtcNow);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or OverflowException or KeyNotFoundException)
        { throw new InvalidDataException("Image pricing metadata does not establish a conservative exact-model tariff.", error); }
    }

    internal static decimal ReadImagePriceUpperBound(JsonElement root, string model)
    {
        var data = root.TryGetProperty("data", out var wrapped) ? wrapped : root;
        if (data.GetProperty("id").GetString() != model
            || !data.GetProperty("architecture").GetProperty("output_modalities").EnumerateArray().Any(p => p.GetString() == "image"))
            throw new InvalidDataException("Image pricing metadata does not describe the exact image model.");
        var endpoints = data.GetProperty("endpoints");
        if (endpoints.ValueKind != JsonValueKind.Array || endpoints.GetArrayLength() is < 1 or > 128)
            throw new InvalidDataException("Image pricing metadata has no bounded endpoint set.");
        decimal highest = 0;
        foreach (var endpoint in endpoints.EnumerateArray())
        {
            var context = PositiveBound(endpoint, "context_length");
            var output = endpoint.TryGetProperty("max_completion_tokens", out var completion) && completion.ValueKind != JsonValueKind.Null
                ? PositiveBound(endpoint, "max_completion_tokens") : context;
            if (output > context) throw new InvalidDataException("Image output token bounds are inconsistent.");
            var pricing = endpoint.GetProperty("pricing");
            if (pricing.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Image pricing tariff is missing.");
            var rates = new Dictionary<string, decimal>(StringComparer.Ordinal);
            foreach (var property in pricing.EnumerateObject())
            {
                // Only these documented tariffs have a known relation to this text-only,
                // one-image protocol. Unknown pricing must be reviewed, never guessed away.
                if (property.Name is not ("prompt" or "completion" or "image" or "image_output" or "audio"
                    or "input_audio_cache" or "web_search" or "internal_reasoning" or "input_cache_read" or "input_cache_write" or "discount" or "request"))
                    throw new InvalidDataException("Image pricing contains an unknown tariff.");
                var value = property.Value;
                if (!decimal.TryParse(value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText(),
                        NumberStyles.Float, CultureInfo.InvariantCulture, out var price) || price < 0)
                    throw new InvalidDataException("Image pricing tariff is not a nonnegative finite decimal.");
                if (!rates.TryAdd(property.Name, price)) throw new InvalidDataException("Image pricing repeats a tariff.");
            }
            if (!rates.TryGetValue("prompt", out var inputPrice) || !rates.TryGetValue("image_output", out var imagePrice)
                || rates.GetValueOrDefault("discount") > 1m)
                throw new InvalidDataException("Image pricing lacks an unambiguous text/image tariff.");
            // Use a full context for input even though the request cannot contain image/audio
            // inputs, search tools or cache directives. Bound every output token at the largest
            // output tariff; include optional fixed request charges without applying discounts.
            inputPrice = Math.Max(inputPrice, Math.Max(rates.GetValueOrDefault("input_cache_read"), rates.GetValueOrDefault("input_cache_write")));
            var outputPrice = Math.Max(imagePrice, Math.Max(rates.GetValueOrDefault("completion"), rates.GetValueOrDefault("internal_reasoning")));
            var upperBound = checked(context * inputPrice + output * outputPrice + rates.GetValueOrDefault("request"));
            highest = Math.Max(highest, upperBound);
        }
        return highest;
    }

    private static int PositiveBound(JsonElement endpoint, string name)
    {
        if (!endpoint.TryGetProperty(name, out var value) || !value.TryGetInt32(out var bound) || bound is < 1 or > 10_000_000)
            throw new InvalidDataException("Image pricing token bounds are missing or invalid.");
        return bound;
    }
}
