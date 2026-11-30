using Microsoft.Extensions.DependencyInjection;
using SwarmCode.Hosting;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using Microsoft.Extensions.Options;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace AppRuntimeFixture;

internal static class OwnerWorker
{
    public static async Task<int> RunTerminalAsync(string profile, string taskId)
    {
        var paths = SwarmCodeDataPaths.OpenExisting(profile);
        var catalog = new WorkspaceSessionCatalog(paths);
        var task = await catalog.ObserveAsync(taskId, default);
        var options = Options.Create(new CodingOptions { RepositoryRoot = task!.RepositoryRoot });
        await using var services = new ServiceCollection().AddLogging().AddSingleton(paths).AddSingleton(catalog)
            .AddSingleton<FileTaskOwnership>().AddSingleton<IConversationStore, FileConversationStore>()
            .AddSingleton<RuntimeWorkAdmission>().AddSingleton(options)
            .AddSingleton<ICodingWorkspaceResolver>(new SessionCodingWorkspaceResolver(catalog, options))
            .AddSingleton(new BackgroundShellOwnership(profile)).AddSwarmCoreBackgroundShell().BuildServiceProvider();
        await using var runner = new ConversationRunner(services, taskId);
        await runner.LoadHistoryAsync();
        var command = runner.CommandControl!;
        var terminal = (ITaskTerminalControl)command;
        var binding = await command.ReadBindingAsync();
        var shell = await terminal.StartTerminalAsync(binding, 100, 30);
        Console.WriteLine("terminal-ready");
        if (await Console.In.ReadLineAsync() is { } line)
            await terminal.WriteTerminalAsync(binding, shell.Id, System.Text.Encoding.UTF8.GetBytes(line + "\r"));
        await Console.In.ReadLineAsync();
        return 0;
    }

    public static async Task<int> RunAsync(string profile, string taskId)
    {
        var paths = SwarmCodeDataPaths.OpenExisting(profile);
        await using var services = new ServiceCollection().AddLogging().AddSingleton(paths)
            .AddSingleton<FileTaskOwnership>().AddSingleton<FileAgentSessionStore>()
            .AddSingleton<IAgentSessionStore>(sp => sp.GetRequiredService<FileAgentSessionStore>())
            .AddSingleton<IConversationStore, FileConversationStore>().AddSingleton<FileConversationJobStore>()
            .AddSingleton<IPendingToolCallJournal, FilePendingToolCallJournal>().BuildServiceProvider();
        await using var runner = new ConversationRunner(services, taskId);
        await runner.LoadHistoryAsync();
        using var authority = runner.BeginTaskMaintenance();
        var transcript = services.GetRequiredService<FileAgentSessionStore>();
        var pending = services.GetRequiredService<IPendingToolCallJournal>();
        var jobs = services.GetRequiredService<FileConversationJobStore>();
        var call = new ToolUsePart("call", "fixture.write", new());
        await transcript.AppendAsync(taskId, new(ChatRole.Assistant, [call]));
        await pending.RecordRequestedAsync(taskId, [new(call.Id, call.Name, "{}", ToolSideEffect.WritesLocal, DateTimeOffset.UtcNow)]);
        await pending.RecordStartedAsync(taskId, call.Id);
        File.AppendAllText(Path.Combine(profile, "effects.txt"), "write\n");
        jobs.Save(taskId, new() { State = "Running" });
        Console.WriteLine("tool-started");
        await Console.Out.FlushAsync();
        if (await Console.In.ReadLineAsync() != "finish") return 3;
        await transcript.AppendAsync(taskId, new(ChatRole.Tool, [new ToolResultPart(call.Id, "saved")]));
        await pending.ClearAsync(taskId);
        new FileTranscriptJournal(paths).Append(taskId, new NoticeEntry { Kind = NoticeKind.Info, Text = "Saved tool receipt." });
        jobs.Save(taskId, new() { State = "Completed" });
        return 0;
    }
}
