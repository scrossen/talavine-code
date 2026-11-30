using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.ToolUse;

internal sealed class ToolUseResponseEvidence
{
    private string? _model;
    private bool _modelAmbiguous;

    public ProviderModelIdentity ModelIdentity => new(_modelAmbiguous ? null : _model);
    public bool UsageIsAmbiguous { get; private set; }
    public void MarkUsageAmbiguous() => UsageIsAmbiguous = true;

    public void MarkAmbiguous()
    {
        _modelAmbiguous = true;
        UsageIsAmbiguous = true;
    }

    public JsonObject? ReadFrame(string data)
    {
        try
        {
            if (JsonNode.Parse(data, documentOptions: new() { AllowDuplicateProperties = false }) is JsonObject frame)
                return frame;
        }
        catch (JsonException)
        {
            // Preserve compatible content from other frames, but this gap cannot establish a full receipt.
        }
        MarkAmbiguous();
        return null;
    }

    public void ObserveModel(JsonObject source, string name)
    {
        if (!source.TryGetPropertyValue(name, out var value)) return;
        var model = value is JsonValue json && json.TryGetValue<string>(out var text)
            ? ValidModel(text) : null;
        _modelAmbiguous |= model is null || (_model is not null && _model != model);
        _model ??= model;
    }

    public static ProviderModelIdentity ReadModel(JsonElement source, string name)
    {
        var value = ReadUniqueField(source, name);
        return new(value is { ValueKind: JsonValueKind.String } field ? ValidModel(field.GetString()) : null);
    }

    public static string? ValidModel(string? model)
        => model is { Length: > 0 and <= 256 }
           && model.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/' or ':' or '@' or '+')
           && model.Any(char.IsAsciiLetterOrDigit) ? model : null;

    public JsonObject? ReadUsageObject(JsonObject source, string name)
    {
        if (!source.TryGetPropertyValue(name, out var value)) return null;
        if (value is JsonObject obj) return obj;
        UsageIsAmbiguous = true;
        return null;
    }

    public bool ObserveCumulativeCount(JsonObject source, string name, ref int? previous, bool nullMeansNoUpdate = false)
    {
        if (!source.TryGetPropertyValue(name, out var value) || (value is null && nullMeansNoUpdate)) return false;
        var count = ReadCount(source, name);
        if (count is null || count < previous)
        {
            UsageIsAmbiguous = true;
            return false;
        }
        previous = count;
        return true;
    }

    public static int? ReadCount(JsonObject source, string name, int? missingValue = null)
    {
        if (!source.TryGetPropertyValue(name, out var raw)) return missingValue;
        return raw is JsonValue value && value.TryGetValue<int>(out var count) && count >= 0 ? count : null;
    }

    public static int? ReadCount(JsonElement source, string name, int? missingValue = null, bool nullMeansMissing = false)
    {
        var value = ReadUniqueField(source, name);
        if (value is not { } field) return null;
        if (field.ValueKind == JsonValueKind.Undefined || (field.ValueKind == JsonValueKind.Null && nullMeansMissing)) return missingValue;
        return field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var count) && count >= 0 ? count : null;
    }

    // Missing fields return Undefined. A duplicate field or non-object source is ambiguous.
    public static JsonElement? ReadUniqueField(JsonElement source, string name)
    {
        if (source.ValueKind != JsonValueKind.Object) return null;
        JsonElement value = default;
        foreach (var field in source.EnumerateObject())
        {
            if (!field.NameEquals(name)) continue;
            if (value.ValueKind != JsonValueKind.Undefined) return null;
            value = field.Value;
        }
        return value;
    }
}
