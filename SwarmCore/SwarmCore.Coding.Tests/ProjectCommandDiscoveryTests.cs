using System.Text.Json;
using SwarmCore.Coding.Commands;
using SwarmCore.Coding.Routing;
using SwarmCore.Missions;
using SwarmCore.Testing;
using Talavine.TestSupport;

namespace SwarmCore.Coding.Tests;

public sealed class ProjectCommandDiscoveryTests
{
    [Fact]
    public async Task Discovers_only_selected_folder_and_fingerprints_metadata_edits()
    {
        using var owned = TestTempDirectory.Create("command-metadata-scope");
        var root = PhysicalRoot(owned);
        Directory.CreateDirectory(Path.Combine(root, "apps", "calculator"));
        await File.WriteAllTextAsync(Path.Combine(root, "Root.csproj"), """<Project Sdk="Microsoft.NET.Sdk" />""");
        var metadata = Path.Combine(root, "apps", "calculator", "package.json");
        await File.WriteAllTextAsync(metadata, """{"packageManager":"pnpm@9.0.0","scripts":{"build":"original","test":"checks"}}""");

        var discovery = new ProjectCommandDiscovery();
        var result = await discovery.DiscoverAsync(root, "apps\\calculator");
        Assert.Equal("apps/calculator", result.RelativeDirectory);
        Assert.Empty(result.Issues);
        Assert.Equal(2, result.Candidates.Count);
        var build = Assert.Single(result.Candidates, candidate => candidate.Purpose == ProjectCommandPurpose.Build);
        Assert.Equal("pnpm", build.Executable);
        Assert.Equal(new[] { "run", "build" }, build.Arguments);
        Assert.Equal("apps/calculator/package.json", build.SourcePath);
        Assert.Equal("apps/calculator", build.RelativeDirectory);
        Assert.Equal(result.MetadataFingerprint, build.MetadataFingerprint);
        Assert.Equal(ProjectCommandExpectedEvidence.ProcessExit, result.Candidates[1].ExpectedEvidence);

        var same = await discovery.DiscoverAsync(root, "apps/calculator");
        Assert.Equal(result.MetadataFingerprint, same.MetadataFingerprint);
        await File.WriteAllTextAsync(metadata, """{"packageManager":"pnpm@9.0.0","scripts":{"build":"updated","test":"checks"}}""");
        var updated = await discovery.DiscoverAsync(root, "apps/calculator");
        Assert.Equal(build.Id, updated.Candidates[0].Id);
        Assert.NotEqual(build.MetadataFingerprint, updated.MetadataFingerprint);
        Assert.Empty((await discovery.DiscoverAsync(root, "apps/../../")).Candidates);
    }

