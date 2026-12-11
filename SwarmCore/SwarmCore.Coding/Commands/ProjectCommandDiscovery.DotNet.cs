using System.Xml;
using System.Xml.Linq;
using SwarmCore.Coding.Routing;

namespace SwarmCore.Coding.Commands;

public sealed partial class ProjectCommandDiscovery
{
    private static void DiscoverDotNet(MetadataSource source, string text, string fileName)
    {
        XElement? project;
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MetadataLimit,
            });
            project = XDocument.Load(reader).Root;
        }
        catch (XmlException)
        {
            source.Issue("This C# project file could not be parsed.");
            return;
        }

        var ns = project?.Name.Namespace ?? XNamespace.None;
        if (project is null || project.Name != ns + "Project"
            || (ns != XNamespace.None && ns.NamespaceName != "http://schemas.microsoft.com/developer/msbuild/2003")
            || project.Attribute("Sdk")?.Value.Trim() is not ("Microsoft.NET.Sdk" or "Microsoft.NET.Sdk.Web" or "Microsoft.NET.Sdk.Worker"
                or "Microsoft.NET.Sdk.Razor" or "Microsoft.NET.Sdk.BlazorWebAssembly")
            || project.Attribute("Condition") is not null || project.Elements(ns + "Sdk").Any())
        {
            source.Issue("Command discovery needs a supported literal .NET SDK declaration.");
            return;
        }
        if (fileName.Contains(CodingAcceptanceCommand.ReportPathPlaceholder, StringComparison.Ordinal))
        {
            source.Issue("The project file name uses reserved command text.");
            return;
        }

        var projectPath = "./" + fileName;
        var projectName = Path.GetFileNameWithoutExtension(fileName);
        source.Add(ProjectCommandPurpose.Build, "dotnet-build", $"Build {projectName}", "This C# project declares a .NET SDK.",
            "dotnet", ["build", projectPath]);

        if (project.Descendants(ns + "Import").Any())
        {
            source.Issue("Project imports can change the run and test settings. Define those commands explicitly.");
            return;
        }

        var (output, outputAmbiguous) = LiteralProperty(project, "OutputType");
        if (outputAmbiguous || (output is not null && !IsKnownOutputType(output)))
            source.Issue("The C# output type is conditional, repeated, or unsupported. Define the run command explicitly.");
        else if (string.Equals(output, "Exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(output, "WinExe", StringComparison.OrdinalIgnoreCase))
            source.Add(ProjectCommandPurpose.Run, "dotnet-run", $"Run {projectName}", "This C# project declares an executable output type.",
                "dotnet", ["run", "--project", projectPath]);

        var (isTestValue, testAmbiguous) = LiteralProperty(project, "IsTestProject");
        var isTest = isTestValue is not null && bool.TryParse(isTestValue, out var parsed) ? parsed : (bool?)null;
        var references = project.Descendants(ns + "PackageReference").ToArray();
        var packages = references
            .Where(reference => string.Equals(reference.Attribute("Include")?.Value.Trim(), "Microsoft.NET.Test.Sdk",
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var hasTestSdk = packages.Length == 1 && IsDirectDeclaration(packages[0], project, ns + "ItemGroup");
        if (testAmbiguous || (isTestValue is not null && isTest is null) || (packages.Length > 0 && !hasTestSdk)
            || (isTest == false && hasTestSdk))
            source.Issue("The C# test settings are conditional, repeated, or conflicting. Define the test command explicitly.");
        else if (isTest == true || hasTestSdk)
            source.Add(ProjectCommandPurpose.Test, "dotnet-test", $"Test {projectName}",
                isTest == true ? "This C# project declares IsTestProject." : "This C# project references Microsoft.NET.Test.Sdk.",
                "dotnet", ["test", projectPath, "--logger", "trx;LogFileName=" + CodingAcceptanceCommand.ReportPathPlaceholder],
                ProjectCommandExpectedEvidence.Trx);
        else if (isTest is null && references.Any(reference => reference.Attribute("Include")?.Value.Contains("$(", StringComparison.Ordinal) == true))
            source.Issue("A C# package reference uses an expression. Define the test command explicitly if this is a test project.");
    }

    private static void DiscoverDotNetSolution(MetadataSource source, string text, string fileName)
    {
        if (fileName.Contains(CodingAcceptanceCommand.ReportPathPlaceholder, StringComparison.Ordinal))
        {
            source.Issue("The solution file name uses reserved command text.");
            return;
        }

        var isSlnx = Path.GetExtension(fileName).Equals(".slnx", StringComparison.OrdinalIgnoreCase);
        if (isSlnx)
        {
            XElement? root;
            try
            {
                using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = MetadataLimit,
                });
                root = XDocument.Load(reader).Root;
            }
            catch (XmlException)
            {
                source.Issue("This .NET solution file could not be parsed.");
                return;
            }

            if (root is null || !string.Equals(root.Name.LocalName, "Solution", StringComparison.Ordinal))
            {
                source.Issue("Command discovery needs a valid .slnx <Solution> root element.");
                return;
            }
        }
        else if (!text.Contains("Microsoft Visual Studio Solution File", StringComparison.Ordinal))
        {
            source.Issue("This .sln file does not have a recognized Visual Studio solution header.");
            return;
        }

        var solutionPath = "./" + fileName;
        var solutionName = Path.GetFileNameWithoutExtension(fileName);
        source.Add(ProjectCommandPurpose.Build, "dotnet-sln-build", $"Build {solutionName}",
            "This folder contains a .NET solution file.",
            "dotnet", ["build", solutionPath]);
        source.Add(ProjectCommandPurpose.Test, "dotnet-sln-test", $"Test {solutionName}",
            "This folder contains a .NET solution file.",
            "dotnet", ["test", solutionPath, "--logger", "trx;LogFileName=" + CodingAcceptanceCommand.ReportPathPlaceholder],
            ProjectCommandExpectedEvidence.Trx);
    }

    private static bool IsKnownOutputType(string output) => output.Equals("Exe", StringComparison.OrdinalIgnoreCase)
        || output.Equals("WinExe", StringComparison.OrdinalIgnoreCase) || output.Equals("Library", StringComparison.OrdinalIgnoreCase);

    private static (string? Value, bool Ambiguous) LiteralProperty(XElement project, string property)
    {
        var ns = project.Name.Namespace;
        var properties = project.Descendants(ns + property).ToArray();
        if (properties.Length == 0) return (null, false);
        if (properties.Length != 1 || !IsDirectDeclaration(properties[0], project, ns + "PropertyGroup") || properties[0].HasElements)
            return (null, true);
        return (properties[0].Value.Trim(), false);
    }

    private static bool IsDirectDeclaration(XElement element, XElement project, XName group) =>
        element.Parent is { } parent && parent.Name == group && parent.Parent == project
        && element.Attribute("Condition") is null && parent.Attribute("Condition") is null;
}
