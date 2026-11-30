using System.Text.Json;
using System.Text.RegularExpressions;

namespace SwarmCore.Coding.Commands;

public sealed partial class ProjectCommandDiscovery
{
    private static readonly (string Name, ProjectCommandPurpose Purpose)[] NodeScripts =
    [
        ("build", ProjectCommandPurpose.Build),
        ("start", ProjectCommandPurpose.Run),
        ("dev", ProjectCommandPurpose.Run),
        ("run", ProjectCommandPurpose.Run),
        ("test", ProjectCommandPurpose.Test),
    ];

    [GeneratedRegex(@"\A(?:npm|pnpm|yarn|bun)@[0-9]+\.[0-9]+\.[0-9]+(?:-[a-zA-Z0-9.-]+)?(?:\+[a-zA-Z0-9.-]+)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PackageManagerDeclaration();

    private static void DiscoverNode(MetadataSource source, string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
            var package = document.RootElement;
            if (package.ValueKind != JsonValueKind.Object || HasDuplicateProperties(package))
            {
                source.Issue("package.json must be an object with unique project settings.");
                return;
            }
            if (!package.TryGetProperty("scripts", out var scripts) || scripts.ValueKind != JsonValueKind.Object
                || HasDuplicateProperties(scripts))
            {
                source.Issue("package.json needs a scripts object with unique names.");
                return;
            }
            var executable = "npm";
            var managerDeclared = package.TryGetProperty("packageManager", out var managerSetting);
            if (managerDeclared)
            {
                if (managerSetting.ValueKind != JsonValueKind.String || managerSetting.GetString() is not { Length: <= 128 } manager
                    || !PackageManagerDeclaration().IsMatch(manager))
                {
                    source.Issue("Declare an npm, pnpm, Yarn, or Bun version in packageManager to discover script commands.");
                    return;
                }
                executable = manager[..manager.IndexOf('@')];
            }

            var count = 0;
            foreach (var (name, purpose) in NodeScripts)
            {
                if (!scripts.TryGetProperty(name, out var script)) continue;
                count++;
                if (script.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(script.GetString()))
                {
                    source.Issue($"The {name} script must be a nonempty string.");
                    continue;
                }
                var reason = managerDeclared ? $"package.json declares the {name} script and its package manager."
                    : $"package.json declares the {name} script. Review the npm suggestion because no package manager is declared.";
                source.Add(purpose, name, $"{executable} run {name}", reason,
                    executable, ["run", name]);
            }
            if (count == 0) source.Issue("No build, start, dev, run, or test script is declared in package.json.");
        }
        catch (JsonException)
        {
            source.Issue("package.json could not be parsed.");
        }
    }

    private static bool HasDuplicateProperties(JsonElement element)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return element.EnumerateObject().Any(property => !names.Add(property.Name));
    }
}
