using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Tests;
using SwarmCore.RemoteControl;
using SwarmCore.Coding.Routing;
using SwarmCore.Secrets;

namespace SwarmCode.App.Tests;

public sealed class DesktopUiWorkspaceTests
{
    [Fact]
    public async Task Native_dispatcher_crosses_the_actual_app_workspace_boundary_and_reload()
    {
        await using var scratch = Talavine.TestSupport.TestTempDirectory.Create("desktop-ui-workspace");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        await new SwarmCore.HarnessLearning.FileHarnessLearningState(Path.Combine(paths.RootDirectory, "harness-learning")).SetPausedAsync(true);
        await File.WriteAllTextAsync(paths.UserConfigPath, """
            {"PersonalMemory":{"Enabled":false},"Coding":{"SelfImprovement":{"Enabled":false}},"CodingLanes":{"DefaultLane":"fixture","Lanes":[{"Name":"fixture","Provider":"Ollama","Model":"fixture"}]}}
            """);
        var dispatcher = new HostDispatcher();
        var services = new ServiceCollection();
        services.AddSingleton(paths);
        services.AddSingleton(new AppPreferencesStore(paths));
        services.AddSingleton(new WorkspaceSessionCatalog(paths));
        services.AddSingleton(new UserSettingsFile(paths));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IOsKeyStore>(new EncryptedTestKeyStore());
        services.AddSingleton<IDesktopUiDispatcher>(dispatcher);
        Action<IServiceCollection> configure = ws =>
        {
            ws.AddSingleton(new CodingModelCatalog(new SwarmCore.LlmRouting.LlmProviderRegistry([]), []));
        };
        services.AddSingleton(configure);
        services.AddSingleton<AppState>();
        await using var provider = services.BuildServiceProvider();
        var state = provider.GetRequiredService<AppState>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Assert.True(await state.OpenWorkspaceAsync(scratch.Path, deadline.Token), state.LastError);
        var original = state.Workspace!;
        Assert.Same(dispatcher, original.Services.GetRequiredService<IDesktopUiDispatcher>());
        Assert.True(await state.ReloadWorkspaceAsync(deadline.Token));
        while (ReferenceEquals(original, state.Workspace)) await Task.Delay(25, deadline.Token);
        Assert.NotSame(original, state.Workspace);
        Assert.Same(dispatcher, state.Workspace!.Services.GetRequiredService<IDesktopUiDispatcher>());
        var goal = await state.Goals.CreateOrJoinAsync(new()
        {
            Surface = "coding", PartitionKey = SwarmCore.Coding.Goals.CodingGoalOrchestrator.Partition,
            ConversationId = "deleted-goal-fixture", IdempotencyKey = "deleted-goal-fixture", ExecutorKey = "coding",
            ObjectiveText = "Disposable stop-control fixture", ObjectiveSummary = "Fixture",
            Authority = SwarmCore.Agent.Continual.ContinualObjectiveAuthority.UserRequested("Fixture")
        }, DateTimeOffset.UtcNow);
        await state.Supervision.ControlAsync(0, SwarmCore.Coding.Supervision.SupervisionMode.Shadow,
            [new(goal.Id, goal.ConversationId, SwarmCore.Coding.Supervision.SupervisionPolicy.Intent(goal))]);
        await state.Goals.DeleteConversationAsync(goal.ConversationId);
        await state.ConfigureSupervisionAsync(1, SwarmCore.Coding.Supervision.SupervisionMode.Off, [goal.Id]);
        Assert.Equal(SwarmCore.Coding.Supervision.SupervisionMode.Off, (await state.Supervision.ReadAsync()).Mode);
        Assert.Equal(0, dispatcher.Posts); // wiring/reload does not post input or invoke a native driver
    }

    private sealed class HostDispatcher : IDesktopUiDispatcher
    {
        public int Posts { get; private set; }
        public bool CheckAccess => false;
        public void Post(Action action) { Posts++; throw new InvalidOperationException("No native input in this fixture"); }
    }
}