    [Fact]
    public async Task Emits_structured_dotnet_commands_without_running_project_targets()
    {
        using var owned = TestTempDirectory.Create("command-metadata-sdk");
        var root = PhysicalRoot(owned);
        await File.WriteAllTextAsync(Path.Combine(root, "Sample Test.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
              <ItemGroup><PackageReference Include="Microsoft.NET.Test.Sdk" Version="1.0.0" /></ItemGroup>
              <Target Name="CreateMarker" BeforeTargets="Build">
                <WriteLinesToFile File="dotnet-executed" Lines="marker" />
              </Target>
            </Project>
            """);

        var result = await new ProjectCommandDiscovery().DiscoverAsync(root);

        Assert.Empty(result.Issues);
        Assert.Equal(3, result.Candidates.Count);
        var run = Assert.Single(result.Candidates, candidate => candidate.Purpose == ProjectCommandPurpose.Run);
        Assert.Equal(new[] { "run", "--project", "./Sample Test.csproj" }, run.Arguments);
        var test = Assert.Single(result.Candidates, candidate => candidate.Purpose == ProjectCommandPurpose.Test);
        Assert.Equal(ProjectCommandExpectedEvidence.Trx, test.ExpectedEvidence);
        Assert.Equal(new[] { "test", "./Sample Test.csproj", "--logger", "trx;LogFileName=" + CodingAcceptanceCommand.ReportPathPlaceholder },
            test.Arguments);
        Assert.False(File.Exists(Path.Combine(root, "dotnet-executed")));
    }

    [Fact]
    public async Task Reports_conditional_xml_and_multiple_build_commands()
    {
        using var owned = TestTempDirectory.Create("command-metadata-ambiguous");
        var root = PhysicalRoot(owned);
        await File.WriteAllTextAsync(Path.Combine(root, "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup Condition="'$(Configuration)' == 'Debug'">
                <OutputType>Exe</OutputType>
                <IsTestProject>true</IsTestProject>
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Library.csproj"), """<Project Sdk="Microsoft.NET.Sdk" />""");

        var result = await new ProjectCommandDiscovery().DiscoverAsync(root);

        Assert.Equal(2, result.Candidates.Count);
        Assert.All(result.Candidates, candidate => Assert.Equal(ProjectCommandPurpose.Build, candidate.Purpose));
        Assert.Equal(2, result.Candidates.Select(candidate => candidate.Id).Distinct().Count());
        Assert.Contains(result.Issues, issue => issue.SourcePath == "App.csproj" && issue.Message.Contains("output type", StringComparison.Ordinal));
        Assert.Contains(result.Issues, issue => issue.SourcePath == "App.csproj" && issue.Message.Contains("test settings", StringComparison.Ordinal));
        Assert.Contains(result.Issues, issue => issue.Message.Contains("More than one build command", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Suggests_npm_for_undeclared_manager_without_running_or_copying_script()
    {
        using var owned = TestTempDirectory.Create("command-metadata-node-script");
        var root = PhysicalRoot(owned);
        await File.WriteAllTextAsync(Path.Combine(root, "package.json"), """
            {"scripts":{"prebuild":"node -e \"require('fs').writeFileSync('node-executed','marker')\"","build":"echo $DISCOVERY_REFERENCE"}}
            """);

        var result = await new ProjectCommandDiscovery().DiscoverAsync(root);

        var candidate = Assert.Single(result.Candidates);
        Assert.Equal("npm", candidate.Executable);
        Assert.Contains("no package manager is declared", candidate.Reason);
        Assert.DoesNotContain("DISCOVERY_REFERENCE", JsonSerializer.Serialize(result));
        Assert.False(File.Exists(Path.Combine(root, "node-executed")));
    }

    [Fact]
    public async Task Discovers_literal_python_build_script_and_pytest_without_importing_the_package()
    {
        using var owned = TestTempDirectory.Create("command-metadata-python-script");
        var root = PhysicalRoot(owned);
        await File.WriteAllTextAsync(Path.Combine(root, "pyproject.toml"), """
            [build-system]
            requires = [
              "setuptools>=68", # package requirements are not installed during discovery
            ]
            build-backend = 'setuptools.build_meta'
            [project]
            description = "Value with # and a \"quote\""
            [project.scripts]
            "start-app" = "app:main"
            [tool.pytest.ini_options]
            addopts = "-q"
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "app.py"), """
            from pathlib import Path
            Path("python-executed").write_text("marker")
            def main():
                pass
            """);

        var result = await new ProjectCommandDiscovery().DiscoverAsync(root);

        Assert.Empty(result.Issues);
        Assert.Equal(3, result.Candidates.Count);
        var build = Assert.Single(result.Candidates, candidate => candidate.Purpose == ProjectCommandPurpose.Build);
        Assert.Equal(new[] { "-m", "build", "--no-isolation" }, build.Arguments);
        var run = Assert.Single(result.Candidates, candidate => candidate.Purpose == ProjectCommandPurpose.Run);
        Assert.Equal("python", run.Executable);
        Assert.Equal(new[] { "start-app", "app", "main" }, run.Arguments.Skip(2));
        var test = Assert.Single(result.Candidates, candidate => candidate.Purpose == ProjectCommandPurpose.Test);
        Assert.Equal(ProjectCommandExpectedEvidence.JUnit, test.ExpectedEvidence);
        Assert.Equal(new[] { "-m", "pytest", "--junitxml=" + CodingAcceptanceCommand.ReportPathPlaceholder }, test.Arguments);
        Assert.False(File.Exists(Path.Combine(root, "python-executed")));
    }

