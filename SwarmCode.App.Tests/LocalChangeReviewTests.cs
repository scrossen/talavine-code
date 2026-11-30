using System.Reflection;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using SwarmCode.App.Components.Chat;
using SwarmCore.Chat.Components;
using SwarmCore.Testing;

namespace SwarmCode.App.Tests;

public sealed class LocalChangeReviewTests
{
    [GitFact]
    public async Task Viewed_is_retained_on_reopen_and_does_not_follow_new_bytes_or_another_task()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var root = fixture.Root;
        TestGit.InitRepository(root);
        const string path = "viewed.txt";
        var file = Path.Combine(root, path);
        await File.WriteAllTextAsync(file, "original line\n");
        TestGit.RunChecked(root, "add", "--", path);
        TestGit.RunChecked(root, "commit", "-m", "Viewed baseline");
        await File.WriteAllTextAsync(file, "reviewed line\n");
        var runner = await fixture.State.GetRunnerAsync(fixture.Session.Id);
        var otherTask = await fixture.State.NewSessionAsync();
        var otherRunner = await fixture.State.GetRunnerAsync(otherTask.Id);
        Assert.NotNull(runner);
        Assert.NotNull(otherRunner);

        await using var screen = new BunitContext();
        var wait = TimeSpan.FromSeconds(20);
        IRenderedComponent<LocalChangeReview> Open() => screen.Render<LocalChangeReview>(parameters => parameters
            .Add(x => x.Runner, runner).Add(x => x.File, new ChangedFile(path, " M"))
            .Add(x => x.ReviewerWorkspace, fixture.State.Workspace));
        static string Status(IRenderedComponent<LocalChangeReview> page) => page.Find(".review-findings__row").TextContent;

        var opened = Open();
        opened.WaitForAssertion(() => Assert.Contains("Unviewed at this revision", Status(opened)), wait);
        opened.Find(".review-findings__row button").Click();
        opened.WaitForAssertion(() => Assert.Contains("Viewed at this revision", Status(opened)), wait);
        opened.Dispose();

        var reopened = Open();
        reopened.WaitForAssertion(() => Assert.Contains("Viewed at this revision", Status(reopened)), wait);
        var oldUnview = await reopened.InvokeAsync(() => CaptureClick(screen, reopened.FindComponent<ReviewFindingsPanel>(), "Mark unviewed"));
        reopened.Render(p => p.Add(x => x.Runner, otherRunner));
        reopened.WaitForAssertion(() => Assert.Contains("Unviewed at this revision", Status(reopened)), wait);
        reopened.Find(".review-findings__row button").Click();
        reopened.WaitForAssertion(() => Assert.Contains("Viewed at this revision", Status(reopened)), wait);
        await reopened.InvokeAsync(oldUnview);
        Assert.Contains("Viewed at this revision", Status(reopened));
        reopened.Render(p => p.Add(x => x.Runner, runner));
        reopened.WaitForAssertion(() => Assert.Contains("Viewed at this revision", Status(reopened)), wait);

