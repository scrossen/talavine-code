using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace SwarmCore.Missions;

/// <summary>Explicit structured-command overrides, independent of inherited host secrets.</summary>
internal static class MissionCommandEnvironment
{
    private static readonly ConditionalWeakTable<ProcessStartInfo, Dictionary<string, string>> Values = new();
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    { "PATH", "HOME", "USERPROFILE", "TEMP", "TMP", "TMPDIR", "APPDATA", "LOCALAPPDATA", "COMSPEC", "SYSTEMROOT", "WINDIR",
        "DOTNET_ROOT", "DOTNET_HOST_PATH", "DOTNET_CLI_HOME", "NUGET_PACKAGES", "LD_PRELOAD", "LD_LIBRARY_PATH", "DYLD_INSERT_LIBRARIES", "DYLD_LIBRARY_PATH" };
    /// <summary>Refuses a reserved or malformed override name; checked before any secret reference is resolved.</summary>
    public static void ValidateName(string name)
    {
        if (Protected.Contains(name))
            throw new ArgumentException($"Environment override '{name}' is reserved by the host and the command was not started. Omit it: the command inherits the app's {name}; use an absolute fileName if a program is not found.");
        var problem = Describe(name, "");
        if (problem is not null)
            throw new ArgumentException($"Environment override '{name}' was rejected because {problem}. The command was not started.");
    }

    public static void Register(ProcessStartInfo start, IReadOnlyDictionary<string, string>? values)
    {
        if (values is null || values.Count == 0) return;
        if (values.Count > 32) throw new ArgumentException("At most 32 environment overrides are supported.");
        var safe = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in values)
        {
            ValidateName(name);
            var problem = Describe(name, value);
            if (problem is not null)
                throw new ArgumentException($"Environment override '{name}' was rejected because {problem}. The command was not started.");
            safe.Add(name, value!);
        }
        Values.Add(start, safe);
    }

    /// <summary>Names the specific reason a name/value pair is rejected, so a caller can tell an invalid name from a reserved one and correct it instead of retrying blind.</summary>
    private static string? Describe(string name, string? value)
    {
        if (name.Length < 1) return "the name is empty";
        if (name.Length > 128) return "the name is longer than 128 characters";
        if (char.IsDigit(name[0])) return "names cannot start with a digit";
        if (name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
            return "names may contain only ASCII letters, digits and underscore";
        if (Protected.Contains(name))
            return "this name is reserved and inherited from the host process; put the value in the command or arguments instead";
        if (value is null) return "the value is missing";
        if (value.Length > 8192) return "the value is longer than 8192 characters";
        if (value.Contains('\0')) return "the value contains a null character";
        return null;
    }
    public static IReadOnlyDictionary<string, string> Get(ProcessStartInfo start)
        => Values.TryGetValue(start, out var values) ? values : new Dictionary<string, string>();
    public static void Apply(ProcessStartInfo start)
    { foreach (var (name, value) in Get(start)) start.Environment[name] = value; }
}
