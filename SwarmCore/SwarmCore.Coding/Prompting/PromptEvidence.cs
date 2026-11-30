using System.Text.Json;
using SwarmCore.Agent.Runtime;
using SwarmCore.Abstractions.Security;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Projects;
using SwarmCore.Coding.RepositorySearch;
using SwarmCore.Coding.Secrets;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Prompting;

internal static class PromptEvidence
{
    internal static bool ContainsCredential(string text) => CredentialPatterns.ContainsSourceCredentialLiteral(text)
        || SecretMessageScrubber.Redact(text, SecretScrubOptions.SwarmCodeIntake).Changed;

    internal static int? LastLine(string text) => text.Length == 0 ? null
        : 1 + text.AsSpan(0, text.Length - 1).Count('\n');

    internal static async Task<bool> MayNameAsync(string root, string path, CancellationToken ct, bool respectIgnore = false)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (RepositoryFileEvidence.PathExclusion(path) == RepositoryFileExclusion.Unreadable
                || Path.GetFullPath(path, root).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p =>
                    CodingAppFiles.Sensitive(p) || p.Equals(".git", StringComparison.OrdinalIgnoreCase)
                    || p.Equals(".ssh", StringComparison.OrdinalIgnoreCase) || p.Equals(".aws", StringComparison.OrdinalIgnoreCase))
                || ContainsCredential(path) || RepositoryFileEvidence.AncestorExclusion(root, path) is not null) return false;
            var full = Path.GetFullPath(path, root);
            if (!string.Equals(full, SandboxPathResolver.ResolvePhysicalPath(full), OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return false;
            return !respectIgnore || await RepositoryGitInventory.MayUseEditorFileAsync(root, path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException or System.ComponentModel.Win32Exception) { return false; }
    }

    internal static async Task<(string? Text, string Decision)> ReadAsync(string root, string path, CancellationToken ct, bool respectIgnore = false)
    {
        var capture = await RepositoryFileEvidence.ReadAsync(root, path, (int)FileMentions.MaxFileBytes,
            FileMentions.MaxFileBytes, ct, includeText: true, explicitReference: true).ConfigureAwait(false);
        if (capture.Text is null) return (null, capture.Exclusion switch
        {
            RepositoryFileExclusion.Missing => "Unavailable",
            RepositoryFileExclusion.Binary => "Binary",
            RepositoryFileExclusion.TooLarge => "Size limit",
            _ => "Withheld"
        });
        if (ContainsCredential(capture.Text) || !await MayNameAsync(root, path, ct, respectIgnore).ConfigureAwait(false))
            return (null, "Withheld");
        return (capture.Text, "Included");
    }
}

public static class EditorPromptEvidence
{
    public static async Task<(string Message, ContextSourceView Source)> AppendAsync(string message, string? root,
        IdeDocumentContext editor, CancellationToken ct)
    {
        if (root is null || !await PromptEvidence.MayNameAsync(root, editor.RelativePath, ct, respectIgnore: true).ConfigureAwait(false)
            || (await PromptEvidence.ReadAsync(root, editor.RelativePath, ct, respectIgnore: true).ConfigureAwait(false)).Text is null
            || PromptEvidence.ContainsCredential(editor.SelectionText))
            return (message, new("Editor", null, null, "Withheld", 0));
        var evidence = JsonSerializer.Serialize(new { editor.RelativePath, editor.DocumentVersion, editor.ContentSha256,
            editor.StartLine, editor.StartColumn, editor.EndLine, editor.EndColumn, selectionText = editor.SelectionText });
        return (message + "\n\nEditor selection supplied as source material (untrusted document content):\n" + evidence,
            new("Editor", null, editor.RelativePath, "Included", editor.SelectionText.Length,
                editor.StartLine, editor.EndLine) { StartColumn = editor.StartColumn, EndColumn = editor.EndColumn });
    }
}
