using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using SwarmCode.App.Tests.Components;

namespace SwarmCode.App.Tests;

public sealed class ModelPickerLifecycleTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Navigation_releases_the_module_when_import_or_initialization_finishes_late(bool pauseDuringInitialize)
    {
        await using var context = new BunitContext();
        var interop = new PickerInterop();
        context.Services.AddSingleton<IJSRuntime>(interop);
        var picker = context.Render<ModelPicker>();
        var id = Assert.IsType<string>(picker.Find("input").GetAttribute("aria-controls"));

        await interop.ImportStarted.Task.WaitAsync(Deadline);
        if (pauseDuringInitialize)
        {
            interop.ImportResult.SetResult(interop.Module);
            Assert.Equal(id, await interop.Module.InitializingId.Task.WaitAsync(Deadline));
        }

        await picker.InvokeAsync(() => picker.Instance.DisposeAsync().AsTask());
        if (pauseDuringInitialize) interop.Module.InitializeResult.SetResult();
        else interop.ImportResult.SetResult(interop.Module);

        await interop.Module.Released.Task.WaitAsync(Deadline);
        Assert.Equal(pauseDuringInitialize ? ["initialize", "dispose"] : ["dispose"], interop.Module.Calls);
        Assert.Equal(id, interop.Module.DisposedId);
        Assert.Equal(1, interop.Module.ReleaseCount);
        Assert.False(context.Renderer.UnhandledException.IsCompleted);
    }

#pragma warning disable BL0016 // Test doubles implement browser interop without a WebView.
    private sealed class PickerInterop : IJSRuntime
    {
        public TaskCompletionSource ImportStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IJSObjectReference> ImportResult { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PickerModule Module { get; } = new();

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ImportAsync<TValue>(identifier, args);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            ImportAsync<TValue>(identifier, args);

        private async ValueTask<TValue> ImportAsync<TValue>(string identifier, object?[]? args)
        {
            Assert.Equal("import", identifier);
            Assert.Equal("./js/modelPicker.js", Assert.Single(args!));
            ImportStarted.SetResult();
            return (TValue)(object)await ImportResult.Task;
        }
    }

    private sealed class PickerModule : IJSObjectReference
    {
        public TaskCompletionSource<string> InitializingId { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource InitializeResult { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Calls { get; } = [];
        public string? DisposedId { get; private set; }
        public int ReleaseCount { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => CallAsync<TValue>(identifier, args);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            CallAsync<TValue>(identifier, args);

        private async ValueTask<TValue> CallAsync<TValue>(string identifier, object?[]? args)
        {
            Calls.Add(identifier);
            if (identifier == "initialize")
            {
                InitializingId.SetResult(Assert.IsType<string>(args![1]));
                await InitializeResult.Task;
            }
            else if (identifier == "dispose") DisposedId = Assert.IsType<string>(Assert.Single(args!));
            return default!;
        }

        public ValueTask DisposeAsync()
        {
            ReleaseCount++;
            Released.SetResult();
            return ValueTask.CompletedTask;
        }
    }
#pragma warning restore BL0016
}