    [Theory]
    [InlineData("package.json", "{bad json", "parsed")]
    [InlineData("package.json", """{"scripts":{"build":"first","build":"second"}}""", "unique")]
    [InlineData("package.json", """{"packageManager":"unknown@1.0.0","scripts":{"test":"checks"}}""", "packageManager")]
    [InlineData("Bad.csproj", "<!DOCTYPE Project><Project Sdk=\"Microsoft.NET.Sdk\"/>", "parsed")]
    [InlineData("pyproject.toml", "[project.scripts]\nrun = \"one:main\"\nrun = \"two:main\"", "malformed")]
    [InlineData("pyproject.toml", "[project]\ndynamic = [\"scripts\"]\n[project.scripts]\nrun = \"one:main\"", "dynamic")]
    [InlineData("pyproject.toml", "[\"\".project.scripts]\nrun = \"one:main\"", "literal metadata")]
    public async Task Invalid_or_ambiguous_metadata_has_a_reason_without_a_candidate(string file, string content, string reason)
    {
        using var owned = TestTempDirectory.Create("command-metadata-invalid");
        var root = PhysicalRoot(owned);
        await File.WriteAllTextAsync(Path.Combine(root, file), content);

        var result = await new ProjectCommandDiscovery().DiscoverAsync(root);

        Assert.Empty(result.Candidates);
        Assert.Contains(result.Issues, issue => issue.SourcePath == file && issue.Message.Contains(reason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Discovers_dotnet_sln_and_slnx_build_and_test_commands()
    {
        using var owned = TestTempDirectory.Create("command-metadata-sln");
        var root = PhysicalRoot(owned);
        await File.WriteAllTextAsync(Path.Combine(root, "App.sln"), """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "App", "App\App.csproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Desktop.slnx"), """
            <Solution>
              <Project Path="Desktop/Desktop.csproj" />
            </Solution>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Broken.slnx"), """<NotASolution />""");

        var result = await new ProjectCommandDiscovery().DiscoverAsync(root);

        var buildSln = Assert.Single(result.Candidates, c => c.Purpose == ProjectCommandPurpose.Build && c.SourcePath == "App.sln");
        Assert.Equal("dotnet", buildSln.Executable);
        Assert.Equal(new[] { "build", "./App.sln" }, buildSln.Arguments);

        var testSlnx = Assert.Single(result.Candidates, c => c.Purpose == ProjectCommandPurpose.Test && c.SourcePath == "Desktop.slnx");
        Assert.Equal(ProjectCommandExpectedEvidence.Trx, testSlnx.ExpectedEvidence);
        Assert.Equal(new[] { "test", "./Desktop.slnx", "--logger", "trx;LogFileName=" + CodingAcceptanceCommand.ReportPathPlaceholder }, testSlnx.Arguments);

        Assert.Contains(result.Issues, i => i.SourcePath == "Broken.slnx" && i.Message.Contains("<Solution>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stops_at_metadata_size_and_inventory_limits()
    {
        using var owned = TestTempDirectory.Create("command-metadata-limit");
        var root = PhysicalRoot(owned);
        await File.WriteAllTextAsync(Path.Combine(root, "package.json"),
            """{"scripts":{"build":"build"}}""" + new string(' ', 128 * 1024));
        var discovery = new ProjectCommandDiscovery();
        var oversized = await discovery.DiscoverAsync(root);
        Assert.Empty(oversized.Candidates);
        Assert.Contains("128 KB", Assert.Single(oversized.Issues).Message);

        for (var number = 0; number <= 32; number++)
            await File.WriteAllTextAsync(Path.Combine(root, $"App{number}.csproj"), """<Project Sdk="Microsoft.NET.Sdk" />""");
        var overflow = await discovery.DiscoverAsync(root);
        Assert.Empty(overflow.Candidates);
        Assert.Contains("too many project files", Assert.Single(overflow.Issues).Message);
    }

    [PosixFact]
    public async Task Excludes_linked_checkout_folders_and_linked_metadata()
    {
        using var owned = TestTempDirectory.Create("command-metadata-linked");
        var parent = PhysicalRoot(owned);
        var checkout = Directory.CreateDirectory(Path.Combine(parent, "repo")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(parent, "external")).FullName;
        var externalMetadata = Path.Combine(outside, "package.json");
        await File.WriteAllTextAsync(externalMetadata, """{"scripts":{"build":"hidden"}}""");
        var linkedFolder = Path.Combine(checkout, "linked");
        var linkedFile = Path.Combine(checkout, "package.json");
        Directory.CreateSymbolicLink(linkedFolder, outside);
        try
        {
            File.CreateSymbolicLink(linkedFile, externalMetadata);
            try
            {
                var discovery = new ProjectCommandDiscovery();
                var folder = await discovery.DiscoverAsync(checkout, "linked");
                Assert.Empty(folder.Candidates);
                Assert.Contains("linked", Assert.Single(folder.Issues).Message, StringComparison.OrdinalIgnoreCase);
                var file = await discovery.DiscoverAsync(checkout);
                Assert.Empty(file.Candidates);
                Assert.Contains("linked", Assert.Single(file.Issues).Message, StringComparison.OrdinalIgnoreCase);
            }
            finally { File.Delete(linkedFile); }
        }
        finally { Directory.Delete(linkedFolder); }
    }

    private static string PhysicalRoot(TestTempDirectory owned) => SandboxPathResolver.ResolvePhysicalPath(owned.Path);
}
