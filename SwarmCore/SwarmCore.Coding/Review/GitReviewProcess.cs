using System.Text;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Agent.Git;
using SwarmCore.Coding.Tools;

namespace SwarmCore.Coding.Review;

internal static class GitReviewProcess
{
    internal const int MetadataLimit = 128 * 1024;
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    public static async Task<string> TextAsync(string root, string[] args, CancellationToken ct, string? index = null)
        => Utf8.GetString((await RunAsync(root, args, MetadataLimit, ct, index).ConfigureAwait(false)).Bytes);

    public static async Task<(byte[] Bytes, bool Truncated)> RunAsync(string root, string[] args, int limit, CancellationToken ct,
        string? index = null, byte[]? input = null, bool allowDiff = false, bool admitTruncation = false, bool isolateScratch = false)
    {
        // Reviewed commands use static arguments and literal paths. In particular diff and apply run only in
        // our scratch folder, and hash-object uses --no-filters. No checkout filters or external diff run.
        var info = GitInvocation.CreateStartInfo(root, isolateScratch
            ? ["-c", "core.autocrlf=false", "-c", "core.eol=lf", "-c", "core.safecrlf=false", .. args] : args);
        if (isolateScratch) info.Environment["GIT_CEILING_DIRECTORIES"] = Path.GetDirectoryName(root);
        info.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        if (index is not null) info.Environment["GIT_INDEX_FILE"] = index;
        info.StandardInputEncoding = Utf8;
        using var process = ChildProcessLauncher.Start(info);
        var output = ReadAsync(process.StandardOutput.BaseStream, limit, ct);
        var errors = ReadAsync(process.StandardError.BaseStream, 8 * 1024, ct);
        try
        {
            if (input is not null) await process.StandardInput.BaseStream.WriteAsync(input, ct).ConfigureAwait(false);
            process.StandardInput.Close();
            await (await Task.WhenAny(output, errors).ConfigureAwait(false)).ConfigureAwait(false);
            var result = await output.ConfigureAwait(false);
            var error = await errors.ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            if (process.ExitCode != 0 && !(allowDiff && process.ExitCode == 1))
                throw new InvalidOperationException(GitProcess.ErrorText(process.ExitCode, "", Encoding.UTF8.GetString(error.Bytes)));
            if (result.Truncated && !admitTruncation) throw new InvalidOperationException("Git review exceeded its output limit.");
            return result;
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            throw;
        }
    }

    private static async Task<(byte[] Bytes, bool Truncated)> ReadAsync(Stream input, int limit, CancellationToken ct)
    {
        using var recorded = new MemoryStream();
        var buffer = new byte[8192];
        var truncated = false;
        while (await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false) is var count && count > 0)
        {
            var keep = Math.Min(count, limit - (int)recorded.Length);
            recorded.Write(buffer, 0, keep);
            truncated |= keep != count;
        }
        return (recorded.ToArray(), truncated);
    }
}
