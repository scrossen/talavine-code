using System.Text;
using System.Text.Json;

namespace SwarmCore.LlmRouting.Services;

/// <summary>Recognizes a complete JSON object/array without a token, size or time quota.
/// Only use when the caller requested one structured JSON value, never for prose streams.</summary>
internal sealed class StructuredJsonCompletion
{
    private bool _started, _inString, _escaped, _invalid;
    private int _depth;

    public bool Append(string fragment, StringBuilder accumulated)
    {
        if (_invalid) return false;
        foreach (var ch in fragment)
        {
            if (!_started)
            {
                if (char.IsWhiteSpace(ch)) continue;
                if (ch is not ('{' or '[')) { _invalid = true; return false; }
                _started = true;
                _depth = 1;
                continue;
            }
            if (_inString)
            {
                if (_escaped) _escaped = false;
                else if (ch == '\\') _escaped = true;
                else if (ch == '"') _inString = false;
                continue;
            }
            if (_depth == 0)
            {
                if (!char.IsWhiteSpace(ch)) { _invalid = true; return false; }
                continue;
            }
            if (ch == '"') _inString = true;
            else if (ch is '{' or '[') _depth++;
            else if (ch is '}' or ']') _depth--;
        }
        if (!_started || _depth != 0 || _inString) return false;
        try
        {
            using var document = JsonDocument.Parse(accumulated.ToString());
            return document.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
        }
        catch (JsonException)
        {
            _invalid = true;
            return false;
        }
    }
}
