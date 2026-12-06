using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Security;

namespace SwarmCore.Agent.Procedures;

/// <summary>
/// RFC 6901 JSON Pointer utilities for <c>crystal/0.1</c> binding resolution and validation.
/// </summary>
public static class CrystalJsonPointer
{
    public static bool IsValid(string? pointer, bool allowEmpty)
    {
        if (pointer is null) return false;
        if (pointer.Length == 0) return allowEmpty;
        if (pointer[0] != '/') return false;
        for (var i = 1; i < pointer.Length; i++)
        {
            if (pointer[i] == '~')
            {
                if (++i >= pointer.Length || pointer[i] is not ('0' or '1'))
                    return false;
            }
        }
        return true;
    }

    public static string[] ParseSegments(string pointer)
    {
        if (!IsValid(pointer, allowEmpty: true))
            throw new InvalidDataException($"Invalid RFC 6901 JSON Pointer: '{pointer}'.");
        if (pointer.Length == 0) return [];
        var raw = pointer[1..].Split('/');
        for (var i = 0; i < raw.Length; i++)
            raw[i] = raw[i].Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
        return raw;
    }

    public static string EscapeSegment(string segment)
        => segment.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    public static bool TryGet(JsonNode? root, string pointer, out JsonNode? value)
    {
        value = null;
        if (!IsValid(pointer, allowEmpty: true)) return false;
        if (pointer.Length == 0)
        {
            value = root;
            return true;
        }

        var current = root;
        foreach (var segment in ParseSegments(pointer))
        {
            if (current is JsonObject obj)
            {
                if (!obj.TryGetPropertyValue(segment, out current))
                    return false;
            }
            else if (current is JsonArray arr)
            {
                if (!TryParseArrayIndex(segment, arr.Count, out var index))
                    return false;
                current = arr[index];
            }
            else
            {
                return false;
            }
        }

        value = current;
        return true;
    }

    public static bool TargetExists(JsonNode? root, string pointer)
        => TryGet(root, pointer, out _);

    public static bool TrySet(ref JsonNode? root, string pointer, JsonNode? value)
    {
        if (!IsValid(pointer, allowEmpty: false)) return false;
        var segments = ParseSegments(pointer);
        var parentPointer = segments.Length == 1
            ? string.Empty
            : "/" + string.Join('/', segments[..^1].Select(EscapeSegment));
        if (!TryGet(root, parentPointer, out var parent))
            return false;

        var leaf = segments[^1];
        switch (parent)
        {
            case JsonObject obj when obj.ContainsKey(leaf):
                obj[leaf] = value;
                return true;
            case JsonArray arr when TryParseArrayIndex(leaf, arr.Count, out var index):
                arr[index] = value;
                return true;
            default:
                return false;
        }
    }

    public static bool AreOverlapping(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal)) return true;
        if (a.Length == 0 || b.Length == 0) return true;
        return b.StartsWith(a + "/", StringComparison.Ordinal)
            || a.StartsWith(b + "/", StringComparison.Ordinal);
    }

    private static bool TryParseArrayIndex(string segment, int count, out int index)
    {
        index = -1;
        if (segment.Length == 0) return false;
        if (segment.Length > 1 && segment[0] == '0') return false; // RFC 6901 §4 forbids leading zeros
        return int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out index)
            && index >= 0 && index < count;
    }
}

/// <summary>
/// Single-pass template engine for <c>crystal/0.1</c> <c>template</c> bindings and <c>output.summaryTemplate</c>.
/// Never re-scans substituted values. Supports <c>{{{{</c> and <c>}}}}</c> literal escapes.
/// </summary>
public static partial class CrystalTemplateEngine
{
    [GeneratedRegex("^[a-zA-Z_][a-zA-Z0-9_]{0,31}$", RegexOptions.CultureInvariant)]
    internal static partial Regex IdentifierRegex();

    [GeneratedRegex("^[A-Za-z0-9._:/+,=-]+$", RegexOptions.CultureInvariant)]
    internal static partial Regex StrictTokenCharsRegex();

    /// <summary>
    /// Extracts all placeholder slot names in a single pass and validates template escape syntax.
    /// </summary>
    public static bool TryExtractPlaceholders(string template, out List<string> placeholders, out string? error)
    {
        placeholders = [];
        error = null;
        if (string.IsNullOrEmpty(template))
        {
            error = "Template cannot be empty.";
            return false;
        }

        var i = 0;
        while (i < template.Length)
        {
            if (i + 3 < template.Length && template[i] == '{' && template[i + 1] == '{' && template[i + 2] == '{' && template[i + 3] == '{')
            {
                i += 4;
                continue;
            }
            if (i + 3 < template.Length && template[i] == '}' && template[i + 1] == '}' && template[i + 2] == '}' && template[i + 3] == '}')
            {
                i += 4;
                continue;
            }
            if (i + 1 < template.Length && template[i] == '{' && template[i + 1] == '{')
            {
                var close = template.IndexOf("}}", i + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    error = "Unclosed '{{' placeholder in template.";
                    return false;
                }
                var slotName = template[(i + 2)..close];
                if (!IdentifierRegex().IsMatch(slotName))
                {
                    error = $"Invalid template placeholder name '{slotName}'.";
                    return false;
                }
                placeholders.Add(slotName);
                i = close + 2;
                continue;
            }
            if (i + 1 < template.Length && template[i] == '}' && template[i + 1] == '}')
            {
                error = "Unmatched '}}' in template.";
                return false;
            }
            i++;
        }

        return true;
    }

    /// <summary>
    /// Expands <paramref name="template"/> in a single pass. Substituted values are appended verbatim and
    /// never re-scanned for placeholders.
    /// </summary>
    public static bool TryExpandSinglePass(
        string template,
        IReadOnlyDictionary<string, string> slotValues,
        out string rendered,
        out string? error)
    {
        rendered = string.Empty;
        error = null;
        if (string.IsNullOrEmpty(template))
        {
            error = "Template cannot be empty.";
            return false;
        }

        var sb = new StringBuilder(template.Length + 32);
        var i = 0;
        while (i < template.Length)
        {
            if (i + 3 < template.Length && template[i] == '{' && template[i + 1] == '{' && template[i + 2] == '{' && template[i + 3] == '{')
            {
                sb.Append("{{");
                i += 4;
                continue;
            }
            if (i + 3 < template.Length && template[i] == '}' && template[i + 1] == '}' && template[i + 2] == '}' && template[i + 3] == '}')
            {
                sb.Append("}}");
                i += 4;
                continue;
            }
            if (i + 1 < template.Length && template[i] == '{' && template[i + 1] == '{')
            {
                var close = template.IndexOf("}}", i + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    error = "Unclosed '{{' placeholder in template.";
                    return false;
                }
                var slotName = template[(i + 2)..close];
                if (!IdentifierRegex().IsMatch(slotName))
                {
                    error = $"Invalid template placeholder name '{slotName}'.";
                    return false;
                }
                if (!slotValues.TryGetValue(slotName, out var replacement))
                {
                    error = $"Unknown template slot '{slotName}'.";
                    return false;
                }
                // Single-pass: append directly and advance past "}}"; never re-scan replacement.
                sb.Append(replacement);
                i = close + 2;
                continue;
            }
            if (i + 1 < template.Length && template[i] == '}' && template[i + 1] == '}')
            {
                error = "Unmatched '}}' in template.";
                return false;
            }
            sb.Append(template[i]);
            i++;
        }

        rendered = sb.ToString();
        return true;
    }

    /// <summary>Validates a slot value against its required <see cref="CrystalSlotSafetyClass"/> and converts it to a safe string.</summary>
    public static bool TryFormatValidatedSlotValue(
        JsonNode? value,
        CrystalSlotSafetyClass safetyClass,
        int maxLength,
        string? workspaceRoot,
        Func<string, string?>? workspacePathResolver,
        out string formatted,
        out string? error)
    {
        formatted = string.Empty;
        error = null;
        if (value is null)
        {
            error = "Template slot resolved to null.";
            return false;
        }

        switch (safetyClass)
        {
            case CrystalSlotSafetyClass.StrictToken:
                if (!CrystalCodec.TryGetString(value, out var token))
                {
                    error = "strict_token slot requires a string value.";
                    return false;
                }
                if (!CrystalCodec.IsValidStrictToken(token, maxLength, out error))
                    return false;
                if (CrystalCodec.ContainsSecret(token))
                {
                    error = "Slot value contains a detected secret.";
                    return false;
                }
                formatted = token;
                return true;

            case CrystalSlotSafetyClass.Path:
                if (!CrystalCodec.TryGetString(value, out var path))
                {
                    error = "path slot requires a string value.";
                    return false;
                }
                if (!CrystalCodec.TryValidateWorkspacePath(path, maxLength, workspaceRoot, workspacePathResolver, out _, out error))
                    return false;
                if (CrystalCodec.ContainsSecret(path))
                {
                    error = "Path slot value contains a detected secret.";
                    return false;
                }
                formatted = path;
                return true;

            case CrystalSlotSafetyClass.Integer:
                if (!CrystalCodec.TryGetInt64(value, out var intVal))
                {
                    error = "integer slot requires an integral JSON number.";
                    return false;
                }
                formatted = intVal.ToString(CultureInfo.InvariantCulture);
                return true;

            case CrystalSlotSafetyClass.Boolean:
                if (!CrystalCodec.TryGetBoolean(value, out var boolVal))
                {
                    error = "boolean slot requires a JSON boolean.";
                    return false;
                }
                formatted = boolVal ? "true" : "false";
                return true;

            default:
                error = $"Unsupported slot safety class '{safetyClass}'.";
                return false;
        }
    }
}

/// <summary>
/// Canonical MCP and host tool result normalizer per <c>SPEC-v0.1.md</c> §4.5,
/// plus UTF-8 tail scrubbing and snippet helpers.
/// </summary>
public static class CrystalResultNormalizer
{
    public const int DefaultScrubbedTailBytes = 16 * 1024;
    public const int DefaultTailSnippetMaxChars = 320;
    public const string RedactedMarker = "[REDACTED]";

    /// <summary>
    /// Normalizes a tool execution result per <c>SPEC-v0.1.md</c> §4.5:
    /// 1. Non-null <c>structuredContent</c> wins verbatim.
    /// 2. Else a single text payload (or MCP <c>content</c> with one text block) whose trimmed text parses strictly
    ///    as a JSON object or array returns that parsed JSON value.
    /// 3. Else returns <c>{ "text": ..., "exitCode": ..., "content": ... }</c>.
    /// </summary>
    public static JsonNode Normalize(
        JsonNode? structuredContent = null,
        JsonArray? mcpContent = null,
        string? rawText = null,
        int? exitCode = null)
    {
        if (structuredContent is not null)
            return structuredContent.DeepClone();

        string? singleText = null;
        if (mcpContent is not null)
        {
            if (mcpContent.Count == 1
                && mcpContent[0] is JsonObject block
                && CrystalCodec.TryGetString(block["type"], out var blockType)
                && string.Equals(blockType, "text", StringComparison.Ordinal)
                && CrystalCodec.TryGetString(block["text"], out var blockText))
            {
                singleText = blockText;
            }
        }
        else if (rawText is not null)
        {
            singleText = rawText;
        }

        if (singleText is not null && TryParseStrictJsonObjectOrArray(singleText, out var parsed))
            return parsed!;

        var fallbackText = rawText ?? ExtractCombinedMcpText(mcpContent) ?? string.Empty;
        var obj = new JsonObject
        {
            ["text"] = fallbackText,
        };
        if (exitCode is { } code)
            obj["exitCode"] = code;
        if (mcpContent is not null)
            obj["content"] = mcpContent.DeepClone();
        return obj;
    }

    /// <summary>Convenience overload accepting a raw MCP-shaped JSON object or arbitrary JSON value.</summary>
    public static JsonNode NormalizeRawNode(JsonNode? rawResult, int? exitCode = null)
    {
        if (rawResult is JsonObject obj)
        {
            if (obj.TryGetPropertyValue("structuredContent", out var structured) && structured is not null)
                return structured.DeepClone();
            if (obj.TryGetPropertyValue("content", out var contentNode) && contentNode is JsonArray mcpContent)
                return Normalize(structuredContent: null, mcpContent: mcpContent, rawText: null, exitCode: exitCode);
            return obj.DeepClone();
        }
        if (rawResult is JsonArray arr)
            return arr.DeepClone();
        if (rawResult is JsonValue val && CrystalCodec.TryGetString(val, out var str))
            return Normalize(rawText: str, exitCode: exitCode);
        return Normalize(rawText: rawResult?.ToJsonString() ?? string.Empty, exitCode: exitCode);
    }

