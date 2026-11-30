using System.Security.Cryptography;
using Microsoft.Extensions.Hosting;
using SwarmCore.Abstractions.IO;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding.Routing;

namespace SwarmCode.Hosting;

public sealed partial class AttachmentStore
{
    private const int MaxTestReportBytes = 4 * 1024 * 1024;
    private const int MaxTestOutputBytes = 64 * 1024;
    private const int MaxReportsPerTask = 12;
    private static readonly TimeSpan MaxReportAge = TimeSpan.FromDays(7);
    private string AttachmentRoot => Path.Combine(paths.SessionsDirectory, "attachments");

    async Task<string?> ICodingTestReportArtifacts.RetainAsync(string conversationId, CodingTestEvidence evidence,
        ReadOnlyMemory<byte> report, CancellationToken ct) => await RetainTestArtifactAsync(conversationId, evidence.RunId,
            evidence.RawReportSha256, report, ".report", MaxTestReportBytes, ct).ConfigureAwait(false);

    async Task<string?> ICodingTestReportArtifacts.RetainOutputAsync(string conversationId, CodingTestEvidence evidence,
        ReadOnlyMemory<byte> output, CancellationToken ct) => await RetainTestArtifactAsync(conversationId, evidence.RunId,
            evidence.CommandOutputSha256, output, ".output", MaxTestOutputBytes, ct).ConfigureAwait(false);

    private async Task<string?> RetainTestArtifactAsync(string conversationId, Guid runId, string? digest, ReadOnlyMemory<byte> content,
        string extension, int maxBytes, CancellationToken ct)
    {
        if (!StorageIds.IsValid(conversationId) || runId == Guid.Empty || content.Length == 0 || content.Length > maxBytes
            || digest != Convert.ToHexString(SHA256.HashData(content.Span))) return null;
        using var owner = new FileTaskOwnership(paths).Write(conversationId);
        var folder = TestReportDirectory(conversationId);
        if (!PlainAncestors(folder)) return null;
        Directory.CreateDirectory(folder);
        if (!PlainPath(folder)) return null;
        Prune(folder);
        var id = runId.ToString("N");
        var path = Path.Combine(folder, id + extension);
        // Incomplete copies are never discoverable and are pruned after a crash.
        var stage = Path.Combine(folder, id + "-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16 * 1024, useAsync: true))
            {
                await output.WriteAsync(content, ct).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(stage, path, overwrite: false);
            Prune(folder);
            return id;
        }
        finally { File.Delete(stage); }
    }

    internal Task<byte[]?> ReadTestReportAsync(string conversationId, CodingTestEvidence evidence, CancellationToken ct)
        => ReadTestArtifactAsync(conversationId, evidence.RunId, evidence.ReportArtifactId, evidence.RawReportSha256, ".report", MaxTestReportBytes, ct);

    internal Task<byte[]?> ReadTestCommandOutputAsync(string conversationId, CodingTestEvidence evidence, CancellationToken ct)
        => ReadTestArtifactAsync(conversationId, evidence.RunId, evidence.CommandOutputArtifactId, evidence.CommandOutputSha256, ".output", MaxTestOutputBytes, ct);

    private async Task<byte[]?> ReadTestArtifactAsync(string conversationId, Guid runId, string? artifact, string? digest,
        string extension, int maxBytes, CancellationToken ct)
    {
        if (!StorageIds.IsValid(conversationId) || artifact != runId.ToString("N")
            || digest is not { Length: 64 } || WorkspaceSessionCatalog.IsDeleted(paths, conversationId)) return null;
        var path = Path.Combine(TestReportDirectory(conversationId), artifact + extension);
        try
        {
            if (!PlainPath(path)) return null;
            var info = new FileInfo(path);
            if (info.LastWriteTimeUtc < DateTime.UtcNow - MaxReportAge || info.Length == 0 || info.Length > maxBytes) return null;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 16 * 1024, useAsync: true);
            if (stream.Length == 0 || stream.Length > maxBytes) return null;
            var bytes = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            return stream.Length == bytes.Length && Convert.ToHexString(SHA256.HashData(bytes)) == digest
                && !WorkspaceSessionCatalog.IsDeleted(paths, conversationId) ? bytes : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal void PruneTestReports()
    {
        try
        {
            ManagedScratch.Sweep(Path.Combine(paths.SessionsDirectory, "test-report-scratch"));
            if (!Directory.Exists(AttachmentRoot) || !PlainPath(AttachmentRoot)) return;
            foreach (var task in new DirectoryInfo(AttachmentRoot).EnumerateDirectories())
            {
                if ((task.Attributes & FileAttributes.ReparsePoint) != 0 || !StorageIds.IsValid(task.Name)) continue;
                var folder = TestReportDirectory(task.Name);
                if (Directory.Exists(folder) && PlainPath(folder)) Prune(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Retry on next startup or report. */ }
    }

    private string TestReportDirectory(string conversationId) => Path.Combine(AttachmentRoot, conversationId, "test-reports");

    private bool PlainAncestors(string folder)
    {
        for (var item = new DirectoryInfo(folder); item is not null && item.FullName != paths.RootDirectory; item = item.Parent)
        {
            var attributes = item.Attributes;
            if (attributes != (FileAttributes)(-1) && ((attributes & FileAttributes.Directory) == 0
                || (attributes & FileAttributes.ReparsePoint) != 0)) return false;
        }
        return true;
    }

    private static bool PlainPath(string path) => string.Equals(path, PhysicalPathIdentity.Resolve(path), StringComparison.Ordinal)
        && File.GetAttributes(path) is var attributes && (attributes & FileAttributes.ReparsePoint) == 0;

    private static void Prune(string folder)
    {
        try
        {
            ManagedScratch.PruneFiles(folder, "*.report", 0, MaxReportAge);
            ManagedScratch.PruneFiles(folder, "*.report", MaxReportsPerTask, TimeSpan.Zero);
            ManagedScratch.PruneFiles(folder, "*.output", 0, MaxReportAge);
            ManagedScratch.PruneFiles(folder, "*.output", MaxReportsPerTask, TimeSpan.Zero);
            ManagedScratch.PruneFiles(folder, "*.tmp", 0, TimeSpan.FromDays(1));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* A reader can still hold the artifact. */ }
    }
}

internal sealed class TestReportAttachmentCleanup(AttachmentStore attachments) : IHostedService
{
    public Task StartAsync(CancellationToken ct) => Task.Run(attachments.PruneTestReports, ct);
    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
