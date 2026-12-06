using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SwarmCore.Agent.Procedures;

/// <summary>
/// Zero-dependency RFC 8785 (JSON Canonicalization Scheme, JCS) serializer and portable
/// <c>crystal/0.1</c> SHA-256 fingerprint helpers.
/// </summary>
public static class CrystalJcsCanonicalizer
{
    private const long MaxSafeInteger = 9_007_199_254_740_991L; // 2^53 - 1
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Serializes a <see cref="JsonNode"/> into RFC 8785 canonical JSON.</summary>
    public static string Serialize(JsonNode? node)
    {
        var sb = new StringBuilder();
        WriteNode(sb, node);
        return sb.ToString();
    }

    /// <summary>Serializes a <see cref="JsonElement"/> into RFC 8785 canonical JSON.</summary>
    public static string Serialize(JsonElement element)
    {
        var sb = new StringBuilder();
        WriteElement(sb, element);
        return sb.ToString();
    }

    /// <summary>Computes the 64-character lowercase hexadecimal SHA-256 digest of the RFC 8785 canonical JSON representation.</summary>
    public static string Sha256HexLower(JsonNode? node)
        => Sha256HexLower(Serialize(node));

    /// <summary>Computes the 64-character lowercase hexadecimal SHA-256 digest of UTF-8 text (rejects unpaired surrogates).</summary>
    public static string Sha256HexLower(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Convert.ToHexStringLower(SHA256.HashData(StrictUtf8.GetBytes(text)));
    }

    /// <summary>
    /// Computes the portable <c>toolFingerprint</c> per <c>SPEC-v0.1.md</c> §3.1:
    /// SHA-256(JCS) of the sorted array of distinct tools referenced by <c>steps[]</c>,
    /// hashing only <c>{ toolId, sideEffect, inputSchema, implementationFingerprint }</c>.
    /// Unrelated catalog tools, CLR type names, and prose descriptions are never included.
    /// </summary>
    public static string ComputeToolFingerprint(IEnumerable<CrystalToolDescriptor> referencedTools)
    {
        ArgumentNullException.ThrowIfNull(referencedTools);
        var distinct = new Dictionary<string, CrystalToolDescriptor>(StringComparer.Ordinal);
        foreach (var tool in referencedTools)
        {
            if (tool is null) continue;
            distinct.TryAdd(tool.ToolId, tool);
        }

        var array = new JsonArray();
        foreach (var tool in distinct.Values.OrderBy(t => t.ToolId, StringComparer.Ordinal))
        {
            array.Add(new JsonObject
            {
                ["toolId"] = tool.ToolId,
                ["sideEffect"] = CrystalWireNames.ToWire(tool.SideEffect),
                ["inputSchema"] = tool.InputSchema?.DeepClone() ?? new JsonObject(),
                ["implementationFingerprint"] = tool.ImplementationFingerprint ?? string.Empty,
            });
        }

        return Sha256HexLower(array);
    }

