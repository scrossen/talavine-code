namespace SwarmCore.Coding.Tools;

internal static class GitIgnoreRules
{
    internal static readonly string[] ConfigQuery = ["config", "--includes", "--show-scope", "--path", "-z", "--get-all", "core.excludesFile"];

    // The hardened invocation blanks core.excludesFile. Restore only the ignore file, which is read as patterns.
    internal static string Override(string configuration)
    {
        var fields = configuration.Split('\0');
        for (var index = fields.Length - 3; index >= 0; index -= 2)
            if (fields[index] != "command") return "core.excludesFile=" + fields[index + 1];
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(configHome))
        {
            var home = Environment.GetEnvironmentVariable("HOME");
            if (string.IsNullOrWhiteSpace(home)) home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home)) return "core.excludesFile=";
            configHome = Path.Combine(home, ".config");
        }
        return "core.excludesFile=" + Path.Combine(configHome, "git", "ignore");
    }
}
