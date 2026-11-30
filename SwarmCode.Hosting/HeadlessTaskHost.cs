using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SwarmCode.Hosting.Agents;
using SwarmCore.Coding;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.TaskControl;

namespace SwarmCode.Hosting;

/// <summary>Serves one existing task with the ordinary workspace runtime. No scheduled service is started.</summary>
public static class HeadlessTaskHost
{
    public static string DiscoveryDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SwarmCore", "task-control");

    public static async Task RunAsync(SwarmCodeDataPaths paths, string checkout, string taskId, IConfiguration configuration,
        Action<string> ready, CancellationToken shutdown)
    {
        var catalog = new WorkspaceSessionCatalog(paths);
        var listed = await new IdeCompanionTasks(catalog, paths, _ => null).FindAsync(checkout, taskId, shutdown).ConfigureAwait(false);
        if (listed is null) throw new TaskControlConflictException("Choose the exact saved task and its current checkout.");
        await using var host = await PrepareWorkspaceAsync(paths, listed, configuration, shutdown).ConfigureAwait(false);
        var source = (SingleTaskRunnerSource)host.Services.GetRequiredService<IConversationRunnerSource>();
        await using var runner = host.OpenControlledSession(taskId);
        var control = await runner.AttachLocalControlAsync(checkout, shutdown).ConfigureAwait(false);
        source.Runner = runner;
        await host.StartAsync(shutdown).ConfigureAwait(false);
        await host.DiscoverLocalModelsAsync(shutdown).ConfigureAwait(false);
        await control.OpenSessionHooksAsync(shutdown).ConfigureAwait(false);
        var directory = DiscoveryDirectory;
        var server = new LocalTaskControlServer(control, directory, host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("TaskControl"));
        try
        {
            await server.StartAsync().ConfigureAwait(false);
            ready(Path.Combine(directory, LocalTaskControlServer.DiscoveryKey(control.Binding.ProfileId, taskId) + ".json"));
            try { await Task.Delay(Timeout.InfiniteTimeSpan, shutdown).ConfigureAwait(false); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
            await control.StopAndDrainAsync().ConfigureAwait(false);
            source.Runner = null;
        }
    }

    internal static Task<WorkspaceHost> PrepareWorkspaceAsync(SwarmCodeDataPaths paths, IdeCompanionTask task,
        IConfiguration configuration, CancellationToken ct, Action<IServiceCollection>? configureDesktop = null)
    {
        var catalog = new WorkspaceSessionCatalog(paths);
        // A single-task executor has no agent-team owner or scheduler. Suppress team tools and their prompt at the normal configuration seam.
        var taskConfiguration = new ConfigurationBuilder().AddConfiguration(configuration)
            .AddInMemoryCollection(new Dictionary<string, string?> { [SwarmCore.Coding.Agents.AgentTeamOptions.SectionName + ":Enabled"] = "false" }).Build();
        var options = new SwarmCodeHostOptions
        {
            RepositoryRoot = task.WorkingRoot, DataPaths = paths, Configuration = taskConfiguration,
            PermissionBroker = _ => new UiPermissionBroker { AutoApprove = false },
            UserQuestionBroker = _ => new UiUserQuestionBroker(catalog),
            ConfigureServices = services =>
            {
                configureDesktop?.Invoke(services);
                services.AddSingleton(catalog);
                services.AddSingleton<IConversationRunnerSource>(new SingleTaskRunnerSource(task.Id));
                services.AddSingleton<ICodingWorkspaceResolver>(new PinnedWorkspace(catalog, paths, task));
            },
        };
        return WorkspaceHost.PrepareAsync(options, null, ct, discoverModels: false, registrationsOnly: true);
    }

    internal static void SetRunner(WorkspaceHost host, ConversationRunner runner)
        => ((SingleTaskRunnerSource)host.Services.GetRequiredService<IConversationRunnerSource>()).Runner = runner;

    private sealed class PinnedWorkspace(WorkspaceSessionCatalog catalog, SwarmCodeDataPaths paths, IdeCompanionTask task) : ICodingWorkspaceResolver
    {
        private readonly IdeCompanionTasks _tasks = new(catalog, paths, _ => null);
        public async Task<CodingWorkspace?> ResolveAsync(string conversationId, CancellationToken ct = default)
        {
            var session = await catalog.ObserveAsync(conversationId, ct).ConfigureAwait(false);
            if (conversationId != task.Id || session is null ||
                (await _tasks.FindAsync(task.WorkingRoot, conversationId, ct).ConfigureAwait(false))?.BindingId != task.BindingId)
                throw new SwarmCore.Coding.Agents.TaskWorktreeUnavailableException("The served task changed checkout. Reopen it before continuing.");
            return new() { RepositoryRoot = task.WorkingRoot, TaskWorktree = session.TaskWorktree };
        }
    }

    private sealed class SingleTaskRunnerSource(string id) : IConversationRunnerSource
    {
        public ConversationRunner? Runner { get; set; }
        public Task<ConversationRunner?> GetRunnerAsync(string conversationId, CancellationToken ct = default)
            => Task.FromResult(TryGetRunner(conversationId));
        public ConversationRunner? TryGetRunner(string conversationId) => conversationId == id ? Runner : null;
    }
}
