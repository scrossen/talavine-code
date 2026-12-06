using Microsoft.Extensions.Options;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Prompting;
using SwarmCore.Coding.RepositorySearch;
using SwarmCore.Missions;
using Xunit;

namespace SwarmCore.Coding.Tests;

public sealed class RepositoryFileEvidenceTests
{
    [Fact]
    public async Task ReadAsync_And_OpenedAt_SucceedRepeatedlyAcrossDeepPathsWithoutStackCorruption()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "swarmcore-rfe-" + Guid.NewGuid().ToString("N"));
        try
        {
            var nested = Path.Combine(tempRoot, "alpha", "beta", "gamma");
            Directory.CreateDirectory(nested);
            var physicalRoot = SandboxPathResolver.ResolvePhysicalPath(tempRoot);
            var relative = "alpha/beta/gamma/AGENTS.md";
            var fullPath = Path.Combine(physicalRoot, "alpha", "beta", "gamma", "AGENTS.md");
            const string expectedText = "# Rules\nKeep edits focused and verified.\n";
            await File.WriteAllTextAsync(fullPath, expectedText);

            // Repeatedly verify OpenedAt + ReadAsync (on Apple Silicon ARM64, the former
            // variadic fcntl(F_GETPATH) P/Invoke corrupted the caller's stack frame on the
            // very first calls).
            for (var i = 0; i < 64; i++)
            {
                using var handle = RepositoryFileEvidence.Open(fullPath);
                Assert.NotNull(handle);
                Assert.False(handle!.IsInvalid);
                Assert.True(RepositoryFileEvidence.OpenedAt(handle, fullPath));
                Assert.False(RepositoryFileEvidence.OpenedAt(handle, fullPath + ".other"));

                var capture = await RepositoryFileEvidence.ReadAsync(
                    physicalRoot, relative, maxBytes: 4096, remainingBytes: 4096, CancellationToken.None, includeText: true);
                Assert.Null(capture.Exclusion);
                Assert.Equal(expectedText, capture.Text);
                Assert.NotNull(capture.File);
                Assert.Equal(relative, capture.File!.RelativePath);
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ReadAsync_RejectsSymlinkTargets()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "swarmcore-rfe-link-" + Guid.NewGuid().ToString("N"));
        var outsideRoot = Path.Combine(Path.GetTempPath(), "swarmcore-rfe-out-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempRoot);
            Directory.CreateDirectory(outsideRoot);
            var physicalRoot = SandboxPathResolver.ResolvePhysicalPath(tempRoot);
            var targetFile = Path.Combine(SandboxPathResolver.ResolvePhysicalPath(outsideRoot), "secret.txt");
            await File.WriteAllTextAsync(targetFile, "outside");
            var linkPath = Path.Combine(physicalRoot, "link.txt");
            try
            {
                File.CreateSymbolicLink(linkPath, targetFile);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return;
            }

            var capture = await RepositoryFileEvidence.ReadAsync(
                physicalRoot, "link.txt", maxBytes: 4096, remainingBytes: 4096, CancellationToken.None, includeText: true);
            Assert.Equal(RepositoryFileExclusion.Linked, capture.Exclusion);
            Assert.Null(capture.Text);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
            if (Directory.Exists(outsideRoot)) Directory.Delete(outsideRoot, recursive: true);
        }
    }

    [Fact]
    public async Task RepoInstructionsInjector_ReadsWorkspaceAndAncestorAgentsMd()
    {
        var outer = Path.Combine(Path.GetTempPath(), "swarmcore-instr-" + Guid.NewGuid().ToString("N"));
        try
        {
            var repo = Path.Combine(outer, "nested", "sample");
            Directory.CreateDirectory(repo);
            var physicalOuter = SandboxPathResolver.ResolvePhysicalPath(outer);
            var physicalRepo = SandboxPathResolver.ResolvePhysicalPath(repo);
            await File.WriteAllTextAsync(Path.Combine(physicalOuter, "AGENTS.md"), "Outer rule: keep tests green.");
            await File.WriteAllTextAsync(Path.Combine(physicalRepo, "AGENTS.md"), "Inner rule: verify live artifacts.");

            var injector = new RepoInstructionsInjector(Options.Create(new CodingOptions()));
            var request = new ContextInjectionRequest(
                ConversationId: "conv-test",
                UserMessage: "Create a global C# action",
                ProfileId: Guid.NewGuid(),
                WorkspaceRoot: physicalRepo);

            var block = await injector.BuildAsync(request, CancellationToken.None);

            Assert.NotNull(block);
            Assert.Contains("Outer rule: keep tests green.", block);
            Assert.Contains("Inner rule: verify live artifacts.", block);
        }
        finally
        {
            if (Directory.Exists(outer))
                Directory.Delete(outer, recursive: true);
        }
    }
}
