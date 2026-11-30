using System.Text.RegularExpressions;
using SwarmCore.Coding.Routing;

namespace SwarmCore.Coding.Commands;

public sealed partial class ProjectCommandDiscovery
{
    // Pass the declared name and callable as arguments. The interpreter never receives repository text as code.
    private const string PythonEntryPoint = "import importlib, functools, sys; name, module, member = sys.argv[1:4]; sys.argv = [name, *sys.argv[4:]]; sys.exit(functools.reduce(getattr, member.split('.'), importlib.import_module(module))())";

    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PythonScriptName();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PythonQualifiedName();

    private static void DiscoverPython(MetadataSource source, string text)
    {
        var tables = LiteralProjectToml.Read(text);
        if (tables is null)
        {
            source.Issue("pyproject.toml is malformed or uses TOML syntax outside the supported literal metadata.");
            return;
        }

        if (tables.TryGetValue("build-system", out var build))
        {
            if (build.GetValueOrDefault("build-backend") is string backend && IsPythonTarget(backend, requireCallable: false)
                && build.GetValueOrDefault("requires") is List<object> requirements && requirements.All(item => item is string))
                source.Add(ProjectCommandPurpose.Build, "python-build", "Build Python project",
                    "pyproject.toml declares a build backend. The build tool and its requirements must already be installed.",
                    "python", ["-m", "build", "--no-isolation"]);
            else
                source.Issue("Python build discovery needs literal build-backend and requires settings.");
        }

        var unsupportedScripts = tables.TryGetValue("project", out var project)
            && (project.ContainsKey("scripts") || project.GetValueOrDefault("dynamic") is List<object> dynamicFields
                && dynamicFields.OfType<string>().Contains("scripts", StringComparer.Ordinal));
        if (unsupportedScripts) source.Issue("Inline or dynamic Python scripts need an explicit run command.");
        else if (tables.TryGetValue("project.scripts", out var scripts))
        {
            if (scripts.Count > 32) source.Issue("More than 32 Python scripts are declared. Define the desired run command explicitly.");
            else
            {
                foreach (var (name, value) in scripts.OrderBy(item => item.Key, StringComparer.Ordinal))
                {
                    if (!PythonScriptName().IsMatch(name) || value is not string target || !IsPythonTarget(target, requireCallable: true))
                    {
                        source.Issue("A Python script needs a literal name and a module:callable target.");
                        continue;
                    }
                    var parts = target.Split(':', 2);
                    source.Add(ProjectCommandPurpose.Run, name, $"Run {name}",
                        "pyproject.toml declares this script. Its package must be importable in the selected Python environment.",
                        "python", ["-c", PythonEntryPoint, name, parts[0], parts[1]]);
                }
            }
        }
        if (tables.ContainsKey("tool.pytest.ini_options"))
            source.Add(ProjectCommandPurpose.Test, "pytest", "Run pytest", "pyproject.toml declares pytest configuration.",
                "python", ["-m", "pytest", "--junitxml=" + CodingAcceptanceCommand.ReportPathPlaceholder],
                ProjectCommandExpectedEvidence.JUnit);

        if (!unsupportedScripts && !tables.ContainsKey("build-system") && !tables.ContainsKey("project.scripts")
            && !tables.ContainsKey("tool.pytest.ini_options"))
            source.Issue("No literal Python build, script, or pytest settings were found.");
    }

    private static bool IsPythonTarget(string target, bool requireCallable)
    {
        if (target.Length > 256) return false;
        var parts = target.Split(':', 2);
        return (parts.Length == 2 || !requireCallable) && parts.All(part => PythonQualifiedName().IsMatch(part));
    }
}
