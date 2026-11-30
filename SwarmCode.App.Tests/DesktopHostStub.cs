namespace SwarmCode.App;

// Portable AppState tests do not construct either native desktop host.
internal static class DesktopHost
{
    public static string ApplicationTitle { get; } = "Talavine Code";
    public static bool CommunityInvitationsEnabled { get; } = true;
    public static void LogToFile(string message) { }
}
