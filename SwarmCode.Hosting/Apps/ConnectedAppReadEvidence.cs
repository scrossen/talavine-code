using System.Text.Json;
using SwarmCore.Agent.Continual;

namespace SwarmCode.Hosting.Apps;

/// <summary>Historical display evidence only. This neither resolves a receipt nor admits another dispatch.</summary>
public static class ConnectedAppReadEvidence
{
    public static bool WasAdvertisedReadOnly(ContinualToolReceipt call, IReadOnlyList<ContinualToolReceipt> receipts)
    {
        if (call.ToolName != "apps.call_tool" || call.InputJson is null) return false;
        try
        {
            using var input = JsonDocument.Parse(call.InputJson);
            if (String(input.RootElement, "app") is not { Length: > 0 } app
                || String(input.RootElement, "tool") is not { Length: > 0 } tool) return false;

            foreach (var receipt in receipts.Where(item => item.ToolName == "apps.find_tools"
                && item.ObjectiveId == call.ObjectiveId && item.Attempt == call.Attempt
                && item.Sequence < call.Sequence && item.CompletedAtUtc <= call.StartedAtUtc
                && item.State == ContinualToolReceiptState.Completed && item.WasDispatched && !item.IsError
                && item.SideEffect == ContinualSideEffectClass.ReadOnly
                && item.InputJson is not null && item.Result is not null).OrderByDescending(item => item.Sequence))
            {
                using var discoveryInput = JsonDocument.Parse(receipt.InputJson!);
                if (String(discoveryInput.RootElement, "app") != app) continue;
                using var result = JsonDocument.Parse(receipt.Result!);
                if (result.RootElement.ValueKind != JsonValueKind.Object
                    || !result.RootElement.TryGetProperty("tools", out var tools)
                    || tools.ValueKind != JsonValueKind.Array) return false;
                var matches = tools.EnumerateArray().Where(item => String(item, "id") == tool).Take(2).ToArray();
                if (matches.Length == 0) continue;
                return matches.Length == 1 && matches[0].TryGetProperty("readOnly", out var readOnly)
                    && readOnly.ValueKind == JsonValueKind.True
                    && String(matches[0], "sideEffect") is null or "ReadOnly";
            }
        }
        catch (JsonException) { }
        return false;
    }

    private static string? String(JsonElement value, string property)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var field)
            && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
}
