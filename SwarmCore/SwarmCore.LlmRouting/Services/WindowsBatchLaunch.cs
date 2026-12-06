using System.Diagnostics;

namespace SwarmCore.LlmRouting.Services;

/// <summary>
/// Starts a Windows batch file (an npm <c>.cmd</c>/<c>.bat</c> shim) through cmd.exe without letting its path or
/// arguments become command syntax. Batch files cannot be started directly with UseShellExecute=false, and cmd.exe
/// neither understands .NET's <c>\"</c> escaping nor keeps quotes predictably under its <c>/c</c> rules (a quoted
/// shim path under a profile with a space plus any other quoted argument runs the wrong program). Values travel in
/// uniquely named environment variables, so cmd.exe receives a fixed command shape; the fixed command clears those
/// variables before the batch file runs, so the values are not inherited by the CLI either. Every launcher of a
/// batch-file CLI uses this one bridge.
/// </summary>
public static class WindowsBatchLaunch
{
    /// <summary>True on Windows for a <c>.cmd</c> or <c>.bat</c> file, which only cmd.exe can run.</summary>
    public static bool IsBatchFile(string fileName)
        => OperatingSystem.IsWindows()
           && (fileName.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Points <paramref name="startInfo"/> at cmd.exe running <paramref name="batchFile"/> with <paramref name="arguments"/>.
    /// Throws <see cref="ArgumentException"/> for a value holding a double quote, a percent sign or a line break: a
    /// batch file re-reads its arguments as command text, so such a value cannot be passed through it safely.
    /// </summary>
    public static void Configure(ProcessStartInfo startInfo, string batchFile, IReadOnlyList<string> arguments)
        => ConfigureCore(startInfo, batchFile, arguments, interactiveConsole: false);

    /// <summary>
    /// Configures <paramref name="startInfo"/> to run <paramref name="executablePath"/> with
    /// <paramref name="arguments"/> inside a visible Windows interactive console (<c>cmd.exe /k</c>)
    /// using the same inert environment-variable bridge so both native executables and <c>.cmd</c>
    /// shims receive their exact environment and keep any sign-in prompts or URLs visible.
    /// </summary>
    internal static void ConfigureInteractiveConsole(
        ProcessStartInfo startInfo,
        string executablePath,
        IReadOnlyList<string> arguments)
        => ConfigureCore(startInfo, executablePath, arguments, interactiveConsole: true);

    private static void ConfigureCore(
        ProcessStartInfo startInfo,
        string targetPath,
        IReadOnlyList<string> arguments,
        bool interactiveConsole)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(arguments);
        ValidateBatchValue(targetPath, nameof(targetPath));
        foreach (var argument in arguments)
        {
            ValidateBatchValue(argument, nameof(arguments));
        }

        // The old descriptive prefix made a 91-argument invocation exceed cmd's
        // 8,191-character limit before expansion. These names are launch-private
        // plumbing, not capabilities: 64 random bits plus an explicit collision
        // check preserve inherited variables while leaving room for real CLI flags.
        string prefix;
        List<string> variables;
        do
        {
            prefix = "SCB" + Guid.NewGuid().ToString("N")[..16];
            variables = [prefix + "_E", .. Enumerable.Range(0, arguments.Count).Select(index => prefix + "_A" + index.ToString("x"))];
        } while (variables.Any(startInfo.Environment.ContainsKey));
        var executableVariable = variables[0];

        // cmd expands all %VAR% references in this compound line before it
        // executes the leading `set` commands. That lets us clear the bridge
        // variables before the batch/provider child is created while retaining
        // their already-expanded values in the final invocation. Do not use
        // `call`: call reparses and expands the command a second time, turning
        // otherwise inert percent sequences into command syntax.
        var command = new System.Text.StringBuilder();
        foreach (var variable in variables)
        {
            command.Append($"set \"{variable}=\" & ");
        }

        command.Append($"\"%{executableVariable}%\"");
        for (var index = 0; index < arguments.Count; index++)
        {
            command.Append($" \"%{variables[index + 1]}%\"");
        }

        // Both the fixed command and its expanded form must fit. Refuse before
        // mutating the launch rather than truncating flags or running partial input.
        const int commandLimit = 8191;
        const int envelopeCharacters = 22;
        var clearCharacters = variables.Sum(variable => $"set \"{variable}=\" & ".Length);
        var expandedCharacters = (long)clearCharacters + targetPath.Length + 2
            + arguments.Sum(argument => (long)argument.Length + 3);
        if (command.Length + envelopeCharacters > commandLimit || expandedCharacters + envelopeCharacters > commandLimit)
            throw new ArgumentException("This batch-backed CLI invocation exceeds the Windows command limit. Select the CLI's native executable or reduce its arguments without removing required controls.", nameof(arguments));

        startInfo.FileName = Environment.GetEnvironmentVariable("ComSpec")
                             ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = !interactiveConsole;
        startInfo.ArgumentList.Clear();
        startInfo.Environment[executableVariable] = targetPath;
        for (var index = 0; index < arguments.Count; index++) startInfo.Environment[variables[index + 1]] = arguments[index];

        // cmd.exe parses the text after /c (or /k for interactive consoles) from
        // its raw command line rather than with the normal CommandLineToArgvW rules.
        // Supplying this final command through ArgumentList causes .NET's normal
        // quote escaping to surface literal backslashes to cmd. The raw string is
        // safe here: it contains only the internally generated hexadecimal variable
        // prefix; all external values remain in the environment bridge above.
        var shellSwitch = interactiveConsole ? "/k" : "/c";
        startInfo.Arguments = $"/d /v:off /s {shellSwitch} \"{command}\"";
    }

    private static void ValidateBatchValue(string value, string parameterName)
    {
        if (value.IndexOfAny(['\0', '\r', '\n', '"', '%']) >= 0)
        {
            throw new ArgumentException(
                "Windows batch-backed CLI paths and arguments cannot contain quotes, percent signs, or line breaks.",
                parameterName);
        }
    }

    /// <summary>Check the complete fixed bridge and its values at final launch; never parse arbitrary shell syntax.</summary>
    internal static bool MatchesConfiguredLaunch(ProcessStartInfo info, string batchFile, IReadOnlyList<string> arguments)
    {
        var shell = Environment.GetEnvironmentVariable("ComSpec") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        if (!string.Equals(info.FileName, shell, StringComparison.OrdinalIgnoreCase) || info.ArgumentList.Count != 0) return false;
        var match = System.Text.RegularExpressions.Regex.Match(info.Arguments, "^/d /v:off /s /c \\\"set \\\"(SCB[0-9a-f]{16})_E=\\\" & ", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (!match.Success) return false;
        var prefix = match.Groups[1].Value;
        string[] variables = [prefix + "_E", .. Enumerable.Range(0, arguments.Count).Select(i => prefix + "_A" + i.ToString("x"))];
        string[] values = [batchFile, .. arguments];
        for (var i = 0; i < variables.Length; i++)
            if (!info.Environment.TryGetValue(variables[i], out var value) || value != values[i]) return false;
        var command = string.Concat(variables.Select(v => $"set \"{v}=\" & "))
            + $"\"%{variables[0]}%\"" + string.Concat(variables.Skip(1).Select(v => $" \"%{v}%\""));
        return info.Arguments == $"/d /v:off /s /c \"{command}\"";
    }
}
