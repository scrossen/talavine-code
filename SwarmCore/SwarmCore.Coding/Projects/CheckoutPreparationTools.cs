using SwarmCore.Abstractions.Processes;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace SwarmCore.Coding.Projects;

public interface ICheckoutPreparationAgent
{
    Task<CheckoutPreparationAgentView> ReadAsync(string task, string checkout, string directory, Func<bool> grant, CancellationToken ct);
    Task<CheckoutPreparationResult> RunAsync(string task, string checkout, string directory, long version, IReadOnlyList<string> commands,
        Func<bool> grant, CancellationToken ct);
}
public sealed record CheckoutPreparationAgentView(long Version, bool HasCompatibleRevision, bool NeedsInspection, IReadOnlyList<CheckoutPreparationChoice> Commands);
public static class CheckoutPreparationTools
{
    public const string ReadId = "project.preparation";
    public const string RunId = "project.prepare_checkout";
    public sealed record ReadInput(string RelativeDirectory = ".");
    public sealed record RunInput(long ExpectedVersion, string RelativeDirectory = ".", IReadOnlyList<string>? Commands = null);
    public sealed record Outcome(bool Replayed, Guid Revision, Guid TestRun, int Executed, string ReportSha256);
    public static IEnumerable<ToolDescriptor> Create(ICheckoutPreparationAgent host, ICurrentTurnContextAccessor turns,
        ActiveCodingPermissions permissions, ActiveCodingWorkspaces workspaces)
    {
        (string Task, string Root, Func<bool> Grant) Current(string id, ToolSideEffect effect)
        {
            var turn = turns.Current;
            if (turn?.WorkspaceRoot is not { } root || !Path.IsPathFullyQualified(root)) throw new ToolCallNotDispatchedException("Open the active task checkout.");
            var task = turn.ConversationId;
            var physical = PhysicalPathIdentity.Resolve(root);
            var attempt = workspaces.BridgeCapability(task);
            bool Granted() => ReferenceEquals(turn, turns.Current) && turn.ToolsWithheldByUser != true &&
                turn.AdmittedToolIds?.Contains(id) == true && attempt is not null && workspaces.BridgeCapability(task) == attempt &&
                workspaces.AdmitsTool(task, id) && permissions.Get(task)?.Decide(id, effect).Verdict is (CodingPermissionVerdict.Ask or CodingPermissionVerdict.Run) &&
                workspaces.Get(task)?.FullRoot is { } active && PhysicalPathIdentity.Resolve(active) == physical &&
                (id == ReadId || !workspaces.IsPlanTurn(task) && workspaces.AdmitsTool(task, BackgroundShellTools.StartToolId)
                    && turn.AdmittedToolIds.Contains(BackgroundShellTools.StartToolId)
                    && permissions.Get(task)?.Decide(BackgroundShellTools.StartToolId, ToolSideEffect.Exec).Runs == true);
            if (!Granted()) throw new ToolCallNotDispatchedException("This turn does not grant the selected checkout operation.");
            return (task, physical, Granted);
        }
        yield return ToolDescriptor.Create<ReadInput, CheckoutPreparationAgentView>(ReadId, "coding",
            "List this task's reviewed setup command IDs and saved preparation revision for a project folder.", ToolCostClass.Cheap,
            ToolSideEffect.ReadOnly, (input, ct) =>
            {
                var (task, root, grant) = Current(ReadId, ToolSideEffect.ReadOnly);
                return host.ReadAsync(task, root, input.RelativeDirectory, grant, ct);
            });
        yield return ToolDescriptor.Create<RunInput, Outcome>(RunId, "coding",
            "Prepare this checkout using reviewed build/test commands. Read project.preparation first. A compatible saved revision replays without planning. " +
            "For an unfamiliar preparation, pass up to six ordered command IDs ending with a test. Returns fresh verified report evidence.",
            ToolCostClass.Cheap, ToolSideEffect.Exec, async (input, ct) =>
            {
                var (task, root, grant) = Current(RunId, ToolSideEffect.Exec);
                var result = await host.RunAsync(task, root, input.RelativeDirectory, input.ExpectedVersion, input.Commands ?? [], grant, ct).ConfigureAwait(false);
                return new(result.Replayed, result.RevisionId, result.Evidence.RunId, result.Evidence.Counts!.Executed, result.Evidence.RawReportSha256!);
            });
    }
}
