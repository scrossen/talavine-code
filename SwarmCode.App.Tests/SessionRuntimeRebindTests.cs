using System.Reflection;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Components.Pages;
using SwarmCode.App.Components.Chat;
using SwarmCode.App.Services;
using SwarmCore.Chat.Components;
using SwarmCore.Coding.Files;

namespace SwarmCode.App.Tests;

public sealed class SessionRuntimeRebindTests
{
    private static Task InvokeAsync(Session page, string method, params object[] args)
        => (Task)typeof(Session).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, args)!;

    // The pinned .NET 11 RC / bUnit combination corrupts the full page render diff.
    // Only rendering is narrowed: production initialization, parameter changes,
    // App.Changed -> AttachAsync -> Detach, send and disposal execute unchanged.
    public sealed class SessionLifecycleHarness : Session
    {
        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "textarea");
            builder.AddAttribute(1, "value", Field<string>(this, "_draft"));
            builder.CloseElement();
        }
    }

    private static T Field<T>(Session page, string name) => (T)typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }
    private static BunitContext Renderer(AppState state)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton(state);
        context.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        context.Services.AddSingleton<IdeIntegration>();
        return context;
    }
    private static async Task<CodingAttachment> DraftAsync(IRenderedComponent<SessionLifecycleHarness> view, string root, string text)
    {
        var path = Path.Combine(root, "unsent attachment.txt");
        await File.WriteAllTextAsync(path, "private synthetic evidence");
        var attachment = new CodingAttachment("unsent", Path.GetFileName(path), path, "text/plain", new FileInfo(path).Length,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(path))));
        await view.InvokeAsync(() => InvokeAsync(view.Instance, "OnDraftChanged", text));
        await view.InvokeAsync(() => InvokeAsync(view.Instance, "OnAttachmentsChanged", new object[] { new[] { attachment } }));
        return attachment;
    }

    [Fact]
    public async Task Actual_session_app_change_rebind_keeps_unsent_text_and_files_then_navigation_and_disposal_clear_them()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        await using var renderer = Renderer(fixture.State);
        var view = renderer.Render<SessionLifecycleHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await UntilAsync(() => !Field<bool>(view.Instance, "_attaching") && Field<object?>(view.Instance, "_runner") is not null);
        var oldRunner = Field<object>(view.Instance, "_runner");
        var file = await DraftAsync(view, fixture.Root, "unsent exact draft");
        await fixture.SaveAsync("memory", """{"enabled":false}""");
        await fixture.AppliedAsync();
        await UntilAsync(() => !Field<bool>(view.Instance, "_attaching") && !ReferenceEquals(oldRunner, Field<object>(view.Instance, "_runner")));
        Assert.Equal("unsent exact draft", Field<string>(view.Instance, "_draft"));
        Assert.Equal(file, Assert.Single(Field<IReadOnlyList<CodingAttachment>>(view.Instance, "_attachments")));
        Assert.True(File.Exists(file.LocalPath));
        Assert.False(fixture.Turn.Started.Task.IsCompleted); // rebind never submits a draft
        var next = await fixture.State.Sessions.CreateAsync(fixture.Root, laneName: "native");
        view.Render(p => p.Add(x => x.SessionId, next.Id));
        await UntilAsync(() => !Field<bool>(view.Instance, "_attaching") && Field<string>(view.Instance, "_attachedSessionId") == next.Id);
        Assert.Equal("", Field<string>(view.Instance, "_draft"));
        Assert.Empty(Field<IReadOnlyList<CodingAttachment>>(view.Instance, "_attachments"));
        await DraftAsync(view, fixture.Root, "dispose this draft");
        var page = view.Instance;
        await view.InvokeAsync(page.Dispose);
        view.Dispose();
        Assert.Empty(Field<IReadOnlyList<CodingAttachment>>(page, "_attachments"));
        Assert.Equal("", Field<string>(page, "_draft"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Rejected_old_runner_send_restores_only_its_current_composer_across_runtime_rebind(bool navigate, bool newerDraft)
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        await using var renderer = Renderer(fixture.State);
        var view = renderer.Render<SessionLifecycleHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await UntilAsync(() => !Field<bool>(view.Instance, "_attaching") && Field<object?>(view.Instance, "_runner") is not null);
        var file = await DraftAsync(view, fixture.Root, "restore this exact draft");
        fixture.HoldRetirement = true;
        await fixture.SaveAsync("memory", """{"enabled":false}""");
        await fixture.RetirementEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var sending = view.InvokeAsync(() => InvokeAsync(view.Instance, "OnSendAsync", "restore this exact draft"));
        try
        {
            await UntilAsync(() => Field<string>(view.Instance, "_draft") == "");
            Assert.False(sending.IsCompleted);
            if (newerDraft) await view.InvokeAsync(() => InvokeAsync(view.Instance, "OnDraftChanged", "newer unsent text"));
            if (navigate)
            {
                var next = await fixture.State.Sessions.CreateAsync(fixture.Root, laneName: "native");
                view.Render(p => p.Add(x => x.SessionId, next.Id));
            }
        }
        finally { fixture.RetirementRelease.TrySetResult(); }
        await sending.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.AppliedAsync();
        await UntilAsync(() => !Field<bool>(view.Instance, "_attaching"));
        // Flush the trailing Changed notification, so a queued Attach cannot erase a late restore.
        await Task.Delay(150);
        await view.InvokeAsync(() => { });
        Assert.Equal(navigate ? "" : newerDraft ? "newer unsent text" : "restore this exact draft", Field<string>(view.Instance, "_draft"));
        var files = Field<IReadOnlyList<CodingAttachment>>(view.Instance, "_attachments");
        if (navigate) Assert.Empty(files); else Assert.Equal(file, Assert.Single(files));
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
        Assert.Empty(fixture.State.TryGetRunner(view.Instance.SessionId)!.QueuedMessages);
    }

    [Fact]
    public async Task Explicit_project_reopen_keeps_navigation_clearing_even_for_the_same_conversation()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        await using var renderer = Renderer(fixture.State);
        var view = renderer.Render<SessionLifecycleHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await UntilAsync(() => !Field<bool>(view.Instance, "_attaching") && Field<object?>(view.Instance, "_runner") is not null);
        await DraftAsync(view, fixture.Root, "explicit navigation draft");
        var previousScope = fixture.State.Workspace!.RuntimeReloadScope;
        Assert.True(await fixture.State.OpenWorkspaceAsync(fixture.Root));
        await UntilAsync(() => !Field<bool>(view.Instance, "_attaching") && Field<Guid?>(view.Instance, "_attachedRuntimeScope") == fixture.State.Workspace!.RuntimeReloadScope);
        Assert.NotEqual(previousScope, fixture.State.Workspace!.RuntimeReloadScope);
        Assert.Equal("", Field<string>(view.Instance, "_draft"));
        Assert.Empty(Field<IReadOnlyList<CodingAttachment>>(view.Instance, "_attachments"));
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }
}
