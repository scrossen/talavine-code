namespace SwarmCore.RemoteControl;

public sealed partial class RemoteControlSession
{
    public DesktopSecretTarget InspectSecretTarget(WindowSelector window, ControlSelector control, DesktopSecretRequirement requirement)
    {
        lock (gate)
        {
            using var scope = BeginNativeReadScope(SettleTimeout);
            var resolved = ResolveControl(control, window, acting: true, freshList: true, exactName: true);
            var field = Refresh(resolved.Window.Handle, resolved.Control);
            if (!field.IsPassword || !field.IsEnabled || field.IsReadOnly || string.IsNullOrEmpty(field.InstanceId))
                throw new DesktopAutomationException("Select an enabled native password field with a current identity.", FailureCategories.Unsupported);
            return automation.InspectSecretTarget(resolved.Window.Handle, field.RuntimeKey, field.InstanceId, requirement);
        }
    }

    public DesktopSecretDelivery DeliverSecret(DesktopSecretTarget target, string value)
    {
        lock (gate)
        {
            EnsureUserIdle();
            return automation.DeliverSecret(target, value);
        }
    }
}