    /// <summary>Scrubs a short text message (such as a failure message or guard reason) for safe logging/repair packets.</summary>
    public static string? ScrubMessage(string? text)
        => string.IsNullOrEmpty(text) ? text : CredentialPatterns.Scrub(text, RedactedMarker);

    /// <summary>
    /// Returns the scrubbed UTF-8 tail (last <paramref name="maxBytes"/> bytes, default 16 KiB) of tool output.
    /// Scrubs a wider pre-slice window so credentials spanning the <paramref name="maxBytes"/> boundary are redacted whole.
    /// </summary>
    public static string ScrubOutputTail(string? rawOutput, int maxBytes = DefaultScrubbedTailBytes)
    {
        if (string.IsNullOrEmpty(rawOutput)) return string.Empty;
        var preWindowBytes = Math.Max(64 * 1024, maxBytes + 8192);
        var window = TakeUtf8Tail(rawOutput, preWindowBytes);
        var scrubbed = CredentialPatterns.Scrub(window, RedactedMarker);
        return TakeUtf8Tail(scrubbed, maxBytes);
    }

    /// <summary>Returns a scrubbed tail snippet capped at <paramref name="maxChars"/> characters (default 320).</summary>
    public static string? ScrubTailSnippet(string? rawOutput, int maxChars = DefaultTailSnippetMaxChars)
    {
        if (string.IsNullOrEmpty(rawOutput)) return null;
        var scrubbed = ScrubOutputTail(rawOutput);
        if (scrubbed.Length <= maxChars) return scrubbed;
        return scrubbed[^maxChars..];
    }

    /// <summary>Deep-clones and scrubs all string values in a JSON node (used for <c>evidence_preparation</c> envelopes).</summary>
    public static JsonNode? ScrubJsonNode(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
                var copy = new JsonObject();
                foreach (var kv in obj)
                {
                    if (kv.Value is JsonValue val && CrystalCodec.TryGetString(val, out var str))
                    {
                        copy[kv.Key] = CredentialPatterns.IsCredentialProperty(kv.Key) && str.Length > 0 && !str.Contains("://", StringComparison.Ordinal)
                            ? RedactedMarker
                            : CredentialPatterns.Scrub(str, RedactedMarker);
                    }
                    else
                    {
                        copy[kv.Key] = ScrubJsonNode(kv.Value);
                    }
                }
                return copy;
            case JsonArray arr:
                var copyArr = new JsonArray();
                foreach (var item in arr)
                    copyArr.Add(ScrubJsonNode(item));
                return copyArr;
            case JsonValue val when CrystalCodec.TryGetString(val, out var s):
                return JsonValue.Create(CredentialPatterns.Scrub(s, RedactedMarker));
            default:
                return node.DeepClone();
        }
    }

    private static bool TryParseStrictJsonObjectOrArray(string text, out JsonNode? parsed)
    {
        parsed = null;
        var trimmed = text.Trim();
        if (trimmed.Length < 2 || (trimmed[0] != '{' && trimmed[0] != '['))
            return false;
        try
        {
            var node = JsonNode.Parse(trimmed);
            if (node is JsonObject or JsonArray)
            {
                parsed = node;
                return true;
            }
        }
        catch (JsonException) { }
        return false;
    }

    private static string? ExtractCombinedMcpText(JsonArray? mcpContent)
    {
        if (mcpContent is null || mcpContent.Count == 0) return null;
        var sb = new StringBuilder();
        foreach (var item in mcpContent)
        {
            if (item is JsonObject block
                && CrystalCodec.TryGetString(block["type"], out var type)
                && string.Equals(type, "text", StringComparison.Ordinal)
                && CrystalCodec.TryGetString(block["text"], out var text))
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(text);
            }
        }
        return sb.ToString();
    }

    private static string TakeUtf8Tail(string text, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes) return text;
        var start = bytes.Length - maxBytes;
        // Advance past any UTF-8 continuation bytes (10xxxxxx) so we slice on a valid code-point boundary.
        while (start < bytes.Length && (bytes[start] & 0b1100_0000) == 0b1000_0000)
            start++;
        return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
    }
}

/// <summary>
/// Strict parser, serializer, validator, and security scanner for portable <c>crystal/0.1</c> documents.
/// </summary>
public static partial class CrystalCodec
{
    private const string SecretSentinel = "__CRYSTAL_SECRET_DETECTED__";

    private static readonly JsonSerializerOptions PrettyWriteOptions = new()
    {
        WriteIndented = true,
    };

    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly HashSet<string> AllowedTopLevelProperties = new(StringComparer.Ordinal)
    {
        "specVersion", "slug", "name", "description", "mode", "commands",
        "parameters", "preconditions", "steps", "safety", "output",
    };

    private static readonly HashSet<string> AllowedSafetyProperties = new(StringComparer.Ordinal)
    { "allowedSideEffects", "requireConfirmation" };

    private static readonly HashSet<string> AllowedOutputProperties = new(StringComparer.Ordinal)
    { "summaryTemplate" };

    private static readonly HashSet<string> AllowedStepProperties = new(StringComparer.Ordinal)
    { "id", "toolId", "sideEffect", "arguments", "bindings", "timeoutSeconds", "expectations" };

    private static readonly HashSet<string> AllowedExpectationProperties = new(StringComparer.Ordinal)
    { "exitCode", "outputContains", "outputNotContains", "jsonPointerEquals", "jsonPointerExists" };

    private static readonly HashSet<string> AllowedStringParamProps = new(StringComparer.Ordinal)
    { "type", "description", "required", "default", "pattern", "maxLength", "safetyClass" };

    private static readonly HashSet<string> AllowedPathParamProps = new(StringComparer.Ordinal)
    { "type", "description", "required", "default", "maxLength" };

    private static readonly HashSet<string> AllowedEnumParamProps = new(StringComparer.Ordinal)
    { "type", "description", "required", "default", "enum" };

    private static readonly HashSet<string> AllowedIntegerParamProps = new(StringComparer.Ordinal)
    { "type", "description", "required", "default", "minimum", "maximum" };

    private static readonly HashSet<string> AllowedBooleanParamProps = new(StringComparer.Ordinal)
    { "type", "description", "required", "default" };

    private static readonly HashSet<string> AllowedFileExistsProps = new(StringComparer.Ordinal)
    { "kind", "path", "sha256", "minBytes" };

    private static readonly HashSet<string> AllowedDirExistsProps = new(StringComparer.Ordinal)
    { "kind", "path" };

    private static readonly HashSet<string> AllowedEnvPresentProps = new(StringComparer.Ordinal)
    { "kind", "name" };

    private static readonly HashSet<string> AllowedToolAvailableProps = new(StringComparer.Ordinal)
    { "kind", "toolId" };

    private static readonly HashSet<string> AllowedGitBranchProps = new(StringComparer.Ordinal)
    { "kind", "pattern" };

    private static readonly HashSet<string> AllowedDirectInputBindingProps = new(StringComparer.Ordinal)
    { "kind", "targetPointer", "source", "sourcePointer" };

    private static readonly HashSet<string> AllowedDirectPriorBindingProps = new(StringComparer.Ordinal)
    { "kind", "targetPointer", "source", "sourcePointer", "stepIndex" };

    private static readonly HashSet<string> AllowedTemplateBindingProps = new(StringComparer.Ordinal)
    { "kind", "targetPointer", "template", "slots" };

    private static readonly HashSet<string> AllowedInputValueRefProps = new(StringComparer.Ordinal)
    { "source", "sourcePointer", "safetyClass" };

    private static readonly HashSet<string> AllowedPriorValueRefProps = new(StringComparer.Ordinal)
    { "source", "sourcePointer", "stepIndex", "safetyClass" };

