using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SwarmCore.Coding.RepositorySearch;

internal static class RepositoryCSharpCompilation
{
    private static readonly HashSet<string> SupportedProperties = new(StringComparer.Ordinal)
    {
        "TargetFramework", "LangVersion", "ImplicitUsings", "Nullable", "OutputType", "AssemblyName",
        "RootNamespace", "TreatWarningsAsErrors", "AllowUnsafeBlocks"
    };
    internal sealed record Settings(LanguageVersion Language, bool ImplicitUsings, NullableContextOptions Nullable,
        OutputKind Output, bool AllowUnsafe, RepositoryCSharpReferencePack References);
    private const string DefaultUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        """;

    public static Settings ReadSettings(string projectXml, RepositoryIndexSource source)
    {
        using var text = new StringReader(projectXml);
        using var reader = XmlReader.Create(text, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 128 * 1024
        });
        XElement? project;
        try { project = XDocument.Load(reader).Root; }
        catch (XmlException) { throw new InvalidOperationException("The C# project file is invalid or uses unsupported XML."); }
        if (project is null || project.Name != "Project" || (string?)project.Attribute("Sdk") != "Microsoft.NET.Sdk"
            || project.Attributes().Count() != 1) throw Unsupported();
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in project.Elements())
        {
            if (group.Name != "PropertyGroup" || group.HasAttributes) throw Unsupported();
            foreach (var property in group.Elements())
            {
                if (!SupportedProperties.Contains(property.Name.ToString()) || property.HasAttributes || property.HasElements
                    || property.Value.Contains('$') || !properties.TryAdd(property.Name.LocalName, property.Value.Trim())) throw Unsupported();
            }
        }
        if (!properties.TryGetValue("TargetFramework", out var framework) || !framework.StartsWith("net", StringComparison.Ordinal)
            || !Version.TryParse(framework[3..], out var target) || target is { Major: < 5 or > 11 } or { Minor: not 0 } or { Build: >= 0 }
            || framework != $"net{target.Major}.0") throw Unsupported();
        var requested = properties.GetValueOrDefault("LangVersion") ?? $"{target.Major + 4}.0";
        if (!Version.TryParse(requested.Contains('.') ? requested : requested + ".0", out _)
            || !LanguageVersionFacts.TryParse(requested, out var language) || language == LanguageVersion.Default)
            throw new InvalidOperationException($"The local compiler cannot use C# {requested} for {framework}. Select a project with a supported fixed C# version.");
        var implicitUsings = properties.GetValueOrDefault("ImplicitUsings") switch
        {
            "enable" or "true" => true,
            null or "disable" or "false" => false,
            _ => throw Unsupported()
        };
        var nullable = properties.GetValueOrDefault("Nullable") switch
        {
            "enable" => NullableContextOptions.Enable,
            "annotations" => NullableContextOptions.Annotations,
            "warnings" => NullableContextOptions.Warnings,
            null or "disable" => NullableContextOptions.Disable,
            _ => throw Unsupported()
        };
        var kind = properties.GetValueOrDefault("OutputType") switch
        {
            "Exe" => OutputKind.ConsoleApplication,
            "WinExe" => OutputKind.WindowsApplication,
            null or "Library" => OutputKind.DynamicallyLinkedLibrary,
            _ => throw Unsupported()
        };
        return new(language, implicitUsings, nullable, kind, properties.GetValueOrDefault("AllowUnsafeBlocks") == "true",
            RepositoryCSharpReferencePack.Open(framework, target, source));
    }

    public static CSharpCompilation Create(RepositoryCSharpFrame frame, CancellationToken ct)
    {
        var settings = frame.Settings;
        var parsing = new CSharpParseOptions(settings.Language);
        var trees = new List<SyntaxTree>(frame.Sources.Count + 1);
        foreach (var source in frame.Sources)
        {
            ct.ThrowIfCancellationRequested();
            var tree = CSharpSyntaxTree.ParseText(source.Text!, parsing, source.File!.RelativePath, cancellationToken: ct);
            if (tree.GetRoot(ct).DescendantTrivia(descendIntoTrivia: true).Any(trivia => trivia.IsKind(SyntaxKind.IfDirectiveTrivia)))
                throw new InvalidOperationException("This project uses conditional C# source. Local symbol search needs a project with one saved configuration.");
            trees.Add(tree);
        }
        if (settings.ImplicitUsings) trees.Add(CSharpSyntaxTree.ParseText(DefaultUsings, parsing, cancellationToken: ct));
        return CSharpCompilation.Create("Talavine.RepositorySource", trees, settings.References.ReadMetadata(),
            new CSharpCompilationOptions(settings.Output, allowUnsafe: settings.AllowUnsafe, nullableContextOptions: settings.Nullable));
    }

    private static InvalidOperationException Unsupported()
        => new("C# symbol search supports standalone .NET SDK projects with default source files and framework references.");
}
