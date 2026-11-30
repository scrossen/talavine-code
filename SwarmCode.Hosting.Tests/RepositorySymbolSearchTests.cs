using SwarmCore.Coding.Agents;
using SwarmCore.Coding.RepositorySearch;
using SwarmCore.Testing;

namespace SwarmCode.Hosting.Tests;

public sealed class RepositorySymbolSearchTests : TempDirTest
{
    private const string Project = "src/app/App.csproj";
    private const string Library = "src/app/Library.cs";
    private const string Consumer = "src/app/Consumer.cs";
    private const string ProjectXml = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net8.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
          </PropertyGroup>
        </Project>
        """;

    [GitFact]
    public async Task Selected_project_binds_aliases_overloads_and_shadowed_names_to_their_real_declarations()
    {
        var root = CreateRepo();
        Write(root, Library, """
            namespace Example;
            public static class Library
            {
                public static int Pick(int value) => value;
                public static int Pick(string value) => value.Length;
            }
            """);
        Write(root, Consumer, """
            using Choice = Example.Library;
            namespace Example;
            public class Consumer
            {
                private int value;
                public int First(int value) => Choice.Pick(value);
                public int Second() => Choice.Pick("two") + value;
            }
            """);
        Write(root, "src/tools/Tools.csproj", ProjectXml);
        Write(root, "src/tools/Tool.cs", "public class Tool { public int Pick() => 3; }");
        Write(root, "src/app/obj/Excluded.g.cs", "public class Generated { public void Pick() {} }");
        Commit(root);
        var search = Service(out _);
        var selected = await search.SelectAsync(root, null);
        Assert.Equal([Project, "src/tools/Tools.csproj"], (await search.ListCSharpProjectsAsync(selected)).Paths);

        var methods = await search.SearchCSharpSymbolsAsync(selected, Project, "Pick");
        Assert.False(methods.HasCompilerErrors);
        Assert.Equal(2, methods.SourceFiles);
        Assert.Equal(2, methods.Hits.Count);
        Assert.All(methods.Hits, hit => Assert.Equal(Library, hit.Location.Path));
        var integer = Assert.Single(methods.Hits, hit => hit.Location.Line == 4);
        var references = await search.NavigateCSharpSymbolAsync(selected, methods.Revision, integer.Location, RepositorySymbolAction.References);
        var call = Assert.Single(references.Hits);
        Assert.Equal((Consumer, 6), (call.Location.Path, call.Location.Line));
        Assert.Equal(RepositorySymbolRole.Reference, call.Role);
        var definitions = await search.NavigateCSharpSymbolAsync(selected, references.Revision, call.Location, RepositorySymbolAction.Definitions);
        Assert.Equal(integer.Location, Assert.Single(definitions.Hits).Location);
        Assert.Equal(Path.GetFullPath(Library, root), await search.ValidateSymbolOpenAsync(selected, definitions.Revision, integer.Location));

        var library = await search.SearchCSharpSymbolsAsync(selected, Project, "Library");
        var declaration = Assert.Single(library.Hits, hit => hit.Kind == "NamedType");
        var aliases = await search.NavigateCSharpSymbolAsync(selected, library.Revision, declaration.Location, RepositorySymbolAction.References);
        Assert.Contains(aliases.Hits, hit => hit.Location.Path == Consumer && hit.Location.Line == 6);
        Assert.Contains(aliases.Hits, hit => hit.Location.Path == Consumer && hit.Location.Line == 7);

        var values = await search.SearchCSharpSymbolsAsync(selected, Project, "value");
        var parameter = Assert.Single(values.Hits, hit => hit.Location.Path == Consumer && hit.Kind == "Parameter");
        var parameterUses = await search.NavigateCSharpSymbolAsync(selected, values.Revision, parameter.Location, RepositorySymbolAction.References);
        Assert.Equal(6, Assert.Single(parameterUses.Hits).Location.Line);
        var field = Assert.Single(values.Hits, hit => hit.Location.Path == Consumer && hit.Kind == "Field");
        var fieldUses = await search.NavigateCSharpSymbolAsync(selected, values.Revision, field.Location, RepositorySymbolAction.References);
        Assert.Equal(7, Assert.Single(fieldUses.Hits).Location.Line);

        var tools = await search.SearchCSharpSymbolsAsync(selected, "src/tools/Tools.csproj", "Pick");
        Assert.Equal("src/tools/Tool.cs", Assert.Single(tools.Hits).Location.Path);
    }

    [GitFact]
    public async Task Changed_dependency_bytes_renames_deletions_and_branch_moves_invalidate_locations_and_reference_sets()
    {
        var root = CreateRepo();
        Write(root, Library, "public static class Library { public static int Old() => 0; }");
        Write(root, Consumer, "public static class Consumer { public static int Use() => Library.Old(); }");
        Commit(root);
        var service = Service(out _);
        var selected = await service.SelectAsync(root, null);
        var first = await service.SearchCSharpSymbolsAsync(selected, Project, "Old");
        var hit = Assert.Single(first.Hits);
        var callerPath = Path.GetFullPath(Consumer, root);
        var before = File.GetLastWriteTimeUtc(callerPath);
        Write(root, Consumer, File.ReadAllText(callerPath).Replace("Old()", "New()", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(callerPath, before);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ValidateSymbolOpenAsync(selected, first.Revision, hit.Location));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.NavigateCSharpSymbolAsync(selected, first.Revision, hit.Location, RepositorySymbolAction.References));

        const string moved = "src/app/Renamed.cs";
        TestGit.RunChecked(root, "mv", Library, moved);
        Write(root, moved, "public static class Library { public static int New() => 1; }");
        Assert.Empty((await service.SearchCSharpSymbolsAsync(selected, Project, "Old")).Hits);
        var renamed = await service.SearchCSharpSymbolsAsync(selected, Project, "New");
        var now = Assert.Single(renamed.Hits);
        Assert.Equal(moved, now.Location.Path);
        File.Delete(Path.GetFullPath(moved, root));
        Assert.Empty((await service.SearchCSharpSymbolsAsync(selected, Project, "New")).Hits);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ValidateSymbolOpenAsync(selected, renamed.Revision, now.Location));

        var caller = await service.SearchCSharpSymbolsAsync(selected, Project, "Use");
        TestGit.RunChecked(root, "switch", "-c", "same-commit-new-branch");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ValidateSymbolOpenAsync(selected, caller.Revision, Assert.Single(caller.Hits).Location));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SearchCSharpSymbolsAsync(selected, Project, "Use", cancel.Token));
    }

    [GitFact]
    public async Task Two_same_path_worktree_projects_keep_separate_symbols_and_deleted_tasks_hold_navigation()
    {
        var root = CreateRepo();
        Write(root, Library, "public class Library { public void Baseline() {} }");
        Commit(root);
        var search = Service(out var catalog);
        var tasks = new TaskWorkspaceService(catalog, Paths);
        var choices = await tasks.ReadChoicesAsync(root);
        var branch = Assert.Single(choices.Branches);
        var first = await tasks.CreateAsync(choices, branch, null, null, null, false);
        var second = await tasks.CreateAsync(choices, branch, null, null, null, false);
        var firstRoot = Assert.IsType<TaskWorktreeBinding>(first.TaskWorktree).Worktree.WorkingRoot;
        var secondRoot = Assert.IsType<TaskWorktreeBinding>(second.TaskWorktree).Worktree.WorkingRoot;
        Write(firstRoot, Library, "public class Library { public void FirstOnly() {} }");
        Write(secondRoot, Library, "public class Library { public void SecondOnly() {} }");
        var firstSelection = await search.SelectAsync(root, first.Id);
        var secondSelection = await search.SelectAsync(root, second.Id);
        var firstResult = await search.SearchCSharpSymbolsAsync(firstSelection, Project, "Only");
        var secondResult = await search.SearchCSharpSymbolsAsync(secondSelection, Project, "Only");
        Assert.Equal("FirstOnly", Assert.Single(firstResult.Hits).Name);
        var location = Assert.Single(secondResult.Hits).Location;
        Assert.Equal("SecondOnly", Assert.Single(secondResult.Hits).Name);
        Assert.Equal(Path.GetFullPath(Library, secondRoot), await search.ValidateSymbolOpenAsync(secondSelection, secondResult.Revision, location));
        await Assert.ThrowsAsync<InvalidOperationException>(() => search.ValidateSymbolOpenAsync(firstSelection, secondResult.Revision, location));

        await catalog.DeleteAsync(second.Id);
        await Assert.ThrowsAsync<TaskWorktreeUnavailableException>(() => search.ValidateSymbolOpenAsync(secondSelection, secondResult.Revision, location));
        Directory.Move(firstRoot, Path.Combine(Tmp, "moved"));
        await Assert.ThrowsAsync<TaskWorktreeUnavailableException>(() => search.SearchCSharpSymbolsAsync(firstSelection, Project, "Only"));
    }

    [GitFact]
    public async Task Unsupported_project_settings_hold_only_the_selected_project()
    {
        var root = CreateRepo();
        Write(root, Library, "public class SafeSource {}");
        Write(root, "src/other/Other.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
                <Import Project="../unknown.targets" />
                <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Commit(root);
        var search = Service(out _);
        var selected = await search.SelectAsync(root, null);
        Assert.Equal(2, (await search.ListCSharpProjectsAsync(selected)).Paths.Count);
        var unavailable = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            search.SearchCSharpSymbolsAsync(selected, "src/other/Other.csproj", ""));
        Assert.Contains("standalone", unavailable.Message);
        Assert.Equal("SafeSource", Assert.Single((await search.SearchCSharpSymbolsAsync(selected, Project, "SafeSource")).Hits).Name);
        Write(root, "Directory.Build.props", "<Project />");
        var subfolder = await search.SelectAsync(Path.Combine(root, "src", "app"), null);
        unavailable = await Assert.ThrowsAsync<InvalidOperationException>(() => search.SearchCSharpSymbolsAsync(subfolder, "App.csproj", "SafeSource"));
        Assert.Contains("Directory.Build.props", unavailable.Message);
        File.Delete(Path.Combine(root, "Directory.Build.props"));
        Write(Tmp, "global.json", """{"sdk":{"version":"8.0.100"}}""");
        unavailable = await Assert.ThrowsAsync<InvalidOperationException>(() => search.SearchCSharpSymbolsAsync(selected, Project, "SafeSource"));
        Assert.Contains("global.json", unavailable.Message);
    }

    [GitFact]
    public async Task Target_reference_pack_and_language_version_prevent_host_runtime_bindings()
    {
        var root = CreateRepo();
        Write(root, Library, "public class Example { public object Run() => System.Linq.Enumerable.CountBy(new[] { 1 }, n => n); }");
        Commit(root);
        var search = Service(out _);
        var selected = await search.SelectAsync(root, null);
        var oldTarget = await search.SearchCSharpSymbolsAsync(selected, Project, "Run");
        Assert.True(oldTarget.HasCompilerErrors);
        var method = Assert.Single(oldTarget.Hits);
        var held = await Assert.ThrowsAsync<InvalidOperationException>(() => search.NavigateCSharpSymbolAsync(selected, oldTarget.Revision,
            method.Location, RepositorySymbolAction.References));
        Assert.Contains("compiler errors", held.Message);

        Write(root, Library, "public class Example { public object Run() => System.Linq.Enumerable.GroupBy(new[] { 1 }, n => n); }");
        Assert.False((await search.SearchCSharpSymbolsAsync(selected, Project, "Run")).HasCompilerErrors);
        Write(root, Library, "public class Example { public int Run(params System.ReadOnlySpan<int> values) => values.Length; }");
        Assert.True((await search.SearchCSharpSymbolsAsync(selected, Project, "Run")).HasCompilerErrors);
        Write(root, Project, ProjectXml.Replace("net8.0", "net11.0", StringComparison.Ordinal));
        var unsupported = await Assert.ThrowsAsync<InvalidOperationException>(() => search.SearchCSharpSymbolsAsync(selected, Project, "Run"));
        Assert.Contains("C# 15.0", unsupported.Message);
    }

    [GitFact]
    public async Task Generated_ignored_and_opaque_sources_hold_instead_of_changing_overload_binding()
    {
        var root = CreateRepo();
        Write(root, Library, "public partial class Library { public static int Pick(object value) => 1; }");
        Write(root, Consumer, "public class Consumer { public int Test() => Library.Pick(\"value\"); }");
        Commit(root);
        var service = Service(out _);
        var selected = await service.SelectAsync(root, null);
        var initial = await service.SearchCSharpSymbolsAsync(selected, Project, "Pick");
        var entry = Assert.Single(initial.Hits);
        const string overload = "public partial class Library { public static int Pick(string value) => 2; }";
        const string generated = "src/app/Library.Designer.cs";
        Write(root, generated, overload);
        TestGit.RunChecked(root, "add", generated);
        var held = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SearchCSharpSymbolsAsync(selected, Project, "Pick"));
        Assert.Contains("Library.Designer.cs", held.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ValidateSymbolOpenAsync(selected, initial.Revision, entry.Location));
        File.Delete(Path.GetFullPath(generated, root));

        Write(root, ".gitignore", "Private.cs\nprivate-dir/\n");
        Write(root, "src/app/Private.cs", overload);
        held = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SearchCSharpSymbolsAsync(selected, Project, "Pick"));
        Assert.Contains("Private.cs", held.Message);
        File.Delete(Path.GetFullPath("src/app/Private.cs", root));
        Write(root, "src/app/private-dir/Library.cs", overload);
        held = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SearchCSharpSymbolsAsync(selected, Project, "Pick"));
        Assert.Contains("private-dir", held.Message);
        Assert.DoesNotContain("private-dir/Library.cs", held.Message);
    }

    [GitFact]
    public async Task Constructor_indexer_and_operator_uses_round_trip_to_their_bound_declarations()
    {
        var root = CreateRepo();
        Write(root, Library, """
            public class Box
            {
                public Box() {}
                public int this[int index] => index;
                public static Box operator +(Box left, Box right) => left;
                public static implicit operator int(Box value) => value[0];
            }
            """);
        Write(root, Consumer, """
            public class Consumer
            {
                public Box Run()
                {
                    Box left = new();
                    Box right = new Box();
                    _ = left[1];
                    return left + right;
                }
            }
            """);
        Commit(root);
        var search = Service(out _);
        var selected = await search.SelectAsync(root, null);
        var declarations = await search.SearchCSharpSymbolsAsync(selected, Project, "");
        Assert.False(declarations.HasCompilerErrors);
        var ctor = Assert.Single(declarations.Hits, hit => hit.Location.Path == Library && hit.Location.Line == 3);
        var indexer = Assert.Single(declarations.Hits, hit => hit.Location.Path == Library && hit.Location.Line == 4 && hit.Kind == "Property");
        var addition = Assert.Single(declarations.Hits, hit => hit.Location.Path == Library && hit.Location.Line == 5 && hit.Kind == "Method");
        var conversion = Assert.Single(declarations.Hits, hit => hit.Location.Path == Library && hit.Location.Line == 6 && hit.Kind == "Method");
        Assert.False(conversion.CanFindReferences);
        await CheckRoundTrip(ctor, [5, 6]);
        await CheckRoundTrip(indexer, [7]);
        await CheckRoundTrip(addition, [8]);

        async Task CheckRoundTrip(RepositorySymbolHit declaration, int[] lines)
        {
            Assert.True(declaration.CanFindReferences);
            var references = await search.NavigateCSharpSymbolAsync(selected, declarations.Revision, declaration.Location, RepositorySymbolAction.References);
            var calls = references.Hits.Where(hit => hit.Location.Path == Consumer).ToArray();
            Assert.Equal(lines, calls.Select(hit => hit.Location.Line));
            var definition = await search.NavigateCSharpSymbolAsync(selected, references.Revision, calls[0].Location, RepositorySymbolAction.Definitions);
            Assert.Equal(declaration.Location, Assert.Single(definition.Hits).Location);
        }
    }

    [GitFact]
    public async Task An_indexer_initializer_is_a_reference_at_the_opening_bracket()
    {
        var root = CreateRepo();
        Write(root, Library, "public class Bag { public int this[int index] { get => index; set {} } }");
        const string source = "public class Consumer { public Bag Create() => new Bag { [1] = 42 }; }";
        Write(root, Consumer, source);
        Commit(root);
        var search = Service(out _);
        var selected = await search.SelectAsync(root, null);
        var declarations = await search.SearchCSharpSymbolsAsync(selected, Project, "");
        Assert.False(declarations.HasCompilerErrors);
        var indexer = Assert.Single(declarations.Hits, hit => hit.Kind == "Property");
        var references = await search.NavigateCSharpSymbolAsync(selected, declarations.Revision, indexer.Location,
            RepositorySymbolAction.References);
        var reference = Assert.Single(references.Hits);
        var column = source.IndexOf('[') + 1;
        Assert.Equal((Consumer, 1, column, 1, column + 1),
            (reference.Location.Path, reference.Location.Line, reference.Location.Column, reference.Location.EndLine, reference.Location.EndColumn));
        var definition = await search.NavigateCSharpSymbolAsync(selected, references.Revision, reference.Location,
            RepositorySymbolAction.Definitions);
        Assert.Equal(indexer.Location, Assert.Single(definition.Hits).Location);
    }

    private string CreateRepo()
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "repo")).FullName;
        TestGit.InitRepository(root);
        Write(root, Project, ProjectXml);
        return root;
    }

    private RepositoryFileSearch Service(out WorkspaceSessionCatalog catalog)
    {
        catalog = new WorkspaceSessionCatalog(Paths);
        return new RepositoryFileSearch(Paths, catalog);
    }

    private static void Write(string root, string path, string text)
    {
        var full = Path.GetFullPath(path, root);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private static void Commit(string root)
    {
        TestGit.RunChecked(root, "add", "--all");
        TestGit.RunChecked(root, "commit", "-m", "C# navigation fixture");
    }
}
