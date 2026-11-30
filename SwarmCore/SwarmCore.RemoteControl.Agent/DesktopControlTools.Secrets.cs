namespace SwarmCore.RemoteControl.Agent;

public sealed partial class DesktopControlTools
{
    private async Task<DesktopToolResult> SetBoundSecretAsync(string slot, DesktopSecretRequirement requirement,
        WindowSelector? window, ControlSelector control, CancellationToken ct)
    {
        if (window is null || window.IsEmpty) return Refused("Destination-bound secrets require an explicit window.");
        var enteredDelivery = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var target = Session.InspectSecretTarget(window, control, requirement);
            var value = await _secrets.ResolveBoundAsync(slot, requirement, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(value)) return Unresolved(slot);
            ct.ThrowIfCancellationRequested();
            enteredDelivery = true;
            var delivery = Session.DeliverSecret(target, value);
            // Adapter status is a protocol code, never arbitrary native exception text.
            var status = delivery.Status is "issued-not-verified" or "invalid-secret-length"
                or "native-secret-delivery-refused" or "secret-destination-unavailable-or-changed"
                or "destination-bound-secrets-unsupported" ? delivery.Status : "secret-delivery-failed";
            return new(delivery.Succeeded, delivery.Succeeded
                ? "Password input was issued to the verified native destination. Authentication is not yet verified; inspect the resulting state before continuing."
                : "Password delivery did not complete: " + status)
            {
                Dispatched = delivery.Dispatched,
                Outcome = delivery.Dispatched ? "issued, not verified" : null,
                Error = delivery.Succeeded ? null : status,
                FailureCategory = delivery.Succeeded ? null : FailureCategories.OsRefused,
            };
        }
        catch (OperationCanceledException) when (!enteredDelivery) { throw; }
        catch
        {
            // Vault/native exception strings can contain private values. Never serialize their message/stack.
            return new(false, "The destination or credential could not be verified. No input is automatically retried.")
            {
                Error = "secret-destination-or-credential-unavailable", Dispatched = enteredDelivery,
                Outcome = enteredDelivery ? "issued, not verified" : null, FailureCategory = FailureCategories.OsRefused,
            };
        }
    }
}