        await File.WriteAllTextAsync(file, "new line at the same Git status\n");
        reopened.Render(p => p.Add(x => x.RefreshToken, 1));
        reopened.WaitForAssertion(() => Assert.Contains("Unviewed at this revision", Status(reopened)), wait);
        Assert.Equal("new line at the same Git status\n", await File.ReadAllTextAsync(file));
        Assert.Contains("original line", TestGit.RunChecked(root, "show", ":" + path));
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }

    [GitFact]
    public async Task The_review_panel_stages_one_hunk_and_requires_confirmation_before_working_file_undo()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var root = fixture.Root;
        TestGit.InitRepository(root);
        const string path = "review.txt";
        var full = Path.Combine(root, path);
        var lines = Enumerable.Range(1, 45).Select(number => $"line {number}").ToArray();
        await File.WriteAllLinesAsync(full, lines);
        TestGit.RunChecked(root, "add", "--", path);
        TestGit.RunChecked(root, "commit", "-m", "Reviewed baseline");
        lines[8] = "stage this part";
        lines[35] = "undo only this part";
        await File.WriteAllLinesAsync(full, lines);
        var runner = await fixture.State.GetRunnerAsync(fixture.Session.Id);
        Assert.NotNull(runner);

        await using var screen = new BunitContext();
        screen.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true).SetVoidResult();
        var page = screen.Render<LocalChangeReview>(parameters => parameters.Add(component => component.Runner, runner)
            .Add(component => component.File, new ChangedFile(path, " M")));
        var wait = TimeSpan.FromSeconds(20);
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll("[role=group]").Count), wait);
        Assert.Contains("Reviewed revision", page.Markup);
        var firstHunk = page.FindAll("[role=group]").Single(group => group.TextContent.Contains("stage this part", StringComparison.Ordinal));
        firstHunk.QuerySelectorAll("button").Single(button => button.TextContent == "Stage hunk").Click();
        page.WaitForAssertion(() => Assert.Contains("Staged the reviewed change", page.Markup), wait);
        var index = TestGit.RunChecked(root, "show", ":" + path);
        Assert.Contains("stage this part", index);
        Assert.DoesNotContain("undo only this part", index);
        Assert.Contains("undo only this part", await File.ReadAllTextAsync(full));

        page.Render(parameters => parameters.Add(component => component.File, new ChangedFile(path, "MM"))
            .Add(component => component.RefreshToken, 1));
        page.WaitForAssertion(() => Assert.Contains("Staged hunk 1", page.Markup), wait);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Contains("exclusive Windows file handle", page.Markup);
            return;
        }
        const string promptGroup = ".sc-notice--warn[role=group]";
        var groupLabel = page.FindAll("[role=group]").Single(group => group.TextContent.Contains("undo only this part", StringComparison.Ordinal))
            .GetAttribute("aria-label");
        var groupSelector = $"[role=group][aria-label='{groupLabel}']";
        const string triggerSelector = "button[aria-expanded]";
        page.Find($"{groupSelector} {triggerSelector}").Click();
        var confirmation = page.Find($"{groupSelector} {promptGroup}");
        Assert.Equal("Undo these reviewed lines in the working file?", confirmation.GetAttribute("aria-label"));
        Assert.Equal("true", page.Find($"{groupSelector} {triggerSelector}").GetAttribute("aria-expanded"));
        Assert.Equal(new[] { "Keep changes", "Confirm undo" }, confirmation.QuerySelectorAll("button").Select(button => button.TextContent));
        var openFocus = Assert.Single(screen.JSInterop.Invocations).Arguments[0];
        var oldKeep = await page.InvokeAsync(() => CaptureClick(screen, page, "Keep changes"));
        var oldConfirm = await page.InvokeAsync(() => CaptureClick(screen, page, "Confirm undo"));
        Assert.Contains("undo only this part", await File.ReadAllTextAsync(full));
        confirmation.QuerySelectorAll("button").Single(button => button.TextContent == "Keep changes").Click();
        Assert.Empty(page.FindAll(promptGroup));
        Assert.Equal("false", page.Find($"{groupSelector} {triggerSelector}").GetAttribute("aria-expanded"));
        Assert.Equal(2, screen.JSInterop.Invocations.Count);
        Assert.NotEqual(openFocus, screen.JSInterop.Invocations.Last().Arguments[0]);
        Assert.Contains("undo only this part", await File.ReadAllTextAsync(full));

        page.Find($"{groupSelector} {triggerSelector}").Click();
        await page.InvokeAsync(oldConfirm);
        Assert.Contains("undo only this part", await File.ReadAllTextAsync(full));
        Assert.Single(page.FindAll($"{groupSelector} {promptGroup}"));
        await page.InvokeAsync(oldKeep);
        Assert.Single(page.FindAll($"{groupSelector} {promptGroup}"));
        page.FindAll($"{groupSelector} {promptGroup} button").Single(button => button.TextContent == "Confirm undo").Click();
        page.WaitForAssertion(() => Assert.Contains("Undid the reviewed working-file change", page.Markup), wait);
        Assert.DoesNotContain("undo only this part", await File.ReadAllTextAsync(full));
        Assert.Contains("stage this part", await File.ReadAllTextAsync(full));
        Assert.Equal(index, TestGit.RunChecked(root, "show", ":" + path));
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }

    private static Func<Task> CaptureClick<T>(BunitContext screen, IRenderedComponent<T> page, string label) where T : IComponent
    {
        // Keep the rendered callback so the test can replay an event captured before a rerender.
        var readFrames = typeof(Renderer).GetMethod("GetCurrentRenderTreeFrames", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(readFrames);
        var frames = Assert.IsType<ArrayRange<RenderTreeFrame>>(readFrames.Invoke(screen.Renderer, [page.ComponentId]));
        var labelIndex = Array.FindIndex(frames.Array, 0, frames.Count, frame =>
            frame.FrameType == RenderTreeFrameType.Text && frame.TextContent.Trim() == label ||
            frame.FrameType == RenderTreeFrameType.Markup && frame.MarkupContent.Trim() == label);
        Assert.True(labelIndex > 0, $"The review must render the {label} button.");
        var buttonIndex = Array.FindLastIndex(frames.Array, labelIndex - 1, frame =>
            frame.FrameType == RenderTreeFrameType.Element && frame.ElementName == "button");
        Assert.True(buttonIndex >= 0);
        var callback = Assert.Single(frames.Array.Skip(buttonIndex + 1).Take(labelIndex - buttonIndex - 1),
            frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "onclick").AttributeValue;
        return callback switch
        {
            EventCallback handler => () => handler.InvokeAsync(new MouseEventArgs()),
            EventCallback<MouseEventArgs> handler => () => handler.InvokeAsync(new MouseEventArgs()),
            Func<Task> action => action,
            _ => throw new InvalidOperationException($"The {label} button must render a click callback."),
        };
    }
}