    /// <summary>
    /// Computes the portable <c>bindingFingerprint</c> per <c>SPEC-v0.1.md</c> §3.1.
    /// </summary>
    public static string ComputeBindingFingerprint(string verifierId, string scopeId, string slug, CrystalMode mode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verifierId);
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);

        var preimage = new JsonObject
        {
            ["specVersion"] = CrystalDocument.CurrentSpecVersion,
            ["verifierId"] = verifierId,
            ["scopeId"] = scopeId,
            ["slug"] = slug,
            ["mode"] = CrystalWireNames.ToWire(mode),
        };
        return Sha256HexLower(preimage);
    }

    /// <summary>
    /// Computes the portable <c>preconditionsFingerprint</c> per <c>SPEC-v0.1.md</c> §3.1
    /// over the ordered array of evaluated precondition baselines.
    /// </summary>
    public static string ComputePreconditionsFingerprint(IReadOnlyList<JsonObject> evaluatedBaselines)
    {
        ArgumentNullException.ThrowIfNull(evaluatedBaselines);
        var array = new JsonArray();
        foreach (var baseline in evaluatedBaselines)
            array.Add(baseline.DeepClone());
        return Sha256HexLower(array);
    }

    /// <summary>
    /// Computes the portable <c>safetyFingerprint</c> per <c>SPEC-v0.1.md</c> §3.1.
    /// </summary>
    public static string ComputeSafetyFingerprint(
        IReadOnlyList<CrystalSideEffect> allowedSideEffects,
        bool requireConfirmation,
        string policyVersion)
    {
        ArgumentNullException.ThrowIfNull(allowedSideEffects);
        var sorted = new JsonArray();
        foreach (var name in allowedSideEffects
            .Select(CrystalWireNames.ToWire)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal))
        {
            sorted.Add(name);
        }

        var preimage = new JsonObject
        {
            ["allowedSideEffects"] = sorted,
            ["requireConfirmation"] = requireConfirmation,
            ["policyVersion"] = policyVersion ?? string.Empty,
        };
        return Sha256HexLower(preimage);
    }

    /// <summary>Compares two JSON nodes for JCS canonical equivalence (treats <c>1</c> and <c>1.0</c> as equal).</summary>
    public static bool CanonicalEquals(JsonNode? left, JsonNode? right)
        => string.Equals(Serialize(left), Serialize(right), StringComparison.Ordinal);

    private static void WriteNode(StringBuilder sb, JsonNode? node)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                return;
            case JsonObject obj:
                sb.Append('{');
                var firstProp = true;
                foreach (var kv in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (!firstProp) sb.Append(',');
                    firstProp = false;
                    WriteString(sb, kv.Key);
                    sb.Append(':');
                    WriteNode(sb, kv.Value);
                }
                sb.Append('}');
                return;
            case JsonArray arr:
                sb.Append('[');
                for (var i = 0; i < arr.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteNode(sb, arr[i]);
                }
                sb.Append(']');
                return;
            case JsonValue val:
                WriteJsonValue(sb, val);
                return;
            default:
                throw new NotSupportedException($"Unsupported JsonNode type '{node.GetType().FullName}'.");
        }
    }

    private static void WriteJsonValue(StringBuilder sb, JsonValue val)
    {
        if (val.TryGetValue<JsonElement>(out var element))
        {
            WriteElement(sb, element);
            return;
        }

        switch (val.GetValueKind())
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                sb.Append("null");
                return;
            case JsonValueKind.True:
                sb.Append("true");
                return;
            case JsonValueKind.False:
                sb.Append("false");
                return;
            case JsonValueKind.String:
                WriteString(sb, val.GetValue<string>());
                return;
            case JsonValueKind.Number:
                WriteNumberValue(sb, val);
                return;
            default:
                using (var doc = JsonDocument.Parse(val.ToJsonString()))
                    WriteElement(sb, doc.RootElement);
                return;
        }
    }

    private static void WriteElement(StringBuilder sb, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                sb.Append("null");
                return;
            case JsonValueKind.True:
                sb.Append("true");
                return;
            case JsonValueKind.False:
                sb.Append("false");
                return;
            case JsonValueKind.String:
                WriteString(sb, element.GetString()!);
                return;
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var l) && l is >= -MaxSafeInteger and <= MaxSafeInteger)
                {
                    // Guard against "-0" serialized in raw JSON by normalizing zero via long.
                    sb.Append(l.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    FormatEs6Number(sb, element.GetDouble());
                }
                return;
            case JsonValueKind.Object:
                sb.Append('{');
                var seenKeys = new HashSet<string>(StringComparer.Ordinal);
                var props = new List<JsonProperty>();
                foreach (var prop in element.EnumerateObject())
                {
                    if (!seenKeys.Add(prop.Name))
                        throw new ArgumentException($"RFC 8785 JCS forbids duplicate JSON object property '{prop.Name}'.", nameof(element));
                    props.Add(prop);
                }
                props.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
                for (var i = 0; i < props.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteString(sb, props[i].Name);
                    sb.Append(':');
                    WriteElement(sb, props[i].Value);
                }
                sb.Append('}');
                return;
            case JsonValueKind.Array:
                sb.Append('[');
                var firstItem = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!firstItem) sb.Append(',');
                    firstItem = false;
                    WriteElement(sb, item);
                }
                sb.Append(']');
                return;
        }
    }

    private static void WriteNumberValue(StringBuilder sb, JsonValue val)
    {
        if (val.TryGetValue<int>(out var i32))
        {
            sb.Append(i32.ToString(CultureInfo.InvariantCulture));
            return;
        }
        if (val.TryGetValue<long>(out var i64))
        {
            if (i64 is >= -MaxSafeInteger and <= MaxSafeInteger)
                sb.Append(i64.ToString(CultureInfo.InvariantCulture));
            else
                FormatEs6Number(sb, i64);
            return;
        }
        if (val.TryGetValue<uint>(out var u32))
        {
            sb.Append(u32.ToString(CultureInfo.InvariantCulture));
            return;
        }
        if (val.TryGetValue<ulong>(out var u64))
        {
            if (u64 <= (ulong)MaxSafeInteger)
                sb.Append(u64.ToString(CultureInfo.InvariantCulture));
            else
                FormatEs6Number(sb, u64);
            return;
        }
        if (val.TryGetValue<short>(out var i16))
        {
            sb.Append(i16.ToString(CultureInfo.InvariantCulture));
            return;
        }
        if (val.TryGetValue<ushort>(out var u16))
        {
            sb.Append(u16.ToString(CultureInfo.InvariantCulture));
            return;
        }
        if (val.TryGetValue<byte>(out var u8))
        {
            sb.Append(u8.ToString(CultureInfo.InvariantCulture));
            return;
        }
        if (val.TryGetValue<sbyte>(out var i8))
        {
            sb.Append(i8.ToString(CultureInfo.InvariantCulture));
            return;
        }
        if (val.TryGetValue<double>(out var d))
        {
            FormatEs6Number(sb, d);
            return;
        }
        if (val.TryGetValue<float>(out var f))
        {
            if (float.IsNaN(f) || float.IsInfinity(f))
                throw new ArgumentException("RFC 8785 JCS forbids NaN and Infinity JSON numbers.", nameof(val));
            FormatEs6Number(sb, double.Parse(f.ToString("G", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
            return;
        }
        if (val.TryGetValue<decimal>(out var dec))
        {
            FormatEs6Number(sb, (double)dec);
            return;
        }

        using var doc = JsonDocument.Parse(val.ToJsonString());
        WriteElement(sb, doc.RootElement);
    }

    /// <summary>
    /// Formats an IEEE-754 double according to RFC 8785 §3.2.2.3 (ECMAScript <c>Number::toString</c>).
    /// </summary>
    internal static void FormatEs6Number(StringBuilder sb, double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            throw new ArgumentException("RFC 8785 JCS forbids NaN and Infinity JSON numbers.", nameof(value));

        if (value == 0.0)
        {
            sb.Append('0');
            return;
        }

        if (value < 0.0)
        {
            sb.Append('-');
            value = -value;
        }

        // .NET's "G" format on IEEE-754 double uses shortest round-trip decimal conversion (Ryu/Dragonbox).
        var raw = value.ToString("G", CultureInfo.InvariantCulture);
        var expIndex = raw.IndexOfAny(['E', 'e']);
        var mantissa = expIndex >= 0 ? raw[..expIndex] : raw;
        var exp = expIndex >= 0 ? int.Parse(raw[(expIndex + 1)..], CultureInfo.InvariantCulture) : 0;

        var dotIndex = mantissa.IndexOf('.');
        string rawDigits;
        int fracDigits;
        if (dotIndex >= 0)
        {
            rawDigits = string.Concat(mantissa.AsSpan(0, dotIndex), mantissa.AsSpan(dotIndex + 1));
            fracDigits = mantissa.Length - dotIndex - 1;
        }
        else
        {
            rawDigits = mantissa;
            fracDigits = 0;
        }

        var start = 0;
        while (start < rawDigits.Length && rawDigits[start] == '0') start++;
        var end = rawDigits.Length - 1;
        while (end >= start && rawDigits[end] == '0') end--;

        var trailingZeros = rawDigits.Length - 1 - end;
        var s = rawDigits[start..(end + 1)];
        var k = s.Length;
        var n = exp - fracDigits + trailingZeros + k;

        if (k <= n && n <= 21)
        {
            sb.Append(s);
            sb.Append('0', n - k);
        }
        else if (0 < n && n <= 21)
        {
            sb.Append(s, 0, n);
            sb.Append('.');
            sb.Append(s, n, k - n);
        }
        else if (-6 < n && n <= 0)
        {
            sb.Append("0.");
            sb.Append('0', -n);
            sb.Append(s);
        }
        else
        {
            var e = n - 1;
            if (k == 1)
            {
                sb.Append(s);
            }
            else
            {
                sb.Append(s[0]);
                sb.Append('.');
                sb.Append(s, 1, k - 1);
            }
            sb.Append('e');
            sb.Append(e >= 0 ? '+' : '-');
            sb.Append(Math.Abs(e).ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// Writes a minimal RFC 8785 §3.2.2.2 JSON string: escapes only <c>"</c>, <c>\</c>, and U+0000..U+001F
    /// (with lowercase hex for <c>\uXXXX</c>); never escapes <c>+</c>, <c>&lt;</c>, <c>&gt;</c>, <c>&amp;</c>, or <c>/</c>.
    /// </summary>
    private static void WriteString(StringBuilder sb, string value)
    {
        sb.Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                    throw new ArgumentException("RFC 8785 JCS forbids unpaired UTF-16 surrogates.", nameof(value));
                sb.Append(ch);
                sb.Append(value[++i]);
                continue;
            }
            if (char.IsLowSurrogate(ch))
                throw new ArgumentException("RFC 8785 JCS forbids unpaired UTF-16 surrogates.", nameof(value));

            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20)
                    {
                        sb.Append("\\u00");
                        sb.Append(((int)ch).ToString("x2", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                    break;
            }
        }
        sb.Append('"');
    }
}