    [GeneratedRegex("^x-[a-z0-9-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ExtensionKeyRegex();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,47}$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugRegex();

    [GeneratedRegex("^[^\\x00-\\x1f\\x7f]*[^\\s\\x00-\\x1f\\x7f][^\\x00-\\x1f\\x7f]*$", RegexOptions.CultureInvariant)]
    private static partial Regex NonBlankPrintableRegex();

    [GeneratedRegex("^[^\\x00-\\x08\\x0b-\\x1f\\x7f]*$", RegexOptions.CultureInvariant)]
    private static partial Regex DescriptionTextRegex();

    [GeneratedRegex("^[^\\x00-\\x1f\\x7f]*$", RegexOptions.CultureInvariant)]
    private static partial Regex PrintableTextRegex();

    [GeneratedRegex("^[^\\s\\x00-\\x1f\\x7f]+$", RegexOptions.CultureInvariant)]
    private static partial Regex NonWhitespacePrintableRegex();

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,47}$", RegexOptions.CultureInvariant)]
    private static partial Regex StepIdRegex();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvNameRegex();

    [GeneratedRegex("^[a-f0-9]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256LowerHexRegex();

    [GeneratedRegex("^([^/\\\\:\\x00-\\x1f\\x7f]+/)*[^/\\\\:\\x00-\\x1f\\x7f]+$", RegexOptions.CultureInvariant)]
    private static partial Regex PosixWorkspacePathRegex();

    [GeneratedRegex(@"\{\{\s*secret\s*:\s*[^}]*\}\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LocalVaultSecretRefRegex();

    /// <summary>Parses and strictly validates a portable <c>crystal/0.1</c> JSON document.</summary>
    public static bool TryParse(string json, out CrystalDocument? document, out CrystalValidationResult validation)
    {
        document = null;
        var errors = new List<string>();
        string? firstCode = null;

        if (string.IsNullOrWhiteSpace(json))
        {
            validation = new CrystalValidationResult(false, ["Crystal JSON is empty."], "schema_invalid");
            return false;
        }

        JsonNode? rootNode;
        try
        {
            rootNode = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException ex)
        {
            validation = new CrystalValidationResult(false, [$"Invalid JSON: {ex.Message}"], "schema_invalid");
            return false;
        }
        catch (ArgumentException ex)
        {
            validation = new CrystalValidationResult(false, [$"Invalid JSON: {ex.Message}"], "schema_invalid");
            return false;
        }

        if (rootNode is not JsonObject root)
        {
            validation = new CrystalValidationResult(false, ["Crystal root must be a JSON object."], "schema_invalid");
            return false;
        }

        // Strict top-level property check + x-* extension capture
        Dictionary<string, JsonNode?>? extensions = null;
        foreach (var kv in root)
        {
            if (AllowedTopLevelProperties.Contains(kv.Key)) continue;
            if (ExtensionKeyRegex().IsMatch(kv.Key))
            {
                extensions ??= new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                extensions[kv.Key] = kv.Value?.DeepClone();
                CheckNoControlCharsInNode(kv.Value, kv.Key, errors, ref firstCode);
            }
            else
            {
                AddError(errors, ref firstCode, "schema_invalid", $"Unknown top-level property '{kv.Key}' (must match ^x-[a-z0-9-]+$).");
            }
        }

        // Zero-secret scan across the ENTIRE raw JSON document (including x-* extensions)
        if (ContainsSecretInJsonNode(root, "$", out var secretPath))
            AddError(errors, ref firstCode, "secret_detected", $"Secret or credential detected at '{secretPath}'.");

        // Required top-level fields
        var specVersion = RequireString(root, "specVersion", errors, ref firstCode);
        if (specVersion is not null && !string.Equals(specVersion, CrystalDocument.CurrentSpecVersion, StringComparison.Ordinal))
            AddError(errors, ref firstCode, "schema_invalid", $"specVersion must be '{CrystalDocument.CurrentSpecVersion}'.");

        var slug = RequireString(root, "slug", errors, ref firstCode) ?? string.Empty;
        var name = RequireString(root, "name", errors, ref firstCode) ?? string.Empty;
        var description = RequireString(root, "description", errors, ref firstCode) ?? string.Empty;

        CrystalMode mode = CrystalMode.VerifiedCompletion;
        var modeStr = RequireString(root, "mode", errors, ref firstCode);
        if (modeStr is not null && !CrystalWireNames.TryParseMode(modeStr, out mode))
            AddError(errors, ref firstCode, "schema_invalid", $"Invalid mode '{modeStr}'.");

        // Optional commands
        List<string>? commands = null;
        if (root.TryGetPropertyValue("commands", out var commandsNode))
        {
            if (commandsNode is not JsonArray arr)
                AddError(errors, ref firstCode, "schema_invalid", "'commands' must be an array.");
            else
            {
                commands = new List<string>(arr.Count);
                for (var i = 0; i < arr.Count; i++)
                {
                    if (!TryGetString(arr[i], out var cmd))
                        AddError(errors, ref firstCode, "schema_invalid", $"commands[{i}] must be a string.");
                    else
                        commands.Add(cmd);
                }
            }
        }

        // Optional parameters
        Dictionary<string, CrystalParamSpec>? parameters = null;
        if (root.TryGetPropertyValue("parameters", out var paramsNode))
        {
            if (paramsNode is not JsonObject paramsObj)
                AddError(errors, ref firstCode, "schema_invalid", "'parameters' must be an object.");
            else
            {
                parameters = new Dictionary<string, CrystalParamSpec>(StringComparer.Ordinal);
                foreach (var kv in paramsObj)
                {
                    if (kv.Value is not JsonObject pObj)
                    {
                        AddError(errors, ref firstCode, "schema_invalid", $"parameters.{kv.Key} must be an object.");
                        continue;
                    }
                    var spec = ParseParamSpec(kv.Key, pObj, errors, ref firstCode);
                    if (spec is not null) parameters[kv.Key] = spec;
                }
            }
        }

        // Optional preconditions
        List<CrystalPrecondition>? preconditions = null;
        if (root.TryGetPropertyValue("preconditions", out var preNode))
        {
            if (preNode is not JsonArray preArr)
                AddError(errors, ref firstCode, "schema_invalid", "'preconditions' must be an array.");
            else
            {
                preconditions = new List<CrystalPrecondition>(preArr.Count);
                for (var i = 0; i < preArr.Count; i++)
                {
                    if (preArr[i] is not JsonObject pObj)
                    {
                        AddError(errors, ref firstCode, "schema_invalid", $"preconditions[{i}] must be an object.");
                        continue;
                    }
                    var pre = ParsePrecondition(i, pObj, errors, ref firstCode);
                    if (pre is not null) preconditions.Add(pre);
                }
            }
        }

        // Required steps
        var steps = new List<CrystalStep>();
        if (!root.TryGetPropertyValue("steps", out var stepsNode) || stepsNode is not JsonArray stepsArr)
        {
            AddError(errors, ref firstCode, "schema_invalid", "'steps' is required and must be an array.");
        }
        else
        {
            for (var i = 0; i < stepsArr.Count; i++)
            {
                if (stepsArr[i] is not JsonObject sObj)
                {
                    AddError(errors, ref firstCode, "schema_invalid", $"steps[{i}] must be an object.");
                    continue;
                }
                var step = ParseStep(i, sObj, errors, ref firstCode);
                if (step is not null) steps.Add(step);
            }
        }

        // Optional safety
        CrystalSafetyPolicy? safety = null;
        if (root.TryGetPropertyValue("safety", out var safetyNode))
        {
            if (safetyNode is not JsonObject safetyObj)
                AddError(errors, ref firstCode, "schema_invalid", "'safety' must be an object.");
            else
                safety = ParseSafety(safetyObj, errors, ref firstCode);
        }

        // Optional output
        CrystalOutputSpec? output = null;
        if (root.TryGetPropertyValue("output", out var outputNode))
        {
            if (outputNode is not JsonObject outputObj)
                AddError(errors, ref firstCode, "schema_invalid", "'output' must be an object.");
            else
                output = ParseOutput(outputObj, errors, ref firstCode);
        }

        var candidate = new CrystalDocument
        {
            SpecVersion = specVersion ?? CrystalDocument.CurrentSpecVersion,
            Slug = slug,
            Name = name,
            Description = description,
            Mode = mode,
            Commands = commands,
            Parameters = parameters,
            Preconditions = preconditions,
            Steps = steps,
            Safety = safety,
            Output = output,
            Extensions = extensions,
        };

        var semantic = Validate(candidate);
        if (!semantic.IsValid)
        {
            foreach (var err in semantic.Errors)
            {
                if (!errors.Contains(err, StringComparer.Ordinal))
                    errors.Add(err);
            }
            firstCode ??= semantic.FirstFailureCode;
        }

        if (errors.Count > 0)
        {
            validation = new CrystalValidationResult(false, errors, firstCode ?? "schema_invalid");
            return false;
        }

        document = candidate;
        validation = new CrystalValidationResult(true, []);
        return true;
    }

    /// <summary>Parses and strictly validates a portable <c>crystal/0.1</c> JSON document, throwing on failure.</summary>
    public static CrystalDocument ParseAndValidate(string json)
    {
        if (!TryParse(json, out var doc, out var validation))
            throw new InvalidDataException($"Invalid crystal/0.1 document ({validation.FirstFailureCode}): {string.Join("; ", validation.Errors)}");
        return doc!;
    }

    /// <summary>Serializes a <see cref="CrystalDocument"/> to portable <c>crystal/0.1</c> JSON, preserving <c>x-*</c> extensions.</summary>
    public static string Serialize(CrystalDocument document, bool indented = false)
    {
        var obj = ToJsonObject(document);
        return indented ? obj.ToJsonString(PrettyWriteOptions) : obj.ToJsonString();
    }

    /// <summary>Converts a <see cref="CrystalDocument"/> to its portable JSON representation, preserving <c>x-*</c> extensions.</summary>
    public static JsonObject ToJsonObject(CrystalDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var validation = Validate(document);
        if (!validation.IsValid)
            throw new InvalidDataException($"Cannot serialize invalid crystal/0.1 document ({validation.FirstFailureCode}): {string.Join("; ", validation.Errors)}");

        var root = new JsonObject
        {
            ["specVersion"] = document.SpecVersion,
            ["slug"] = document.Slug,
            ["name"] = document.Name,
            ["description"] = document.Description,
            ["mode"] = CrystalWireNames.ToWire(document.Mode),
        };

        if (document.Commands is { Count: > 0 })
        {
            var cmds = new JsonArray();
            foreach (var cmd in document.Commands) cmds.Add(cmd);
            root["commands"] = cmds;
        }

        if (document.Parameters is { Count: > 0 })
        {
            var pObj = new JsonObject();
            foreach (var kv in document.Parameters)
                pObj[kv.Key] = ParamSpecToJson(kv.Value);
            root["parameters"] = pObj;
        }

        if (document.Preconditions is { Count: > 0 })
        {
            var preArr = new JsonArray();
            foreach (var pre in document.Preconditions)
                preArr.Add(PreconditionToJson(pre));
            root["preconditions"] = preArr;
        }

        var stepsArr = new JsonArray();
        foreach (var step in document.Steps)
            stepsArr.Add(StepToJson(step));
        root["steps"] = stepsArr;

        if (document.Safety is not null)
        {
            var sObj = new JsonObject();
            if (document.Safety.AllowedSideEffects is { Count: > 0 })
            {
                var effArr = new JsonArray();
                foreach (var eff in document.Safety.AllowedSideEffects)
                    effArr.Add(CrystalWireNames.ToWire(eff));
                sObj["allowedSideEffects"] = effArr;
            }
            sObj["requireConfirmation"] = document.Safety.RequireConfirmation;
            root["safety"] = sObj;
        }

        if (document.Output is not null)
        {
            root["output"] = new JsonObject
            {
                ["summaryTemplate"] = document.Output.SummaryTemplate,
            };
        }

        if (document.Extensions is not null)
        {
            foreach (var kv in document.Extensions)
                root[kv.Key] = kv.Value?.DeepClone();
        }

        return root;
    }

    /// <summary>Validates all schema, semantic, safety, and Zero-Secret rules on an in-memory <see cref="CrystalDocument"/>.</summary>
    public static CrystalValidationResult Validate(CrystalDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var errors = new List<string>();
        string? firstCode = null;

        if (!string.Equals(doc.SpecVersion, CrystalDocument.CurrentSpecVersion, StringComparison.Ordinal))
            AddError(errors, ref firstCode, "schema_invalid", $"specVersion must be '{CrystalDocument.CurrentSpecVersion}'.");

        if (string.IsNullOrEmpty(doc.Slug) || !SlugRegex().IsMatch(doc.Slug))
            AddError(errors, ref firstCode, "schema_invalid", "slug must match ^[a-z0-9][a-z0-9-]{1,47}$.");

        if (string.IsNullOrEmpty(doc.Name) || doc.Name.Length > 80 || !NonBlankPrintableRegex().IsMatch(doc.Name))
            AddError(errors, ref firstCode, "schema_invalid", "name must be 1..80 printable non-control characters with non-whitespace.");
        else if (ContainsSecret(doc.Name))
            AddError(errors, ref firstCode, "secret_detected", "Secret detected in 'name'.");

        if (doc.Description is null || doc.Description.Length > 240 || !DescriptionTextRegex().IsMatch(doc.Description))
            AddError(errors, ref firstCode, "schema_invalid", "description must be 0..240 printable characters without forbidden control characters.");
        else if (ContainsSecret(doc.Description))
            AddError(errors, ref firstCode, "secret_detected", "Secret detected in 'description'.");

        if (!Enum.IsDefined(doc.Mode))
            AddError(errors, ref firstCode, "schema_invalid", "Invalid mode.");

        // Commands
        if (doc.Commands is not null)
        {
            if (doc.Commands.Count > 16)
                AddError(errors, ref firstCode, "schema_invalid", "commands may contain at most 16 items.");
            var seenCmds = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < doc.Commands.Count; i++)
            {
                var cmd = doc.Commands[i];
                if (cmd is null || cmd.Length is < 2 or > 120 || !NonBlankPrintableRegex().IsMatch(cmd))
                    AddError(errors, ref firstCode, "schema_invalid", $"commands[{i}] must be 2..120 printable non-control characters.");
                else if (!seenCmds.Add(cmd))
                    AddError(errors, ref firstCode, "schema_invalid", $"Duplicate command '{cmd}'.");
                else if (ContainsSecret(cmd))
                    AddError(errors, ref firstCode, "secret_detected", $"Secret detected in commands[{i}].");
            }
        }

        // Parameters
        var anyPlainTextParam = false;
        if (doc.Parameters is not null)
        {
            if (doc.Parameters.Count > 16)
                AddError(errors, ref firstCode, "schema_invalid", "parameters may define at most 16 entries.");
            foreach (var kv in doc.Parameters)
            {
                if (!CrystalTemplateEngine.IdentifierRegex().IsMatch(kv.Key))
                    AddError(errors, ref firstCode, "schema_invalid", $"Invalid parameter name '{kv.Key}'.");
                ValidateParamSpec(kv.Key, kv.Value, errors, ref firstCode);
                if (kv.Value.Type == CrystalParamType.String && kv.Value.EffectiveStringSafetyClass == CrystalStringSafetyClass.PlainText)
                    anyPlainTextParam = true;
            }
        }

        // Preconditions
        if (doc.Preconditions is not null)
        {
            if (doc.Preconditions.Count > 32)
                AddError(errors, ref firstCode, "schema_invalid", "preconditions may contain at most 32 items.");
            for (var i = 0; i < doc.Preconditions.Count; i++)
                ValidatePrecondition(i, doc.Preconditions[i], errors, ref firstCode);
        }

        // Safety
        HashSet<CrystalSideEffect>? allowedEffects = null;
        if (doc.Safety?.AllowedSideEffects is { } effects)
        {
            if (effects.Count is < 1 or > 5)
                AddError(errors, ref firstCode, "schema_invalid", "safety.allowedSideEffects must have 1..5 items.");
            allowedEffects = [];
            foreach (var eff in effects)
            {
                if (!Enum.IsDefined(eff))
                    AddError(errors, ref firstCode, "schema_invalid", "Invalid sideEffect in safety.allowedSideEffects.");
                else if (!allowedEffects.Add(eff))
                    AddError(errors, ref firstCode, "schema_invalid", $"Duplicate sideEffect '{eff}' in safety.allowedSideEffects.");
            }
        }

        // Steps
        if (doc.Steps is null || doc.Steps.Count is < 1 or > 32)
        {
            AddError(errors, ref firstCode, "schema_invalid", "steps must contain 1..32 items.");
        }
        else
        {
            var seenStepIds = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < doc.Steps.Count; i++)
            {
                var step = doc.Steps[i];
                if (string.IsNullOrEmpty(step.Id) || !StepIdRegex().IsMatch(step.Id))
                    AddError(errors, ref firstCode, "schema_invalid", $"steps[{i}].id must match ^[a-z0-9][a-z0-9_-]{{0,47}}$.");
                else if (!seenStepIds.Add(step.Id))
                    AddError(errors, ref firstCode, "schema_invalid", $"Duplicate step id '{step.Id}'.");

                if (string.IsNullOrEmpty(step.ToolId) || step.ToolId.Length > 160 || !NonWhitespacePrintableRegex().IsMatch(step.ToolId))
                    AddError(errors, ref firstCode, "schema_invalid", $"steps[{i}].toolId must be 1..160 non-whitespace printable chars.");
                else if (ContainsSecret(step.ToolId))
                    AddError(errors, ref firstCode, "secret_detected", $"Secret detected in steps[{i}].toolId.");

                if (!Enum.IsDefined(step.SideEffect))
                    AddError(errors, ref firstCode, "schema_invalid", $"steps[{i}].sideEffect is invalid.");

                if (doc.Mode == CrystalMode.EvidencePreparation && step.SideEffect != CrystalSideEffect.ReadOnly)
                    AddError(errors, ref firstCode, "schema_invalid", $"steps[{i}] must declare sideEffect 'read_only' in evidence_preparation mode.");

                if (allowedEffects is not null && !allowedEffects.Contains(step.SideEffect))
                    AddError(errors, ref firstCode, "authority_changed", $"steps[{i}].sideEffect '{CrystalWireNames.ToWire(step.SideEffect)}' is not permitted by safety.allowedSideEffects.");

                if (step.TimeoutSeconds is < 5 or > 600)
                    AddError(errors, ref firstCode, "schema_invalid", $"steps[{i}].timeoutSeconds must be between 5 and 600.");

                if (step.Arguments is null)
                {
                    AddError(errors, ref firstCode, "schema_invalid", $"steps[{i}].arguments must be a JSON object.");
                }
                else
                {
                    CheckNoControlCharsInNode(step.Arguments, $"steps[{i}].arguments", errors, ref firstCode);
                    if (ContainsSecretInJsonNode(step.Arguments, $"steps[{i}].arguments", out var secPath))
                        AddError(errors, ref firstCode, "secret_detected", $"Secret detected at '{secPath}'.");
                }

                // Bindings
                if (step.Bindings is not null)
                {
                    if (step.Bindings.Count > 32)
                        AddError(errors, ref firstCode, "schema_invalid", $"steps[{i}].bindings may contain at most 32 items.");

                    var targetPointers = new List<string>(step.Bindings.Count);
                    for (var bIdx = 0; bIdx < step.Bindings.Count; bIdx++)
                    {
                        var binding = step.Bindings[bIdx];
                        ValidateBinding(i, bIdx, step, binding, doc.Parameters, anyPlainTextParam, targetPointers, errors, ref firstCode);
                    }
                }

                // Expectations
                if (step.Expectations is not null)
                    ValidateExpectations(i, step.Expectations, errors, ref firstCode);
            }
        }

        // Output
        if (doc.Output is not null)
        {
            var tmpl = doc.Output.SummaryTemplate;
            if (string.IsNullOrEmpty(tmpl) || tmpl.Length > 240 || !PrintableTextRegex().IsMatch(tmpl))
            {
                AddError(errors, ref firstCode, "schema_invalid", "output.summaryTemplate must be 1..240 printable non-control characters.");
            }
            else if (ContainsSecret(tmpl))
            {
                AddError(errors, ref firstCode, "secret_detected", "Secret detected in output.summaryTemplate.");
            }
            else if (!CrystalTemplateEngine.TryExtractPlaceholders(tmpl, out var placeholders, out var tmplError))
            {
                AddError(errors, ref firstCode, "schema_invalid", $"output.summaryTemplate: {tmplError}");
            }
            else
            {
                foreach (var paramRef in placeholders)
                {
                    if (doc.Parameters is null || !doc.Parameters.ContainsKey(paramRef))
                        AddError(errors, ref firstCode, "binding_unavailable", $"output.summaryTemplate references undeclared parameter '{paramRef}'.");
                }
            }
        }

        // Extensions
        if (doc.Extensions is not null)
        {
            foreach (var kv in doc.Extensions)
            {
                if (!ExtensionKeyRegex().IsMatch(kv.Key))
                    AddError(errors, ref firstCode, "schema_invalid", $"Extension key '{kv.Key}' must match ^x-[a-z0-9-]+$.");
                CheckNoControlCharsInNode(kv.Value, kv.Key, errors, ref firstCode);
                if (ContainsSecretInJsonNode(kv.Value, kv.Key, out var extSecPath))
                    AddError(errors, ref firstCode, "secret_detected", $"Secret detected in extension at '{extSecPath}'.");
            }
        }

        return new CrystalValidationResult(errors.Count == 0, errors, firstCode);
    }

    /// <summary>Validates and resolves all runtime inputs against <see cref="CrystalDocument.Parameters"/>.</summary>
    public static bool TryValidateRuntimeInputs(
        CrystalDocument document,
        JsonObject? runtimeInputs,
        string? workspaceRoot,
        Func<string, string?>? workspacePathResolver,
        out JsonObject resolvedInputs,
        out string? failureCode,
        out string? error)
    {
        resolvedInputs = new JsonObject();
        failureCode = null;
        error = null;

        var supplied = runtimeInputs ?? new JsonObject();
        if (ContainsSecretInJsonNode(supplied, "inputs", out var secretPath))
        {
            failureCode = "secret_detected";
            error = $"Runtime input contains a detected secret at '{secretPath}'.";
            return false;
        }

        var declared = document.Parameters;
        if (declared is null || declared.Count == 0)
        {
            // Never propagate undeclared caller inputs into resolvedInputs.
            return true;
        }

        foreach (var kv in declared)
        {
            var name = kv.Key;
            var spec = kv.Value;

            JsonNode? value;
            if (supplied.TryGetPropertyValue(name, out var suppliedValue) && suppliedValue is not null)
            {
                value = suppliedValue.DeepClone();
            }
            else if (spec.Default is not null)
            {
                value = spec.Default.DeepClone();
            }
            else if (spec.IsRequired)
            {
                failureCode = "invalid_input";
                error = $"Required parameter '{name}' was not provided.";
                return false;
            }
            else
            {
                continue;
            }

            if (!TryValidateParamValue(name, spec, value, workspaceRoot, workspacePathResolver, out var paramError))
            {
                failureCode = "invalid_input";
                error = paramError;
                return false;
            }

            resolvedInputs[name] = value;
        }

        return true;
    }

    public static bool IsValidStrictToken(string value, int maxLength, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(value))
        {
            error = "strict_token value must be non-empty.";
            return false;
        }
        if (value.Length > maxLength)
        {
            error = $"strict_token value exceeds maxLength ({maxLength}).";
            return false;
        }
        if (value[0] == '-')
        {
            error = "strict_token value must not start with '-'.";
            return false;
        }
        if (!CrystalTemplateEngine.StrictTokenCharsRegex().IsMatch(value))
        {
            error = "strict_token value contains disallowed characters.";
            return false;
        }
        foreach (var segment in value.Split('/'))
        {
            if (string.Equals(segment, "..", StringComparison.Ordinal))
            {
                error = "strict_token value must not contain '..' path segments.";
                return false;
            }
        }
        return true;
    }

    public static bool IsValidPosixWorkspaceRelativePath(string path, int maxLength, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(path))
        {
            error = "Path must be non-empty.";
            return false;
        }
        if (path.Length > maxLength)
        {
            error = $"Path exceeds maxLength ({maxLength}).";
            return false;
        }
        if (!PosixWorkspacePathRegex().IsMatch(path))
        {
            error = $"Path '{path}' must be a POSIX workspace-relative path (no leading '/', '\\', ':', or control chars).";
            return false;
        }
        foreach (var segment in path.Split('/'))
        {
            if (string.Equals(segment, "..", StringComparison.Ordinal))
            {
                error = $"Path '{path}' must not contain '..' segments.";
                return false;
            }
            var trimmed = segment.TrimEnd(' ', '.');
            var dotIdx = trimmed.IndexOf('.');
            var baseName = dotIdx >= 0 ? trimmed[..dotIdx] : trimmed;
            if (ReservedWindowsDeviceNames.Contains(baseName))
            {
                error = $"Path '{path}' contains reserved device name '{segment}'.";
                return false;
            }
        }
        return true;
    }

    public static bool TryValidateWorkspacePath(
        string posixRelativePath,
        int maxLength,
        string? workspaceRoot,
        Func<string, string?>? workspacePathResolver,
        out string? resolvedPhysicalPath,
        out string? error)
    {
        resolvedPhysicalPath = null;
        if (!IsValidPosixWorkspaceRelativePath(posixRelativePath, maxLength, out error))
            return false;

        if (workspacePathResolver is not null)
        {
            try
            {
                var resolved = workspacePathResolver(posixRelativePath);
                if (string.IsNullOrWhiteSpace(resolved))
                {
                    error = $"Path '{posixRelativePath}' resolved outside the physical workspace root.";
                    return false;
                }
                resolvedPhysicalPath = resolved;
                return true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException)
            {
                error = $"Path '{posixRelativePath}' rejected by workspace confinement: {ex.Message}";
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            error = $"Path '{posixRelativePath}' cannot be confined: host did not configure WorkspaceRoot or ResolveWorkspacePath.";
            return false;
        }

        try
        {
            var physicalRoot = ResolvePhysicalPath(workspaceRoot);
            var combined = Path.Combine(physicalRoot, posixRelativePath.Replace('/', Path.DirectorySeparatorChar));
            var physicalTarget = ResolvePhysicalPath(combined);

            var rootWithSep = physicalRoot.EndsWith(Path.DirectorySeparatorChar)
                ? physicalRoot
                : physicalRoot + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var inside = string.Equals(physicalTarget, physicalRoot, comparison)
                || physicalTarget.StartsWith(rootWithSep, comparison);
            if (!inside)
            {
                error = $"Path '{posixRelativePath}' escapes the physical workspace root.";
                return false;
            }

            resolvedPhysicalPath = physicalTarget;
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException)
        {
            error = $"Path '{posixRelativePath}' failed physical workspace resolution: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Resolves every existing path component through symlinks/junctions via <see cref="FileSystemInfo.ResolveLinkTarget"/>,
    /// mirroring <c>SandboxPathResolver.ResolvePhysicalPath</c> without depending on <c>SwarmCore.Missions</c>.
    /// </summary>
    public static string ResolvePhysicalPath(string path, int linkDepth = 0)
    {
        if (linkDepth > 64)
            throw new UnauthorizedAccessException("Filesystem link chain is cyclic or too deep to resolve.");

        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? throw new ArgumentException("Path has no root.", nameof(path));
        var current = root;
        foreach (var component in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            FileSystemInfo? info = Directory.Exists(current)
                ? new DirectoryInfo(current)
                : File.Exists(current) ? new FileInfo(current) : null;
            if (info is null)
            {
                // Still check for a dangling symlink/reparse point via FileInfo
                var probe = new FileInfo(current);
                if (probe.LinkTarget is not null)
                    throw new UnauthorizedAccessException("A dangling filesystem link cannot be used as a target.");
                continue;
            }

            if (info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true)
                    ?? throw new UnauthorizedAccessException("Cannot resolve a filesystem link target.");
                if (!target.Exists)
                    throw new UnauthorizedAccessException("A dangling filesystem link cannot be used as a target.");
                current = ResolvePhysicalPath(target.FullName, linkDepth + 1);
            }
        }
        return current;
    }

    public static bool ContainsSecret(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        // Portable crystal/0.1 documents must remain Zero-Secret and must never embed local vault {{secret:...}} tokens.
        if (LocalVaultSecretRefRegex().IsMatch(value)) return true;
        if (CredentialPatterns.Describe(value) is not null) return true;
        return !string.Equals(CredentialPatterns.Scrub(value, SecretSentinel), value, StringComparison.Ordinal);
    }

    public static bool ContainsSecretInJsonNode(JsonNode? node, string path, out string? offendingPath)
    {
        offendingPath = null;
        switch (node)
        {
            case null:
                return false;
            case JsonObject obj:
                foreach (var kv in obj)
                {
                    var childPath = $"{path}.{kv.Key}";
                    if (ContainsSecret(kv.Key))
                    {
                        offendingPath = childPath;
                        return true;
                    }
                    if (kv.Value is JsonValue val && TryGetString(val, out var strVal))
                    {
                        if (ContainsSecret(strVal))
                        {
                            offendingPath = childPath;
                            return true;
                        }
                        if (CredentialPatterns.IsCredentialProperty(kv.Key)
                            && !string.IsNullOrWhiteSpace(CredentialPatterns.BlankSecretReferences(strVal))
                            && !strVal.Contains("://", StringComparison.Ordinal))
                        {
                            offendingPath = childPath;
                            return true;
                        }
                    }
                    else if (ContainsSecretInJsonNode(kv.Value, childPath, out offendingPath))
                    {
                        return true;
                    }
                }
                return false;
            case JsonArray arr:
                var stringItems = new List<string>();
                for (var i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is JsonValue v && TryGetString(v, out var s))
                        stringItems.Add(s);
                    if (ContainsSecretInJsonNode(arr[i], $"{path}[{i}]", out offendingPath))
                        return true;
                }
                if (stringItems.Count > 0 && CredentialPatterns.CredentialArgumentValues(stringItems).Count > 0)
                {
                    offendingPath = path;
                    return true;
                }
                return false;
            case JsonValue val when TryGetString(val, out var str):
                if (ContainsSecret(str))
                {
                    offendingPath = path;
                    return true;
                }
                return false;
            default:
                return false;
        }
    }

    internal static bool TryGetString(JsonNode? node, out string value)
    {
        value = string.Empty;
        if (node is not JsonValue jv) return false;
        if (jv.TryGetValue<string>(out var s)) { value = s; return true; }
        if (jv.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.String)
        {
            value = el.GetString()!;
            return true;
        }
        return false;
    }

    internal static bool TryGetBoolean(JsonNode? node, out bool value)
    {
        value = false;
        if (node is not JsonValue jv) return false;
        if (jv.TryGetValue<bool>(out var b)) { value = b; return true; }
        if (jv.TryGetValue<JsonElement>(out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = el.GetBoolean();
            return true;
        }
        return false;
    }

    internal static bool TryGetInt64(JsonNode? node, out long value)
    {
        value = 0;
        if (node is not JsonValue jv) return false;
        if (jv.TryGetValue<long>(out var l)) { value = l; return true; }
        if (jv.TryGetValue<int>(out var i)) { value = i; return true; }
        if (jv.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
            return el.TryGetInt64(out value);
        return false;
    }

    internal static bool TryGetInt32(JsonNode? node, out int value)
    {
        value = 0;
        if (!TryGetInt64(node, out var l) || l is < int.MinValue or > int.MaxValue) return false;
        value = (int)l;
        return true;
    }

    private static bool TryValidateParamValue(
        string name,
        CrystalParamSpec spec,
        JsonNode value,
        string? workspaceRoot,
        Func<string, string?>? workspacePathResolver,
        out string? error)
    {
        error = null;
        switch (spec.Type)
        {
            case CrystalParamType.String:
                if (!TryGetString(value, out var strVal))
                {
                    error = $"Parameter '{name}' must be a string.";
                    return false;
                }
                if (strVal.Length > spec.EffectiveMaxLength)
                {
                    error = $"Parameter '{name}' exceeds maxLength ({spec.EffectiveMaxLength}).";
                    return false;
                }
                if (!PrintableTextRegex().IsMatch(strVal))
                {
                    error = $"Parameter '{name}' contains forbidden control characters.";
                    return false;
                }
                if (spec.EffectiveStringSafetyClass == CrystalStringSafetyClass.StrictToken)
                {
                    if (!IsValidStrictToken(strVal, spec.EffectiveMaxLength, out var tokenErr))
                    {
                        error = $"Parameter '{name}': {tokenErr}";
                        return false;
                    }
                }
                if (spec.Pattern is not null)
                {
                    try
                    {
                        if (!Regex.IsMatch(strVal, $"^(?:{spec.Pattern})$", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)))
                        {
                            error = $"Parameter '{name}' does not match pattern '{spec.Pattern}'.";
                            return false;
                        }
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        error = $"Parameter '{name}' pattern evaluation timed out.";
                        return false;
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                    {
                        error = $"Parameter '{name}' has invalid pattern: {ex.Message}";
                        return false;
                    }
                }
                return true;

            case CrystalParamType.Path:
                if (!TryGetString(value, out var pathVal))
                {
                    error = $"Parameter '{name}' must be a path string.";
                    return false;
                }
                if (!TryValidateWorkspacePath(pathVal, spec.EffectiveMaxLength, workspaceRoot, workspacePathResolver, out _, out var pathErr))
                {
                    error = $"Parameter '{name}': {pathErr}";
                    return false;
                }
                return true;

            case CrystalParamType.Enum:
                if (!TryGetString(value, out var enumVal))
                {
                    error = $"Parameter '{name}' must be an enum string.";
                    return false;
                }
                if (spec.EnumValues is null || !spec.EnumValues.Contains(enumVal, StringComparer.Ordinal))
                {
                    error = $"Parameter '{name}' value '{enumVal}' is not in the declared enum allowlist.";
                    return false;
                }
                return true;

            case CrystalParamType.Integer:
                if (!TryGetInt64(value, out var intVal))
                {
                    error = $"Parameter '{name}' must be an integer.";
                    return false;
                }
                if (spec.Minimum is { } min && intVal < min)
                {
                    error = $"Parameter '{name}' value {intVal} is below minimum {min}.";
                    return false;
                }
                if (spec.Maximum is { } max && intVal > max)
                {
                    error = $"Parameter '{name}' value {intVal} exceeds maximum {max}.";
                    return false;
                }
                return true;

            case CrystalParamType.Boolean:
                if (!TryGetBoolean(value, out _))
                {
                    error = $"Parameter '{name}' must be a boolean.";
                    return false;
                }
                return true;

            default:
                error = $"Parameter '{name}' has unsupported type.";
                return false;
        }
    }

    private static void ValidateParamSpec(string name, CrystalParamSpec spec, List<string> errors, ref string? firstCode)
    {
        if (spec.Description is not null)
        {
            if (spec.Description.Length > 160 || !PrintableTextRegex().IsMatch(spec.Description))
                AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.description must be 0..160 printable chars.");
            else if (ContainsSecret(spec.Description))
                AddError(errors, ref firstCode, "secret_detected", $"Secret detected in parameters.{name}.description.");
        }

        if (spec.Default is not null && ContainsSecretInJsonNode(spec.Default, $"parameters.{name}.default", out _))
            AddError(errors, ref firstCode, "secret_detected", $"Secret detected in parameters.{name}.default.");

        switch (spec.Type)
        {
            case CrystalParamType.String:
                if (spec.SafetyClass is { } sc && !Enum.IsDefined(sc))
                    AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.safetyClass is invalid.");
                if (spec.MaxLength is < 1 or > 512)
                    AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.maxLength must be 1..512.");
                if (spec.Pattern is not null)
                {
                    if (spec.Pattern.Length is < 1 or > 160)
                        AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.pattern must be 1..160 chars.");
                    else if (ContainsSecret(spec.Pattern))
                        AddError(errors, ref firstCode, "secret_detected", $"Secret detected in parameters.{name}.pattern.");
                    else
                    {
                        try { _ = new Regex($"^(?:{spec.Pattern})$", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)); }
                        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                        {
                            AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.pattern invalid: {ex.Message}");
                        }
                    }
                }
                if (spec.EnumValues is not null || spec.Minimum is not null || spec.Maximum is not null)
                    AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name} (string) cannot specify enum/minimum/maximum.");
                if (spec.Default is not null)
                {
                    if (!TryValidateParamValue(name, spec, spec.Default, null, null, out var defErr))
                        AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.default invalid: {defErr}");
                }
                break;

            case CrystalParamType.Path:
                if (spec.MaxLength is < 1 or > 260)
                    AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.maxLength must be 1..260.");
                if (spec.Pattern is not null || spec.SafetyClass is not null || spec.EnumValues is not null || spec.Minimum is not null || spec.Maximum is not null)
                    AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name} (path) has disallowed properties.");
                if (spec.Default is not null)
                {
                    if (!TryGetString(spec.Default, out var defPath))
                        AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.default must be a path string.");
                    else if (!IsValidPosixWorkspaceRelativePath(defPath, spec.EffectiveMaxLength, out var defErr))
                        AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.default invalid: {defErr}");
                }
                break;

            case CrystalParamType.Enum:
                if (spec.EnumValues is null || spec.EnumValues.Count is < 1 or > 64)
                {
                    AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name} (enum) requires 1..64 enum values.");
                }
                else
                {
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var item in spec.EnumValues)
                    {
                        if (string.IsNullOrEmpty(item) || item.Length > 120 || !PrintableTextRegex().IsMatch(item))
                            AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.enum contains invalid item.");
                        else if (!seen.Add(item))
                            AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.enum contains duplicate item '{item}'.");
                        else if (ContainsSecret(item))
                            AddError(errors, ref firstCode, "secret_detected", $"Secret detected in parameters.{name}.enum.");
                    }
                }
                if (spec.Pattern is not null || spec.MaxLength is not null || spec.SafetyClass is not null || spec.Minimum is not null || spec.Maximum is not null)
                    AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name} (enum) has disallowed properties.");
                if (spec.Default is not null)
                {
                    if (!TryValidateParamValue(name, spec, spec.Default, null, null, out var defErr))
                        AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.default invalid: {defErr}");
                }
                break;

