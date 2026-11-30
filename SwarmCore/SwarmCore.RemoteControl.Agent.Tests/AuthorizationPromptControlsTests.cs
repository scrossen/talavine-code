namespace SwarmCore.RemoteControl.Agent.Tests;

public class AuthorizationPromptControlsTests
{
    private static ControlInfo Field => new("field", "edit", "Password", null, null, null, true, false, true,
        new(0, 0, 100, 20), 1, [ControlAction.SetValue]) { IsPassword = true, InstanceId = "secure-instance" };
    private static ControlInfo Button => new("button", "button", "Confirm", null, null, null, false, false, false,
        new(0, 30, 100, 20), 1, []) { InstanceId = "button-instance" };

    [Fact]
    public void Disabled_button_allows_password_entry_but_cannot_be_invoked()
    {
        Assert.True(AuthorizationPromptControls.CanEnterPassword(Field, Button));
        Assert.False(AuthorizationPromptControls.CanConfirm(Button));
        var enabled = Button with { IsEnabled = true, SupportedActions = [ControlAction.Invoke] };
        Assert.True(AuthorizationPromptControls.IsSame(Button, enabled));
        Assert.True(AuthorizationPromptControls.CanConfirm(enabled));
    }

    [Fact]
    public void Entry_requires_a_writable_enabled_secure_field_and_bound_button()
    {
        Assert.False(AuthorizationPromptControls.CanEnterPassword(Field with { IsPassword = false }, Button));
        Assert.False(AuthorizationPromptControls.CanEnterPassword(Field with { IsEnabled = false }, Button));
        Assert.False(AuthorizationPromptControls.CanEnterPassword(Field with { IsReadOnly = true }, Button));
        Assert.False(AuthorizationPromptControls.CanEnterPassword(Field with { InstanceId = null }, Button));
        Assert.False(AuthorizationPromptControls.CanEnterPassword(Field, Button with { InstanceId = null }));
        Assert.False(AuthorizationPromptControls.CanEnterPassword(Field, null));
        Assert.False(AuthorizationPromptControls.CanEnterPassword(Field, Button with { ControlType = "edit" }));
    }

    [Fact]
    public void Replaced_missing_or_uninvokable_confirmation_remains_refused()
    {
        Assert.False(AuthorizationPromptControls.IsSame(Button, Button with { InstanceId = "replacement" }));
        Assert.False(AuthorizationPromptControls.IsSame(Button, Button with { RuntimeKey = "other" }));
        Assert.False(AuthorizationPromptControls.IsSame(Button, null));
        Assert.False(AuthorizationPromptControls.CanConfirm(Button with { IsEnabled = true }));
        Assert.False(AuthorizationPromptControls.CanConfirm(null));
    }
}
