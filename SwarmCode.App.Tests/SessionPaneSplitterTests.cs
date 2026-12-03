#pragma warning disable BL0006
using System.Reflection;
using Bunit;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Components.Chat;
using SwarmCode.App.Components.Pages;
using SwarmCode.App.Services;
using SwarmCore.Chat.Components;

namespace SwarmCode.App.Tests;

public sealed class SessionPaneSplitterTests
{
    private static T Field<T>(Session page, string name) =>
        (T)typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;

    private static void InvokeVoid(Session page, string name) =>
        typeof(Session).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null);

    private static RenderTreeFrame[] RenderProduction(SessionScheduledRunnerRenderTests.BackgroundSessionHarness page)
    {
        using var builder = new RenderTreeBuilder();
        page.RenderProduction(builder);
        return builder.GetFrames().Array.Take(builder.GetFrames().Count).ToArray();
    }

    private static int FindSplitterFrameIndex(RenderTreeFrame[] frames, string splitterKey)
    {
        var needle = $"data-sc-splitter=\"{splitterKey}\"";
        for (var i = 0; i < frames.Length; i++)
        {
            if (frames[i].FrameType == RenderTreeFrameType.Markup &&
                frames[i].MarkupContent.Contains(needle, StringComparison.Ordinal))
            {
                return i;
            }
        }
        return -1;
    }

    private static int NextNonWhitespaceFrameIndex(RenderTreeFrame[] frames, int start)
    {
        for (var i = start; i < frames.Length; i++)
        {
            if (frames[i].FrameType == RenderTreeFrameType.Markup && string.IsNullOrWhiteSpace(frames[i].MarkupContent))
                continue;
            return i;
        }
        return -1;
    }

    [Fact]
    public async Task Session_renders_vertical_splitters_adjacent_to_right_side_panels()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        await using var renderer = new BunitContext();
        renderer.JSInterop.Mode = JSRuntimeMode.Loose;
        renderer.Services.AddSingleton(fixture.State);
        renderer.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        renderer.Services.AddSingleton<IdeIntegration>();

        var page = renderer.Render<SessionScheduledRunnerRenderTests.BackgroundSessionHarness>(
            p => p.Add(x => x.SessionId, fixture.Session.Id));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (Field<bool>(page.Instance, "_attaching") || Field<object?>(page.Instance, "_runner") is null)
            await Task.Delay(10, timeout.Token);

        await page.InvokeAsync(() =>
        {
            // Default view shows the workspace rail splitter directly before <aside class="sess-rail">.
            var frames = RenderProduction(page.Instance);
            var railIndex = FindSplitterFrameIndex(frames, "rail");
            Assert.True(railIndex >= 0);
            var railMarkup = frames[railIndex].MarkupContent;
            Assert.Contains("role=\"separator\"", railMarkup);
            Assert.Contains("aria-orientation=\"vertical\"", railMarkup);
            Assert.Contains("tabindex=\"0\"", railMarkup);
            var nextAfterRail = NextNonWhitespaceFrameIndex(frames, railIndex + 1);
            Assert.True(nextAfterRail >= 0);
            Assert.Equal(RenderTreeFrameType.Element, frames[nextAfterRail].FrameType);
            Assert.Equal("aside", frames[nextAfterRail].ElementName);
            Assert.Equal(-1, FindSplitterFrameIndex(frames, "artifacts"));
            Assert.Equal(-1, FindSplitterFrameIndex(frames, "changes"));

            // Opening Artifacts emits the artifacts splitter directly before <ArtifactPanel /> and hides the rail.
            InvokeVoid(page.Instance, "ToggleArtifacts");
            frames = RenderProduction(page.Instance);
            var artifactsIndex = FindSplitterFrameIndex(frames, "artifacts");
            Assert.True(artifactsIndex >= 0);
            var artifactsMarkup = frames[artifactsIndex].MarkupContent;
            Assert.Contains("role=\"separator\"", artifactsMarkup);
            Assert.Contains("aria-orientation=\"vertical\"", artifactsMarkup);
            var nextAfterArtifacts = NextNonWhitespaceFrameIndex(frames, artifactsIndex + 1);
            Assert.True(nextAfterArtifacts >= 0);
            Assert.Equal(RenderTreeFrameType.Component, frames[nextAfterArtifacts].FrameType);
            Assert.Equal(typeof(ArtifactPanel), frames[nextAfterArtifacts].ComponentType);
            Assert.Equal(-1, FindSplitterFrameIndex(frames, "rail"));

            // Opening Changes emits the changes splitter directly before <ChangesPanel /> (and swaps out Artifacts).
            InvokeVoid(page.Instance, "ToggleChanges");
            frames = RenderProduction(page.Instance);
            var changesIndex = FindSplitterFrameIndex(frames, "changes");
            Assert.True(changesIndex >= 0);
            var changesMarkup = frames[changesIndex].MarkupContent;
            Assert.Contains("role=\"separator\"", changesMarkup);
            Assert.Contains("aria-orientation=\"vertical\"", changesMarkup);
            var nextAfterChanges = NextNonWhitespaceFrameIndex(frames, changesIndex + 1);
            Assert.True(nextAfterChanges >= 0);
            Assert.Equal(RenderTreeFrameType.Component, frames[nextAfterChanges].FrameType);
            Assert.Equal(typeof(ChangesPanel), frames[nextAfterChanges].ComponentType);
            Assert.Equal(-1, FindSplitterFrameIndex(frames, "artifacts"));
            Assert.Equal(-1, FindSplitterFrameIndex(frames, "rail"));

            // Closing Changes removes its splitter and restores the workspace rail splitter.
            InvokeVoid(page.Instance, "ToggleChanges");
            frames = RenderProduction(page.Instance);
            Assert.Equal(-1, FindSplitterFrameIndex(frames, "artifacts"));
            Assert.Equal(-1, FindSplitterFrameIndex(frames, "changes"));
            Assert.True(FindSplitterFrameIndex(frames, "rail") >= 0);
        });
    }
}
#pragma warning restore BL0006
