using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Agent.ToolUseEngine;

namespace SwarmCode.Hosting;

public sealed partial class ConversationRunner
{
    /// <summary>Exports this session's durable transcript. Relative paths resolve from its effective workspace.</summary>
    public Task<string?> ExportTranscriptAsync(string? requestedPath, CancellationToken ct = default)
        => Task.Run(async () =>
        {
            using var admission = RuntimeWork is null ? null : await RuntimeWork.EnterAsync(ct).ConfigureAwait(false);
            lock (_gate) { if (_disposed) throw new InvalidOperationException("Open the session before exporting its transcript."); }

            var catalog = _services.GetService<WorkspaceSessionCatalog>();
            var store = _services.GetService<IAgentSessionStore>();
            if (catalog is null || store is null) throw new InvalidOperationException("Export is unavailable in this session's runtime.");
            var folder = _services.GetService<SwarmCodeDataPaths>() is { } paths ? Path.Combine(paths.RootDirectory, "exports") : null;
            var result = await SessionTranscriptExport.WriteAsync(catalog, store, ConversationId, requestedPath, folder,
                ResolveSessionWorkspaceAsync, ct).ConfigureAwait(false);
            return result?.Path;
        }, ct);
}
