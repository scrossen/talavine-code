using System.Text.Json;

namespace SwarmCore.Agent.AppControl;

/// <summary>Validates an app-control catalog's explicit effect contract, never caller claims or MCP hints alone.</summary>
public static class AppControlReadContracts
{

    public static bool DeclaresReadOnly(string discovery, string tool)
    {
        try
        {
            using var json = JsonDocument.Parse(discovery);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array) return false;
            var matches = tools.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.Object
                && t.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == tool).ToArray();
            return matches.Length == 1 && matches[0].TryGetProperty("readOnly", out var read) && read.ValueKind == JsonValueKind.True
                && matches[0].TryGetProperty("sideEffect", out var effect) && effect.ValueKind == JsonValueKind.String
                && effect.GetString() == "ReadOnly";
        }
        catch (JsonException) { return false; }
    }

}
