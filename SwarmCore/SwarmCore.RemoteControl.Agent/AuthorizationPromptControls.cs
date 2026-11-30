namespace SwarmCore.RemoteControl.Agent;

/// <summary>Readiness differs by phase: a disabled confirmation button must not prevent password entry.</summary>
public static class AuthorizationPromptControls
{
    public static bool CanEnterPassword(ControlInfo? field, ControlInfo? button) =>
        field is { IsPassword: true, IsEnabled: true, IsReadOnly: false, InstanceId: not null }
        && button is { ControlType: "button", InstanceId: not null };

    public static bool CanConfirm(ControlInfo? button) =>
        button is { ControlType: "button", IsEnabled: true, InstanceId: not null }
        && button.SupportedActions.Contains(ControlAction.Invoke);

    public static bool IsSame(ControlInfo expected, ControlInfo? current) =>
        current is not null && !string.IsNullOrEmpty(expected.InstanceId)
        && current.RuntimeKey == expected.RuntimeKey && current.InstanceId == expected.InstanceId;
}
