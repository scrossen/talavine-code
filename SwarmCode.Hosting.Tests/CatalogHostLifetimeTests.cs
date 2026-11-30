using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.Configuration;
using SwarmCore.LlmRouting.Providers;

namespace SwarmCode.Hosting.Tests;

public sealed class CatalogHostLifetimeTests : TempDirTest
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Host_shutdown_drains_singleton_catalog_and_rejects_new_reads(bool workspace)
    {
        var gate = new Probe();
        var options = new SwarmCodeHostOptions
        {
            RepositoryRoot = Tmp, DataPaths = Paths,
            ConfigureServices = services =>
            {
                services.AddSingleton(gate);
                services.AddSingleton<ILlmProvider, HeldProvider>();
            }
        };
        var lane = new CodingLane("catalog", "fixture-catalog", "configured");
        Func<Task<LlmModelCatalog>> read;
        IAsyncDisposable owner;
        if (workspace)
        {
            var host = await WorkspaceHost.PrepareAsync(options, null, default, discoverModels: false);
            owner = host;
            read = async () =>
            {
                using var scope = host.Services.CreateScope();
                return await scope.ServiceProvider.GetRequiredService<CodingModelCatalog>().GetCatalogAsync(lane);
            };
        }
        else
        {
            var catalog = new ModelSelectionCatalog(options);
            owner = catalog;
            read = () => catalog.GetModelsAsync(lane);
        }

        await using var lifetime = owner;
        var active = read();
        try
        {
            await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var closing = owner.DisposeAsync().AsTask();
            var closingAgain = owner.DisposeAsync().AsTask();
            await gate.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(closing.IsCompleted);
            Assert.False(closingAgain.IsCompleted);
            Assert.False(gate.Disposed);
            await Assert.ThrowsAsync<ObjectDisposedException>(read);
            Assert.Equal(1, gate.Requests);

            gate.Release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
            await Task.WhenAll(closing, closingAgain).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(gate.Disposed);
        }
        finally { gate.Release.TrySetResult(); }
    }

    private sealed class Probe
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Requests;
        public bool Disposed;
    }

    private sealed class HeldProvider(Probe gate, ILogger<OpenAILlmProvider> log, ILlmApiKeyProvider keys,
        IHttpClientFactory http, IOptions<OpenAIProviderOptions> options) : OpenAILlmProvider(log, keys, http, options), IDisposable
    {
        public override string ProviderName => "fixture-catalog";
        public override async Task<LlmModelCatalog> GetModelCatalogAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref gate.Requests);
            using var listener = cancellationToken.Register(() => gate.Cancelled.TrySetResult());
            gate.Started.TrySetResult();
            await gate.Release.Task;
            Assert.False(gate.Disposed);
            return new(["late-model"], "Fixture catalog");
        }
        public void Dispose() => gate.Disposed = true;
    }
}
