namespace SwarmCode.App.Components.Pages;

// The production Session markup references this title-only Settings helper. These
// lifecycle tests do not compile the unrelated native settings page or assert its copy.
internal static class Settings
{
    internal static string ModeNote(SwarmCore.Coding.Permissions.CodingPermissionMode mode) => "";
}