            case CrystalParamType.Integer:
                if (spec.Minimum is { } min && spec.Maximum is { } max && min > max)
                    AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.minimum cannot exceed maximum.");
                if (spec.Pattern is not null || spec.MaxLength is not null || spec.SafetyClass is not null || spec.EnumValues is not null)
                    AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name} (integer) has disallowed properties.");
                if (spec.Default is not null)
                {
                    if (!TryValidateParamValue(name, spec, spec.Default, null, null, out var defErr))
                        AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.default invalid: {defErr}");
                }
                break;

            case CrystalParamType.Boolean:
                if (spec.Pattern is not null || spec.MaxLength is not null || spec.SafetyClass is not null || spec.EnumValues is not null || spec.Minimum is not null || spec.Maximum is not null)
                    AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name} (boolean) has disallowed properties.");
                if (spec.Default is not null && !TryGetBoolean(spec.Default, out _))
                    AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.default must be a boolean.");
                break;

            default:
                AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name} has invalid type.");
                break;
        }
    }

    private static void ValidatePrecondition(int index, CrystalPrecondition pre, List<string> errors, ref string? firstCode)
    {
        switch (pre.Kind)
        {
            case CrystalPreconditionKind.FileExists:
                if (pre.Path is null)
                    AddError(errors, ref firstCode, "schema_invalid", $"preconditions[{index}].path is required.");
                else if (!IsValidPosixWorkspaceRelativePath(pre.Path, 260, out var fErr))
                    AddError(errors, ref firstCode, "schema_invalid", $"preconditions[{index}].path invalid: {fErr}");
                else if (ContainsSecret(pre.Path))
                    AddError(errors, ref firstCode, "secret_detected", $"Secret detected in preconditions[{index}].path.");
                if (pre.Sha256 is not null && !Sha256LowerHexRegex().IsMatch(pre.Sha256))
                    AddError(errors, ref firstCode, "schema_invalid", $"preconditions[{index}].sha256 must be 64 lowercase hex chars.");
                if (pre.MinBytes is < 0)
                    AddError(errors, ref firstCode, "schema_invalid", $"preconditions[{index}].minBytes must be >= 0.");
                if (pre.Name is not null || pre.ToolId is not null || pre.Pattern is not null)
                    AddError(errors, ref firstCode, "schema_invalid", $"preconditions[{index}] (file_exists) has disallowed properties.");
                break;

            case CrystalPreconditionKind.DirExists:
                if (pre.Path is null)
                    AddError(errors, ref firstCode, "schema_invalid", $"preconditions[{index}].path is required.");
                else if (!IsValidPosixWorkspaceRelativePath(pre.Path, 260, out var dErr))
                    AddError(errors, ref firstCode, "schema_invalid", $"preconditions[{index}].path invalid: {dErr}");
                else if (ContainsSecret(pre.Path))
                    AddError(errors, ref firstCode, "secret_detected", $"Secret detected in preconditions[{index}].path.");
                if (pre.Sha256 is not null || pre.MinBytes is not null || pre.Name is not null || pre.ToolId is not null || pre.Pattern is not null)
                    AddError(errors, ref firstCode, "schema_invalid", $"preconditions[{index}] (dir_exists) has disallowed properties.");
                break;

            case CrystalPreconditionKind.EnvPresent:
                if (string.IsNullOrEmpty(pre.Name) || !EnvNameRegex().IsMatch(pre.Name))
                    AddError(errors, ref firstCode, "schema_invalid", $"preconditions[{index}].name must match ^[A-Za-z_][A-Za-z0-9_]{{0,127}}$.");
                else if (ContainsSecret(pre.Name))
                    AddError(errors, ref firstCode, "secret_detected", $"Secret detected in preconditions[{index}].name.");
                if (pre.Path is not null || pre.Sha256 is not null || pre.MinBytes is not null || pre.ToolId is not null || pre.Pattern is not null)
                    AddError(errors, ref firstCode, "schema_invalid", $"preconditions[{index}] (env_present) has disallowed properties.");
                break;

            case CrystalPreconditionKind.ToolAvailable:
                if (string.IsNullOrEmpty(pre.ToolId) || pre.ToolId.Length > 160 || !NonWhitespacePrintableRegex().IsMatch(pre.ToolId))
                    AddError(errors, ref firstCode, "schema_invalid", $"preconditions[{index}].toolId is invalid.");
                else if (ContainsSecret(pre.ToolId))
                    AddError(errors, ref firstCode, "secret_detected", $"Secret detected in preconditions[{index}].toolId.");
                if (pre.Path is not null || pre.Sha256 is not null || pre.MinBytes is not null || pre.Name is not null || pre.Pattern is not null)
                    AddError(errors, ref firstCode, "schema_invalid", $"preconditions[{index}] (tool_available) has disallowed properties.");
                break;

            case CrystalPreconditionKind.GitBranch:
                if (string.IsNullOrEmpty(pre.Pattern) || pre.Pattern.Length > 120 || !NonWhitespacePrintableRegex().IsMatch(pre.Pattern))
                    AddError(errors, ref firstCode, "schema_invalid", $"preconditions[{index}].pattern is invalid.");
                else if (ContainsSecret(pre.Pattern))
                    AddError(errors, ref firstCode, "secret_detected", $"Secret detected in preconditions[{index}].pattern.");
                if (pre.Path is not null || pre.Sha256 is not null || pre.MinBytes is not null || pre.Name is not null || pre.ToolId is not null)
                    AddError(errors, ref firstCode, "schema_invalid", $"preconditions[{index}] (git_branch) has disallowed properties.");
                break;

            default:
                AddError(errors, ref firstCode, "schema_invalid", $"preconditions[{index}].kind is invalid.");
                break;
        }
    }

    private static void ValidateBinding(
        int stepIndex,
        int bindingIndex,
        CrystalStep step,
        CrystalBinding binding,
        IReadOnlyDictionary<string, CrystalParamSpec>? parameters,
        bool anyPlainTextParam,
        List<string> seenTargetPointers,
        List<string> errors,
        ref string? firstCode)
    {
        var prefix = $"steps[{stepIndex}].bindings[{bindingIndex}]";
        if (!CrystalJsonPointer.IsValid(binding.TargetPointer, allowEmpty: false))
        {
            AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.targetPointer must be a non-empty valid RFC 6901 pointer.");
        }
        else
        {
            foreach (var existing in seenTargetPointers)
            {
                if (CrystalJsonPointer.AreOverlapping(existing, binding.TargetPointer))
                {
                    AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.targetPointer '{binding.TargetPointer}' duplicates or overlaps '{existing}'.");
                    break;
                }
            }
            seenTargetPointers.Add(binding.TargetPointer);

            if (step.Arguments is not null && !CrystalJsonPointer.TargetExists(step.Arguments, binding.TargetPointer))
                AddError(errors, ref firstCode, "binding_unavailable", $"{prefix}.targetPointer '{binding.TargetPointer}' does not pre-exist in step.arguments.");
        }

        if (binding.Kind == CrystalBindingKind.Direct)
        {
            if (binding.Template is not null || binding.Slots is not null)
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix} (direct) cannot specify template or slots.");
            if (binding.Source is null || !Enum.IsDefined(binding.Source.Value))
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix} (direct) requires a valid source.");
            if (!CrystalJsonPointer.IsValid(binding.SourcePointer, allowEmpty: true))
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.sourcePointer must be a valid RFC 6901 pointer.");

            if (binding.Source == CrystalValueSource.Input)
            {
                if (binding.StepIndex is not null)
                    AddError(errors, ref firstCode, "schema_invalid", $"{prefix} (direct/input) forbids stepIndex.");

                if (binding.SourcePointer is not null)
                {
                    if (binding.SourcePointer.Length == 0)
                    {
                        if (step.SideEffect == CrystalSideEffect.Exec && (anyPlainTextParam || parameters is null || parameters.Count == 0))
                        {
                            AddError(errors, ref firstCode, "authority_changed", $"{prefix}: binding root input ('') into an exec tool is forbidden when parameters are undeclared or any parameter is plain_text.");
                        }
                    }
                    else if (CrystalJsonPointer.IsValid(binding.SourcePointer, allowEmpty: false))
                    {
                        var topParam = CrystalJsonPointer.ParseSegments(binding.SourcePointer)[0];
                        if (parameters is null || !parameters.TryGetValue(topParam, out var pSpec))
                        {
                            AddError(errors, ref firstCode, "binding_unavailable", $"{prefix}: input parameter '{topParam}' is not declared in parameters.");
                        }
                        else if (step.SideEffect == CrystalSideEffect.Exec
                            && pSpec.Type == CrystalParamType.String
                            && pSpec.EffectiveStringSafetyClass == CrystalStringSafetyClass.PlainText)
                        {
                            AddError(errors, ref firstCode, "authority_changed", $"{prefix}: plain_text parameter '{topParam}' cannot be bound into an exec tool.");
                        }
                    }
                }
            }
            else if (binding.Source == CrystalValueSource.PriorResult)
            {
                if (binding.StepIndex is null || binding.StepIndex < 0 || binding.StepIndex >= stepIndex || binding.StepIndex > 31)
                    AddError(errors, ref firstCode, "binding_unavailable", $"{prefix}.stepIndex must satisfy 0 <= stepIndex < {stepIndex}.");
            }
        }
        else if (binding.Kind == CrystalBindingKind.Template)
        {
            if (binding.Source is not null || binding.SourcePointer is not null || binding.StepIndex is not null)
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix} (template) cannot specify source/sourcePointer/stepIndex.");

            if (string.IsNullOrEmpty(binding.Template) || binding.Template.Length > 1000 || !PrintableTextRegex().IsMatch(binding.Template))
            {
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.template must be 1..1000 printable non-control characters.");
            }
            else if (ContainsSecret(binding.Template))
            {
                AddError(errors, ref firstCode, "secret_detected", $"Secret detected in {prefix}.template.");
            }
            else if (!CrystalTemplateEngine.TryExtractPlaceholders(binding.Template, out var placeholders, out var tmplErr))
            {
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.template: {tmplErr}");
            }
            else if (binding.Slots is not null)
            {
                foreach (var ph in placeholders)
                {
                    if (!binding.Slots.ContainsKey(ph))
                        AddError(errors, ref firstCode, "binding_unavailable", $"{prefix}.template references undeclared slot '{ph}'.");
                }
            }

            if (binding.Slots is null || binding.Slots.Count is < 1 or > 16)
            {
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.slots must contain 1..16 entries.");
            }
            else
            {
                foreach (var kv in binding.Slots)
                {
                    var slotPrefix = $"{prefix}.slots.{kv.Key}";
                    if (!CrystalTemplateEngine.IdentifierRegex().IsMatch(kv.Key))
                        AddError(errors, ref firstCode, "schema_invalid", $"Invalid slot name '{kv.Key}' at {slotPrefix}.");

                    var vref = kv.Value;
                    if (!Enum.IsDefined(vref.Source))
                        AddError(errors, ref firstCode, "schema_invalid", $"{slotPrefix}.source is invalid.");
                    if (vref.SafetyClass is { } slotSc && !Enum.IsDefined(slotSc))
                        AddError(errors, ref firstCode, "schema_invalid", $"{slotPrefix}.safetyClass is invalid.");
                    if (!CrystalJsonPointer.IsValid(vref.SourcePointer, allowEmpty: true))
                        AddError(errors, ref firstCode, "schema_invalid", $"{slotPrefix}.sourcePointer is invalid.");

                    if (vref.Source == CrystalValueSource.Input)
                    {
                        if (vref.StepIndex is not null)
                            AddError(errors, ref firstCode, "schema_invalid", $"{slotPrefix} (input) forbids stepIndex.");
                        if (string.IsNullOrEmpty(vref.SourcePointer))
                        {
                            AddError(errors, ref firstCode, "schema_invalid", $"{slotPrefix} (input) cannot use root '' sourcePointer in template.");
                        }
                        else if (CrystalJsonPointer.IsValid(vref.SourcePointer, allowEmpty: false))
                        {
                            var topParam = CrystalJsonPointer.ParseSegments(vref.SourcePointer)[0];
                            if (parameters is null || !parameters.TryGetValue(topParam, out var pSpec))
                            {
                                AddError(errors, ref firstCode, "binding_unavailable", $"{slotPrefix}: input parameter '{topParam}' is not declared in parameters.");
                            }
                            else if (pSpec.Type == CrystalParamType.String && pSpec.EffectiveStringSafetyClass == CrystalStringSafetyClass.PlainText)
                            {
                                AddError(errors, ref firstCode, "authority_changed", $"{slotPrefix}: plain_text parameter '{topParam}' is forbidden inside template bindings.");
                            }
                            else if (vref.SafetyClass is { } declaredSlotClass && Enum.IsDefined(declaredSlotClass) && !SlotSafetyMatchesParam(pSpec.Type, declaredSlotClass))
                            {
                                AddError(errors, ref firstCode, "schema_invalid", $"{slotPrefix}: safetyClass '{CrystalWireNames.ToWire(declaredSlotClass)}' disagrees with parameter '{topParam}' type '{CrystalWireNames.ToWire(pSpec.Type)}'.");
                            }
                        }
                    }
                    else if (vref.Source == CrystalValueSource.PriorResult)
                    {
                        if (vref.StepIndex is null || vref.StepIndex < 0 || vref.StepIndex >= stepIndex || vref.StepIndex > 31)
                            AddError(errors, ref firstCode, "binding_unavailable", $"{slotPrefix}.stepIndex must satisfy 0 <= stepIndex < {stepIndex}.");
                    }
                }
            }
        }
        else
        {
            AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.kind is invalid.");
        }
    }

    private static bool SlotSafetyMatchesParam(CrystalParamType paramType, CrystalSlotSafetyClass slotClass) => paramType switch
    {
        CrystalParamType.String => slotClass == CrystalSlotSafetyClass.StrictToken,
        CrystalParamType.Enum => slotClass == CrystalSlotSafetyClass.StrictToken,
        CrystalParamType.Path => slotClass == CrystalSlotSafetyClass.Path,
        CrystalParamType.Integer => slotClass == CrystalSlotSafetyClass.Integer,
        CrystalParamType.Boolean => slotClass == CrystalSlotSafetyClass.Boolean,
        _ => false,
    };

    private static void ValidateExpectations(int stepIndex, CrystalExpectations exp, List<string> errors, ref string? firstCode)
    {
        var prefix = $"steps[{stepIndex}].expectations";
        if (exp.OutputContains is not null)
        {
            if (exp.OutputContains.Length is < 1 or > 240)
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.outputContains must be 1..240 chars.");
            else if (ContainsSecret(exp.OutputContains))
                AddError(errors, ref firstCode, "secret_detected", $"Secret detected in {prefix}.outputContains.");
        }
        if (exp.OutputNotContains is not null)
        {
            if (exp.OutputNotContains.Length is < 1 or > 240)
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.outputNotContains must be 1..240 chars.");
            else if (ContainsSecret(exp.OutputNotContains))
                AddError(errors, ref firstCode, "secret_detected", $"Secret detected in {prefix}.outputNotContains.");
        }
        if (exp.JsonPointerEquals is not null)
        {
            if (exp.JsonPointerEquals.Count > 16)
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.jsonPointerEquals may contain at most 16 entries.");
            foreach (var kv in exp.JsonPointerEquals)
            {
                if (!CrystalJsonPointer.IsValid(kv.Key, allowEmpty: true))
                    AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.jsonPointerEquals has invalid pointer '{kv.Key}'.");
                else if (ContainsSecret(kv.Key))
                    AddError(errors, ref firstCode, "secret_detected", $"Secret detected in {prefix}.jsonPointerEquals key.");
                if (ContainsSecretInJsonNode(kv.Value, $"{prefix}.jsonPointerEquals[{kv.Key}]", out var secPath))
                    AddError(errors, ref firstCode, "secret_detected", $"Secret detected at '{secPath}'.");
            }
        }
        if (exp.JsonPointerExists is not null)
        {
            if (exp.JsonPointerExists.Count > 16)
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.jsonPointerExists may contain at most 16 items.");
            foreach (var ptr in exp.JsonPointerExists)
            {
                if (!CrystalJsonPointer.IsValid(ptr, allowEmpty: true))
                    AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.jsonPointerExists has invalid pointer '{ptr}'.");
                else if (ContainsSecret(ptr))
                    AddError(errors, ref firstCode, "secret_detected", $"Secret detected in {prefix}.jsonPointerExists.");
            }
        }
    }

    // ── JSON Parsing Helpers (strict additionalProperties / oneOf) ────────────────

    private static CrystalParamSpec? ParseParamSpec(string name, JsonObject obj, List<string> errors, ref string? firstCode)
    {
        var typeStr = RequireString(obj, "type", errors, ref firstCode, $"parameters.{name}");
        if (typeStr is null || !CrystalWireNames.TryParseParamType(typeStr, out var type))
        {
            if (typeStr is not null)
                AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.type '{typeStr}' is invalid.");
            return null;
        }

        var allowed = type switch
        {
            CrystalParamType.String => AllowedStringParamProps,
            CrystalParamType.Path => AllowedPathParamProps,
            CrystalParamType.Enum => AllowedEnumParamProps,
            CrystalParamType.Integer => AllowedIntegerParamProps,
            CrystalParamType.Boolean => AllowedBooleanParamProps,
            _ => AllowedStringParamProps,
        };
        CheckAllowedProperties(obj, allowed, $"parameters.{name}", errors, ref firstCode);

        string? description = null;
        if (obj.TryGetPropertyValue("description", out var descNode))
        {
            if (!TryGetString(descNode, out description))
                AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.description must be a string.");
        }

        bool? required = null;
        if (obj.TryGetPropertyValue("required", out var reqNode))
        {
            if (TryGetBoolean(reqNode, out var r)) required = r;
            else AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.required must be a boolean.");
        }

        JsonNode? defaultVal = obj.TryGetPropertyValue("default", out var defNode) ? defNode?.DeepClone() : null;
        if (obj.ContainsKey("default") && defaultVal is null)
            AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.default cannot be null.");

        string? pattern = null;
        if (obj.TryGetPropertyValue("pattern", out var patNode))
        {
            if (!TryGetString(patNode, out pattern))
                AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.pattern must be a string.");
        }

        int? maxLength = null;
        if (obj.TryGetPropertyValue("maxLength", out var mlNode))
        {
            if (TryGetInt32(mlNode, out var ml)) maxLength = ml;
            else AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.maxLength must be an integer.");
        }

        CrystalStringSafetyClass? safetyClass = null;
        if (obj.TryGetPropertyValue("safetyClass", out var scNode))
        {
            if (!TryGetString(scNode, out var scStr) || !CrystalWireNames.TryParseStringSafetyClass(scStr, out var sc))
                AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.safetyClass is invalid.");
            else safetyClass = sc;
        }

        List<string>? enumValues = null;
        if (obj.TryGetPropertyValue("enum", out var enumNode))
        {
            if (enumNode is not JsonArray arr)
                AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.enum must be an array.");
            else
            {
                enumValues = new List<string>(arr.Count);
                foreach (var item in arr)
                {
                    if (!TryGetString(item, out var s))
                        AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.enum items must be strings.");
                    else
                        enumValues.Add(s);
                }
            }
        }

        long? minimum = null;
        if (obj.TryGetPropertyValue("minimum", out var minNode))
        {
            if (TryGetInt64(minNode, out var min)) minimum = min;
            else AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.minimum must be an integer.");
        }

        long? maximum = null;
        if (obj.TryGetPropertyValue("maximum", out var maxNode))
        {
            if (TryGetInt64(maxNode, out var max)) maximum = max;
            else AddError(errors, ref firstCode, "schema_invalid", $"parameters.{name}.maximum must be an integer.");
        }

        return new CrystalParamSpec
        {
            Type = type,
            Description = description,
            Required = required,
            Default = defaultVal,
            Pattern = pattern,
            MaxLength = maxLength,
            SafetyClass = safetyClass,
            EnumValues = enumValues,
            Minimum = minimum,
            Maximum = maximum,
        };
    }

    private static CrystalPrecondition? ParsePrecondition(int index, JsonObject obj, List<string> errors, ref string? firstCode)
    {
        var prefix = $"preconditions[{index}]";
        var kindStr = RequireString(obj, "kind", errors, ref firstCode, prefix);
        if (kindStr is null || !CrystalWireNames.TryParsePreconditionKind(kindStr, out var kind))
        {
            if (kindStr is not null)
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.kind '{kindStr}' is invalid.");
            return null;
        }

        var allowed = kind switch
        {
            CrystalPreconditionKind.FileExists => AllowedFileExistsProps,
            CrystalPreconditionKind.DirExists => AllowedDirExistsProps,
            CrystalPreconditionKind.EnvPresent => AllowedEnvPresentProps,
            CrystalPreconditionKind.ToolAvailable => AllowedToolAvailableProps,
            CrystalPreconditionKind.GitBranch => AllowedGitBranchProps,
            _ => AllowedFileExistsProps,
        };
        CheckAllowedProperties(obj, allowed, prefix, errors, ref firstCode);

        string? path = null, sha256 = null, name = null, toolId = null, pattern = null;
        long? minBytes = null;

        if (kind is CrystalPreconditionKind.FileExists or CrystalPreconditionKind.DirExists)
            path = RequireString(obj, "path", errors, ref firstCode, prefix);

        if (kind == CrystalPreconditionKind.FileExists)
        {
            if (obj.TryGetPropertyValue("sha256", out var shaNode))
            {
                if (!TryGetString(shaNode, out sha256))
                    AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.sha256 must be a string.");
            }
            if (obj.TryGetPropertyValue("minBytes", out var mbNode))
            {
                if (TryGetInt64(mbNode, out var mb)) minBytes = mb;
                else AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.minBytes must be an integer.");
            }
        }
        else if (kind == CrystalPreconditionKind.EnvPresent)
        {
            name = RequireString(obj, "name", errors, ref firstCode, prefix);
        }
        else if (kind == CrystalPreconditionKind.ToolAvailable)
        {
            toolId = RequireString(obj, "toolId", errors, ref firstCode, prefix);
        }
        else if (kind == CrystalPreconditionKind.GitBranch)
        {
            pattern = RequireString(obj, "pattern", errors, ref firstCode, prefix);
        }

        return new CrystalPrecondition
        {
            Kind = kind,
            Path = path,
            Sha256 = sha256,
            MinBytes = minBytes,
            Name = name,
            ToolId = toolId,
            Pattern = pattern,
        };
    }

    private static CrystalStep? ParseStep(int index, JsonObject obj, List<string> errors, ref string? firstCode)
    {
        var prefix = $"steps[{index}]";
        CheckAllowedProperties(obj, AllowedStepProperties, prefix, errors, ref firstCode);

        var id = RequireString(obj, "id", errors, ref firstCode, prefix) ?? string.Empty;
        var toolId = RequireString(obj, "toolId", errors, ref firstCode, prefix) ?? string.Empty;
        var effStr = RequireString(obj, "sideEffect", errors, ref firstCode, prefix);
        var sideEffect = CrystalSideEffect.Destructive;
        if (effStr is not null && !CrystalWireNames.TryParseSideEffect(effStr, out sideEffect))
            AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.sideEffect '{effStr}' is invalid.");

        JsonObject arguments;
        if (!obj.TryGetPropertyValue("arguments", out var argsNode) || argsNode is not JsonObject argsObj)
        {
            AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.arguments is required and must be an object.");
            arguments = new JsonObject();
        }
        else
        {
            arguments = argsObj.DeepClone().AsObject();
        }

        List<CrystalBinding>? bindings = null;
        if (obj.TryGetPropertyValue("bindings", out var bindingsNode))
        {
            if (bindingsNode is not JsonArray arr)
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.bindings must be an array.");
            else
            {
                bindings = new List<CrystalBinding>(arr.Count);
                for (var bIdx = 0; bIdx < arr.Count; bIdx++)
                {
                    if (arr[bIdx] is not JsonObject bObj)
                    {
                        AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.bindings[{bIdx}] must be an object.");
                        continue;
                    }
                    var binding = ParseBinding(prefix, bIdx, bObj, errors, ref firstCode);
                    if (binding is not null) bindings.Add(binding);
                }
            }
        }

        var timeoutSeconds = 120;
        if (obj.TryGetPropertyValue("timeoutSeconds", out var timeoutNode))
        {
            if (!TryGetInt32(timeoutNode, out timeoutSeconds))
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.timeoutSeconds must be an integer.");
        }

        CrystalExpectations? expectations = null;
        if (obj.TryGetPropertyValue("expectations", out var expNode))
        {
            if (expNode is not JsonObject expObj)
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.expectations must be an object.");
            else
                expectations = ParseExpectations(prefix, expObj, errors, ref firstCode);
        }

        return new CrystalStep
        {
            Id = id,
            ToolId = toolId,
            SideEffect = sideEffect,
            Arguments = arguments,
            Bindings = bindings,
            TimeoutSeconds = timeoutSeconds,
            Expectations = expectations,
        };
    }

    private static CrystalBinding? ParseBinding(string stepPrefix, int bIdx, JsonObject obj, List<string> errors, ref string? firstCode)
    {
        var prefix = $"{stepPrefix}.bindings[{bIdx}]";
        var kindStr = RequireString(obj, "kind", errors, ref firstCode, prefix);
        if (kindStr is null || !CrystalWireNames.TryParseBindingKind(kindStr, out var kind))
        {
            if (kindStr is not null)
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.kind '{kindStr}' is invalid.");
            return null;
        }

        var targetPointer = RequireString(obj, "targetPointer", errors, ref firstCode, prefix) ?? string.Empty;

        if (kind == CrystalBindingKind.Direct)
        {
            var srcStr = RequireString(obj, "source", errors, ref firstCode, prefix);
            if (srcStr is null || !CrystalWireNames.TryParseValueSource(srcStr, out var source))
            {
                if (srcStr is not null)
                    AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.source '{srcStr}' is invalid.");
                return null;
            }

            CheckAllowedProperties(obj,
                source == CrystalValueSource.Input ? AllowedDirectInputBindingProps : AllowedDirectPriorBindingProps,
                prefix, errors, ref firstCode);

            var sourcePointer = RequireString(obj, "sourcePointer", errors, ref firstCode, prefix) ?? string.Empty;
            int? stepIndex = null;
            if (source == CrystalValueSource.PriorResult)
            {
                if (!obj.TryGetPropertyValue("stepIndex", out var siNode) || !TryGetInt32(siNode, out var si))
                    AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.stepIndex is required and must be an integer.");
                else
                    stepIndex = si;
            }

            return new CrystalBinding
            {
                Kind = CrystalBindingKind.Direct,
                TargetPointer = targetPointer,
                Source = source,
                SourcePointer = sourcePointer,
                StepIndex = stepIndex,
            };
        }
        else
        {
            CheckAllowedProperties(obj, AllowedTemplateBindingProps, prefix, errors, ref firstCode);
            var template = RequireString(obj, "template", errors, ref firstCode, prefix) ?? string.Empty;
            Dictionary<string, CrystalValueRef>? slots = null;
            if (!obj.TryGetPropertyValue("slots", out var slotsNode) || slotsNode is not JsonObject slotsObj)
            {
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.slots is required and must be an object.");
            }
            else
            {
                slots = new Dictionary<string, CrystalValueRef>(StringComparer.Ordinal);
                foreach (var kv in slotsObj)
                {
                    if (kv.Value is not JsonObject vObj)
                    {
                        AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.slots.{kv.Key} must be an object.");
                        continue;
                    }
                    var vref = ParseValueRef($"{prefix}.slots.{kv.Key}", vObj, errors, ref firstCode);
                    if (vref is not null) slots[kv.Key] = vref;
                }
            }

            return new CrystalBinding
            {
                Kind = CrystalBindingKind.Template,
                TargetPointer = targetPointer,
                Template = template,
                Slots = slots,
            };
        }
    }

    private static CrystalValueRef? ParseValueRef(string prefix, JsonObject obj, List<string> errors, ref string? firstCode)
    {
        var srcStr = RequireString(obj, "source", errors, ref firstCode, prefix);
        if (srcStr is null || !CrystalWireNames.TryParseValueSource(srcStr, out var source))
        {
            if (srcStr is not null)
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.source '{srcStr}' is invalid.");
            return null;
        }

        CheckAllowedProperties(obj,
            source == CrystalValueSource.Input ? AllowedInputValueRefProps : AllowedPriorValueRefProps,
            prefix, errors, ref firstCode);

        var sourcePointer = RequireString(obj, "sourcePointer", errors, ref firstCode, prefix) ?? string.Empty;
        int? stepIndex = null;
        if (source == CrystalValueSource.PriorResult)
        {
            if (!obj.TryGetPropertyValue("stepIndex", out var siNode) || !TryGetInt32(siNode, out var si))
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.stepIndex is required and must be an integer.");
            else
                stepIndex = si;
        }

        CrystalSlotSafetyClass? safetyClass = null;
        if (obj.TryGetPropertyValue("safetyClass", out var scNode))
        {
            if (!TryGetString(scNode, out var scStr) || !CrystalWireNames.TryParseSlotSafetyClass(scStr, out var sc))
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.safetyClass is invalid.");
            else
                safetyClass = sc;
        }

        return new CrystalValueRef
        {
            Source = source,
            SourcePointer = sourcePointer,
            StepIndex = stepIndex,
            SafetyClass = safetyClass,
        };
    }

    private static CrystalExpectations ParseExpectations(string stepPrefix, JsonObject obj, List<string> errors, ref string? firstCode)
    {
        var prefix = $"{stepPrefix}.expectations";
        CheckAllowedProperties(obj, AllowedExpectationProperties, prefix, errors, ref firstCode);

        int? exitCode = null;
        if (obj.TryGetPropertyValue("exitCode", out var ecNode))
        {
            if (TryGetInt32(ecNode, out var ec)) exitCode = ec;
            else AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.exitCode must be an integer.");
        }

        string? outputContains = null;
        if (obj.TryGetPropertyValue("outputContains", out var ocNode))
        {
            if (!TryGetString(ocNode, out outputContains))
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.outputContains must be a string.");
        }

        string? outputNotContains = null;
        if (obj.TryGetPropertyValue("outputNotContains", out var oncNode))
        {
            if (!TryGetString(oncNode, out outputNotContains))
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.outputNotContains must be a string.");
        }

        Dictionary<string, JsonNode?>? jsonPointerEquals = null;
        if (obj.TryGetPropertyValue("jsonPointerEquals", out var eqNode))
        {
            if (eqNode is not JsonObject eqObj)
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.jsonPointerEquals must be an object.");
            else
            {
                jsonPointerEquals = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                foreach (var kv in eqObj)
                    jsonPointerEquals[kv.Key] = kv.Value?.DeepClone();
            }
        }

        List<string>? jsonPointerExists = null;
        if (obj.TryGetPropertyValue("jsonPointerExists", out var exNode))
        {
            if (exNode is not JsonArray exArr)
                AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.jsonPointerExists must be an array.");
            else
            {
                jsonPointerExists = new List<string>(exArr.Count);
                foreach (var item in exArr)
                {
                    if (!TryGetString(item, out var ptr))
                        AddError(errors, ref firstCode, "schema_invalid", $"{prefix}.jsonPointerExists items must be strings.");
                    else
                        jsonPointerExists.Add(ptr);
                }
            }
        }

        return new CrystalExpectations
        {
            ExitCode = exitCode,
            OutputContains = outputContains,
            OutputNotContains = outputNotContains,
            JsonPointerEquals = jsonPointerEquals,
            JsonPointerExists = jsonPointerExists,
        };
    }

    private static CrystalSafetyPolicy ParseSafety(JsonObject obj, List<string> errors, ref string? firstCode)
    {
        CheckAllowedProperties(obj, AllowedSafetyProperties, "safety", errors, ref firstCode);

        List<CrystalSideEffect>? allowed = null;
        if (obj.TryGetPropertyValue("allowedSideEffects", out var effNode))
        {
            if (effNode is not JsonArray arr)
                AddError(errors, ref firstCode, "schema_invalid", "safety.allowedSideEffects must be an array.");
            else
            {
                allowed = new List<CrystalSideEffect>(arr.Count);
                foreach (var item in arr)
                {
                    if (!TryGetString(item, out var s) || !CrystalWireNames.TryParseSideEffect(s, out var eff))
                        AddError(errors, ref firstCode, "schema_invalid", "safety.allowedSideEffects contains invalid value.");
                    else
                        allowed.Add(eff);
                }
            }
        }

        var requireConfirmation = false;
        if (obj.TryGetPropertyValue("requireConfirmation", out var rcNode))
        {
            if (!TryGetBoolean(rcNode, out requireConfirmation))
                AddError(errors, ref firstCode, "schema_invalid", "safety.requireConfirmation must be a boolean.");
        }

        return new CrystalSafetyPolicy
        {
            AllowedSideEffects = allowed,
            RequireConfirmation = requireConfirmation,
        };
    }

    private static CrystalOutputSpec ParseOutput(JsonObject obj, List<string> errors, ref string? firstCode)
    {
        CheckAllowedProperties(obj, AllowedOutputProperties, "output", errors, ref firstCode);
        var summaryTemplate = RequireString(obj, "summaryTemplate", errors, ref firstCode, "output") ?? string.Empty;
        return new CrystalOutputSpec { SummaryTemplate = summaryTemplate };
    }

    // ── JSON Serialization Helpers ────────────────────────────────────────────────

    private static JsonObject ParamSpecToJson(CrystalParamSpec spec)
    {
        var obj = new JsonObject
        {
            ["type"] = CrystalWireNames.ToWire(spec.Type),
        };
        if (spec.Description is not null) obj["description"] = spec.Description;
        if (spec.Required is { } req) obj["required"] = req;
        if (spec.Default is not null) obj["default"] = spec.Default.DeepClone();
        if (spec.Pattern is not null) obj["pattern"] = spec.Pattern;
        if (spec.MaxLength is { } ml) obj["maxLength"] = ml;
        if (spec.SafetyClass is { } sc) obj["safetyClass"] = CrystalWireNames.ToWire(sc);
        if (spec.EnumValues is not null)
        {
            var arr = new JsonArray();
            foreach (var v in spec.EnumValues) arr.Add(v);
            obj["enum"] = arr;
        }
        if (spec.Minimum is { } min) obj["minimum"] = min;
        if (spec.Maximum is { } max) obj["maximum"] = max;
        return obj;
    }

    private static JsonObject PreconditionToJson(CrystalPrecondition pre)
    {
        var obj = new JsonObject
        {
            ["kind"] = CrystalWireNames.ToWire(pre.Kind),
        };
        if (pre.Path is not null) obj["path"] = pre.Path;
        if (pre.Sha256 is not null) obj["sha256"] = pre.Sha256;
        if (pre.MinBytes is { } mb) obj["minBytes"] = mb;
        if (pre.Name is not null) obj["name"] = pre.Name;
        if (pre.ToolId is not null) obj["toolId"] = pre.ToolId;
        if (pre.Pattern is not null) obj["pattern"] = pre.Pattern;
        return obj;
    }

    private static JsonObject StepToJson(CrystalStep step)
    {
        var obj = new JsonObject
        {
            ["id"] = step.Id,
            ["toolId"] = step.ToolId,
            ["sideEffect"] = CrystalWireNames.ToWire(step.SideEffect),
            ["arguments"] = step.Arguments.DeepClone(),
        };
        if (step.Bindings is { Count: > 0 })
        {
            var bArr = new JsonArray();
            foreach (var b in step.Bindings) bArr.Add(BindingToJson(b));
            obj["bindings"] = bArr;
        }
        if (step.TimeoutSeconds != 120)
            obj["timeoutSeconds"] = step.TimeoutSeconds;
        if (step.Expectations is not null)
        {
            var exp = new JsonObject();
            if (step.Expectations.ExitCode is { } ec) exp["exitCode"] = ec;
            if (step.Expectations.OutputContains is not null) exp["outputContains"] = step.Expectations.OutputContains;
            if (step.Expectations.OutputNotContains is not null) exp["outputNotContains"] = step.Expectations.OutputNotContains;
            if (step.Expectations.JsonPointerEquals is { Count: > 0 })
            {
                var eq = new JsonObject();
                foreach (var kv in step.Expectations.JsonPointerEquals) eq[kv.Key] = kv.Value?.DeepClone();
                exp["jsonPointerEquals"] = eq;
            }
            if (step.Expectations.JsonPointerExists is { Count: > 0 })
            {
                var ex = new JsonArray();
                foreach (var ptr in step.Expectations.JsonPointerExists) ex.Add(ptr);
                exp["jsonPointerExists"] = ex;
            }
            obj["expectations"] = exp;
        }
        return obj;
    }

    private static JsonObject BindingToJson(CrystalBinding b)
    {
        var obj = new JsonObject
        {
            ["kind"] = CrystalWireNames.ToWire(b.Kind),
            ["targetPointer"] = b.TargetPointer,
        };
        if (b.Kind == CrystalBindingKind.Direct)
        {
            obj["source"] = CrystalWireNames.ToWire(b.Source!.Value);
            obj["sourcePointer"] = b.SourcePointer!;
            if (b.StepIndex is { } si) obj["stepIndex"] = si;
        }
        else
        {
            obj["template"] = b.Template!;
            var slots = new JsonObject();
            foreach (var kv in b.Slots!)
            {
                var vObj = new JsonObject
                {
                    ["source"] = CrystalWireNames.ToWire(kv.Value.Source),
                    ["sourcePointer"] = kv.Value.SourcePointer,
                };
                if (kv.Value.StepIndex is { } si) vObj["stepIndex"] = si;
                if (kv.Value.SafetyClass is { } sc) vObj["safetyClass"] = CrystalWireNames.ToWire(sc);
                slots[kv.Key] = vObj;
            }
            obj["slots"] = slots;
        }
        return obj;
    }

    private static string? RequireString(JsonObject obj, string prop, List<string> errors, ref string? firstCode, string? prefix = null)
    {
        var label = prefix is null ? prop : $"{prefix}.{prop}";
        if (!obj.TryGetPropertyValue(prop, out var node))
        {
            AddError(errors, ref firstCode, "schema_invalid", $"Required property '{label}' is missing.");
            return null;
        }
        if (!TryGetString(node, out var value))
        {
            AddError(errors, ref firstCode, "schema_invalid", $"Property '{label}' must be a string.");
            return null;
        }
        return value;
    }

    private static void CheckAllowedProperties(JsonObject obj, HashSet<string> allowed, string prefix, List<string> errors, ref string? firstCode)
    {
        foreach (var kv in obj)
        {
            if (!allowed.Contains(kv.Key))
                AddError(errors, ref firstCode, "schema_invalid", $"Unknown property '{prefix}.{kv.Key}'.");
        }
    }

    private static void CheckNoControlCharsInNode(JsonNode? node, string path, List<string> errors, ref string? firstCode)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var kv in obj)
                {
                    if (!PrintableTextRegex().IsMatch(kv.Key))
                        AddError(errors, ref firstCode, "schema_invalid", $"Forbidden control character in property key at '{path}'.");
                    CheckNoControlCharsInNode(kv.Value, $"{path}.{kv.Key}", errors, ref firstCode);
                }
                break;
            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                    CheckNoControlCharsInNode(arr[i], $"{path}[{i}]", errors, ref firstCode);
                break;
            case JsonValue val when TryGetString(val, out var str):
                if (!PrintableTextRegex().IsMatch(str))
                    AddError(errors, ref firstCode, "schema_invalid", $"Forbidden control character in string at '{path}'.");
                break;
        }
    }

    internal static bool HasForbiddenControlCharsInNode(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var kv in obj)
                    if (!PrintableTextRegex().IsMatch(kv.Key) || HasForbiddenControlCharsInNode(kv.Value)) return true;
                return false;
            case JsonArray arr:
                foreach (var item in arr)
                    if (HasForbiddenControlCharsInNode(item)) return true;
                return false;
            case JsonValue val when TryGetString(val, out var str):
                return !PrintableTextRegex().IsMatch(str);
            default:
                return false;
        }
    }

    private static void AddError(List<string> errors, ref string? firstCode, string code, string message)
    {
        firstCode ??= code;
        errors.Add(message);
    }
}
