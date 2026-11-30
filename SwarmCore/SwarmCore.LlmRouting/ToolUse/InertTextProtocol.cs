using System.Text;
using System.Text.Json;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.ToolUse;

internal static class InertTextProtocol
{
    internal const int MaximumResponseBytes = 256 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static void ValidateCloudRequest(ChatToolUseRequest request, string provider)
    {
        var o = request.Options;
        if (LocalInferenceTaskScope.Required || o?.LocalInferenceRoute is not null || o?.PrivacyClass == LlmPrivacyClass.LocalOnly
            || o?.RequestControl?.PrivacyClass == LlmPrivacyClass.LocalOnly
            || LlmReservedExecutionSettings.GetRequestPrivacyClass(o?.ExecutionSettings) == LlmPrivacyClass.LocalOnly)
            throw new InvalidOperationException(LocalInferenceTaskScope.HoldReason);
        if (o?.DisableFallback != true || !provider.Equals(o.OverrideProvider, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(o.OverrideModel) || o.MaxTokens is not > 0 || !request.DisableToolCalls
            || request.RequireToolCall || request.Tools.Count != 0 || request.Computer is not null || request.ContextBinding is not null
            || request.IsContextCompaction || request.SteeringSession is not null || request.PreviousResponseId is not null
            || request.ToolExecutionProtocol != ToolExecutionProtocol.Conventional || request.Messages.Count == 0
            || request.Messages.Any(m => m.Role != ChatRole.User || m.Parts.Count == 0 || m.Parts.Any(p => p is not TextPart)))
            throw new NotSupportedException("A tool-free request requires fresh user text, an output limit and an exact route.");
    }

    public static JsonDocument Parse(string body)
    {
        try { return JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false }); }
        catch (JsonException) { throw InvalidReply(); }
    }

    public static JsonElement Field(JsonElement source, string name) =>
        source.ValueKind == JsonValueKind.Object && source.TryGetProperty(name, out var field) ? field : default;

    public static string? String(JsonElement source, string name) =>
        Field(source, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    public static bool HasData(JsonElement source, string name) => Field(source, name).ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    public static bool EmptyOrAbsentArray(JsonElement source, string name) => Field(source, name) switch
    {
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => true,
        { ValueKind: JsonValueKind.Array } items => items.GetArrayLength() == 0,
        _ => false
    };

    public static InvalidDataException InvalidReply() => new("The provider did not return a complete tool-free response.");
    public static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        // Callers request headers first. Error bodies can echo the selected text.
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Text request failed (HTTP {(int)response.StatusCode}).", null, response.StatusCode);
        try
        {
            // The framework bounds both declared and chunked content while reading the transport stream.
            await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, ct).ConfigureAwait(false);
            return StrictUtf8.GetString(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw new InvalidDataException("The provider response exceeded the tool-free response size limit.");
        }
        catch (DecoderFallbackException) { throw InvalidReply(); }
    }
}
