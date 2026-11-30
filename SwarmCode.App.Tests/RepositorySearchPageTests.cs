using System.Collections.Concurrent;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Components.Pages;
using SwarmCode.App.Services;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Ide;
using SwarmCore.Testing;

namespace SwarmCode.App.Tests;

public sealed class RepositorySearchPageTests
{
    [GitFact]
    public async Task CSharp_symbols_select_a_project_follow_references_and_recheck_the_exact_editor_location()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var root = fixture.Root;
        TestGit.InitRepository(root);
        var source = Directory.CreateDirectory(Path.Combine(root, "src")).FullName;
        var tools = Directory.CreateDirectory(Path.Combine(root, "tools")).FullName;
        const string project = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""";
        await File.WriteAllTextAsync(Path.Combine(source, "App.csproj"), project);
        await File.WriteAllTextAsync(Path.Combine(tools, "Tools.csproj"), project);
        await File.WriteAllTextAsync(Path.Combine(tools, "Other.cs"), "class Other { void Pick() {} }");
        var definition = Path.Combine(source, "Library.cs");
        var reference = Path.Combine(source, "Use.cs");
        await File.WriteAllTextAsync(definition, "public class Library\n{\n    public static int Pick(int value) => value;\n}\n");
        await File.WriteAllTextAsync(reference, "public class Use { public int Run() => Library.Pick(1); }");
        TestGit.RunChecked(root, "add", "--", "src", "tools");
        TestGit.RunChecked(root, "commit", "-m", "Symbol navigation fixture");
        fixture.State.Preferences.Update(preferences => preferences.EditorCommand = "fixture-editor {file} {line} {column}");

        var calls = new ConcurrentQueue<string[]>();
        await using var screen = new BunitContext();
        screen.Services.AddSingleton(fixture.State);
        screen.Services.AddSingleton(sp => new IdeIntegration(sp, NullLoggerFactory.Instance, new EditorLauncher(startProcess: launch =>
        {
            calls.Enqueue(launch.ArgumentList.ToArray());
            return true;
        })));
        screen.Services.GetRequiredService<NavigationManager>().NavigateTo(AppNavigation.RepositorySearchUrl(fixture.Session.Id));
        var page = screen.Render<RepositorySearch>();
        var wait = TimeSpan.FromSeconds(25);
        page.WaitForAssertion(() => Assert.NotNull(Button("C# symbols")), wait);
        Button("C# symbols").Click();
        page.WaitForAssertion(() => Assert.Equal(3, page.FindAll("select[aria-label='C# project'] option").Count), wait);
        Assert.Equal("", page.Find("select[aria-label='C# project']").GetAttribute("value"));
        page.Find("select[aria-label='C# project']").Change("src/App.csproj");
        page.Find("input[aria-label='C# symbol name']").Input("Pick");
        page.Find("form").Submit();
        page.WaitForAssertion(() =>
        {
            Assert.Contains("Declaration · src/Library.cs:3", page.Markup);
            Assert.DoesNotContain("Other.cs", page.Markup);
        }, wait);
        Button("References").Click();
        page.WaitForAssertion(() => Assert.Contains("Reference · src/Use.cs:1", page.Markup), wait);
        Button("Definition").Click();
        page.WaitForAssertion(() => Assert.Contains("Definition · src/Library.cs:3", page.Markup), wait);
        Button("Open").Click();
        page.WaitForAssertion(() => Assert.Equal(new[] { definition, "3", "23" }, Assert.Single(calls)), wait);

        await File.WriteAllTextAsync(reference, "public class Use { public int Run() => Library.Pick(2); }");
        Button("Open").Click();
        page.WaitForAssertion(() =>
        {
            Assert.Contains("saved C# source changed", page.Find("[role='alert']").TextContent);
            Assert.Empty(page.FindAll("ul[aria-label='C# symbol results']"));
        }, wait);
        Assert.Single(calls);
        Assert.False(fixture.Turn.Started.Task.IsCompleted);

        AngleSharp.Dom.IElement Button(string name) => page.FindAll("button").Single(button => button.TextContent.Trim() == name);
    }

    [GitFact]
    public async Task Task_navigation_refresh_and_stale_results_stay_scoped_to_the_selected_checkout()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var main = fixture.Root;
        TestGit.InitRepository(main);
        await File.WriteAllTextAsync(Path.Combine(main, "same.txt"), "committed text");
        TestGit.RunChecked(main, "add", "same.txt");
        TestGit.RunChecked(main, "commit", "-m", "Repository search fixture");
        var choices = await fixture.State.ReadTaskWorktreeChoicesAsync();
        var branch = Assert.Single(choices.Branches);
        var first = await fixture.State.NewWorktreeTaskAsync(choices, branch, null);
        var second = await fixture.State.NewWorktreeTaskAsync(choices, branch, null);
        var firstRoot = Assert.IsType<TaskWorktreeBinding>(first.TaskWorktree).Worktree.WorkingRoot;
        var secondRoot = Assert.IsType<TaskWorktreeBinding>(second.TaskWorktree).Worktree.WorkingRoot;
        await File.WriteAllTextAsync(Path.Combine(firstRoot, "only-first.txt"), "first checkout");
        await File.WriteAllTextAsync(Path.Combine(secondRoot, "only-second.txt"), "second checkout");
        await File.WriteAllTextAsync(Path.Combine(main, "only-main.txt"), "main checkout");

        await using var screen = new BunitContext();
        screen.Services.AddSingleton(fixture.State);
        screen.Services.AddSingleton(sp => new IdeIntegration(sp, NullLoggerFactory.Instance));
        var navigation = screen.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(AppNavigation.RepositorySearchUrl(first.Id));
        var page = screen.Render<RepositorySearch>();
        var wait = TimeSpan.FromSeconds(20);
        page.WaitForAssertion(() => Assert.Contains("Refresh the file index", page.Markup), wait);
        ClickRefresh();
        page.WaitForAssertion(() =>
        {
            Assert.Contains("Matches checked", page.Markup);
            Assert.Contains(firstRoot, page.Markup);
            Assert.Contains("only-first.txt", page.Markup);
            Assert.DoesNotContain("only-main.txt", page.Markup);
        }, wait);

        await page.InvokeAsync(() => navigation.NavigateTo(AppNavigation.RepositorySearchUrl(second.Id)));
        page.WaitForAssertion(() =>
        {
            Assert.Contains("Refresh the file index", page.Markup);
            Assert.DoesNotContain("only-first.txt", page.Markup);
        }, wait);
        ClickRefresh();
        page.WaitForAssertion(() =>
        {
            Assert.Contains(secondRoot, page.Markup);
            Assert.Contains("only-second.txt", page.Markup);
        }, wait);

        File.Delete(Path.Combine(secondRoot, "only-second.txt"));
        page.Find("form").Submit();
        page.WaitForAssertion(() =>
        {
            Assert.Contains("file list changed", page.Markup);
            Assert.DoesNotContain("only-second.txt", page.Markup);
            Assert.Empty(page.FindAll("ul[aria-label='Matching files']"));
        }, wait);
        Assert.False(fixture.Turn.Started.Task.IsCompleted);

        void ClickRefresh() => page.FindAll("button").Single(button => button.TextContent.Trim() == "Refresh index").Click();
    }
}
