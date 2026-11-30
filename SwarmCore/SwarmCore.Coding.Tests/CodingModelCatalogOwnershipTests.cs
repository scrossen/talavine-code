using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting;

namespace SwarmCore.Coding.Tests;

public sealed class CodingModelCatalogOwnershipTests
{
    private static readonly CodingLane Lane = new("test", "catalog", "Configured-ID");

    [Fact]
    public async Task Tokenless_provider_keeps_configured_choice_without_starting_discovery()
    {
        var provider = DispatchProxy.Create<ILlmProvider, Legacy>();
        var catalog = await new CodingModelCatalog(new LlmProviderRegistry([provider]), []).GetCatalogAsync(Lane);
        Assert.Equal(["Configured-ID"], catalog.Models);
        Assert.Contains("unavailable", catalog.UnavailableReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scope_survives_until_provider_cleanup_after_caller_cancel_or_deadline(bool deadline)
    {
        var provider = DispatchProxy.Create<ILlmProvider, Owned>();
        var owned = (Owned)(object)provider;
        using var services = new ServiceCollection().AddScoped<ILlmProvider>(_ => provider)
            .AddScoped<ILlmProviderRegistry, LlmProviderRegistry>().AddScoped<CodingModelCatalog>().BuildServiceProvider();
        using var caller = new CancellationTokenSource();
        async Task<LlmModelCatalog> Read()
        {
            using var scope = services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<CodingModelCatalog>().GetCatalogAsync(Lane, caller.Token);
        }
        var read = Read();
        if (!deadline) await caller.CancelAsync();
        try
        {
            await owned.CleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(22));
            Assert.False(owned.Disposed);
            Assert.False(read.IsCompleted);
        }
        finally { owned.ReleaseCleanup.TrySetResult(); }
        if (deadline)
        {
            var result = await read;
            Assert.Equal(["Configured-ID"], result.Models);
            Assert.Contains("timed out", result.UnavailableReason);
        }
        else
        {
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
            Assert.Equal(caller.Token, cancelled.CancellationToken);
        }
        Assert.True(owned.Disposed);
    }

    public class Legacy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            "get_ProviderName" => "catalog",
            _ => throw new InvalidOperationException($"Unexpected provider operation {method?.Name}")
        };
    }

    public class Owned : Legacy, ILlmModelCatalogProvider, IDisposable
    {
        public TaskCompletionSource CleanupStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCleanup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;

        public async Task<LlmModelCatalog> GetModelCatalogAsync(CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() => CleanupStarted.TrySetResult());
            await CleanupStarted.Task;
            await ReleaseCleanup.Task;
            return new(["late model"], "Provider catalog");
        }
    }
}
