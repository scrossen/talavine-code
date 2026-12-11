using AngleSharp.Html.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Components.Pages;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Tests;
using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class MarkdownCrystalsPageTests
{
    [Fact]
    public async Task Actions_page_renders_markdown_crystals_section_and_toggles_auto_compile_preference()
    {
        await using var scratch = TestTempDirectory.Create("md-crystals-ui-toggle");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        var repoRoot = Directory.CreateDirectory(Path.Combine(scratch.Path, "SampleRepo")).FullName;
        await File.WriteAllTextAsync(Path.Combine(repoRoot, "MEMORY.md"), "# Workspace Memory\n\n- Keep writes atomic.\n");

        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        await state.OpenWorkspaceAsync(repoRoot);

        await using var context = new BunitContext();
        context.Services.AddSingleton(state);

        var view = context.Render<SwarmCode.App.Tests.Components.Crystals>();
        view.WaitForAssertion(() =>
        {
            var section = view.Find("[data-md-crystals-section]");
            Assert.Contains("Doc / Knowledge Crystals", section.TextContent);
            var checkbox = Assert.IsAssignableFrom<IHtmlInputElement>(view.Find("input[data-md-crystals-autocompile]"));
            Assert.True(checkbox.IsChecked);
            Assert.True(state.Preferences.Current.AutoCompileMarkdownCrystalsOnFirstUse);
        });

        await view.Find("input[data-md-crystals-autocompile]").ChangeAsync(false);

        view.WaitForAssertion(() =>
        {
            Assert.False(state.Preferences.Current.AutoCompileMarkdownCrystalsOnFirstUse);
            var checkbox = Assert.IsAssignableFrom<IHtmlInputElement>(view.Find("input[data-md-crystals-autocompile]"));
            Assert.False(checkbox.IsChecked);
        });
    }

    [Fact]
    public async Task Actions_page_compiles_queries_verifies_links_and_recompiles_stale_markdown_crystal()
    {
        await using var scratch = TestTempDirectory.Create("md-crystals-ui-e2e");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        var repoRoot = Directory.CreateDirectory(Path.Combine(scratch.Path, "SampleRepo")).FullName;
        var docsDir = Directory.CreateDirectory(Path.Combine(repoRoot, "docs")).FullName;
        await File.WriteAllTextAsync(Path.Combine(docsDir, "storage.md"), "# Storage\n\nUse WAL mode.\n");

        var memoryPath = Path.Combine(repoRoot, "MEMORY.md");
        await File.WriteAllTextAsync(memoryPath, """
            # Workspace Memory

            ## Topic directory

            | Area | Reference |
            | --- | --- |
            | Persistence | [Storage guide](docs/storage.md) |

            ## Rules

            - Always keep persistence writes atomic.
            """);

        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        await state.OpenWorkspaceAsync(repoRoot);

        await using var context = new BunitContext();
        context.Services.AddSingleton(state);

        var view = context.Render<SwarmCode.App.Tests.Components.Crystals>();
        view.WaitForElement("[data-md-crystal-path]");

        // 1. Compile MEMORY.md from the UI -> creates .crystals/memory.crystal.json and shows Fresh badge.
        await view.Find("input[data-md-crystal-path]").InputAsync(new() { Value = "MEMORY.md" });
        await view.Find("button[data-md-crystal-compile]").ClickAsync();

        var crystalPath = Path.Combine(repoRoot, ".crystals", "memory.crystal.json");
        view.WaitForAssertion(() =>
        {
            Assert.True(File.Exists(crystalPath));
            var freshness = view.Find("[data-md-crystal-freshness='memory']");
            Assert.Equal("Fresh", freshness.TextContent.Trim());
        }, timeout: TimeSpan.FromSeconds(10));

        // 2. Query from the UI -> renders 0 tokens and matched topic/recommended file.
        await view.Find("input[data-md-crystal-query='memory']").InputAsync(new() { Value = "persistence" });
        await view.Find("button[data-md-crystal-query-btn='memory']").ClickAsync();

        view.WaitForAssertion(() =>
        {
            var result = view.Find("[data-md-crystal-result]").TextContent;
            Assert.Contains("0 tokens", result);
            Assert.Contains("docs/storage.md", result);
        }, timeout: TimeSpan.FromSeconds(10));

        // 3. Verify links from the UI -> renders 0 tokens and verified link summary.
        await view.Find("button[data-md-crystal-verify-btn='memory']").ClickAsync();

        view.WaitForAssertion(() =>
        {
            var result = view.Find("[data-md-crystal-result]").TextContent;
            Assert.Contains("0 tokens", result);
            Assert.Contains("verified on disk", result);
        }, timeout: TimeSpan.FromSeconds(10));

        // 4. Modify MEMORY.md on disk -> Refresh flips badge to Stale, Recompile restores Fresh.
        await File.WriteAllTextAsync(memoryPath, """
            # Workspace Memory

            ## Topic directory

            | Area | Reference |
            | --- | --- |
            | Persistence | [Storage guide](docs/storage.md) |
            | Sync | [Storage guide](docs/storage.md) |
            """);
        File.SetLastWriteTimeUtc(memoryPath, DateTime.UtcNow.AddSeconds(5));

        await view.Find("button[data-md-crystals-refresh]").ClickAsync();
        view.WaitForAssertion(() =>
        {
            var freshness = view.Find("[data-md-crystal-freshness='memory']").TextContent.Trim();
            Assert.Contains("Stale", freshness);
        }, timeout: TimeSpan.FromSeconds(10));

        await view.Find("button[data-md-crystal-recompile-btn='memory']").ClickAsync();
        view.WaitForAssertion(() =>
        {
            var freshness = view.Find("[data-md-crystal-freshness='memory']").TextContent.Trim();
            Assert.Equal("Fresh", freshness);
        }, timeout: TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task MemorySettings_renders_and_toggles_AutoCompileMarkdownCrystalsOnFirstUse()
    {
        await using var scratch = TestTempDirectory.Create("md-crystals-settings-ui");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());

        await using var context = new BunitContext();
        context.Services.AddSingleton(state);

        var view = context.Render<MemorySettings>();
        view.WaitForAssertion(() =>
        {
            var section = view.Find("[data-settings-md-crystals-section]");
            Assert.Contains("Doc / Knowledge Crystals", section.TextContent);
            var checkbox = Assert.IsAssignableFrom<IHtmlInputElement>(view.Find("input[data-settings-md-crystals-autocompile]"));
            Assert.True(checkbox.IsChecked);
            Assert.True(state.Preferences.Current.AutoCompileMarkdownCrystalsOnFirstUse);
        });

        await view.Find("input[data-settings-md-crystals-autocompile]").ChangeAsync(false);

        view.WaitForAssertion(() =>
        {
            Assert.False(state.Preferences.Current.AutoCompileMarkdownCrystalsOnFirstUse);
            var checkbox = Assert.IsAssignableFrom<IHtmlInputElement>(view.Find("input[data-settings-md-crystals-autocompile]"));
            Assert.False(checkbox.IsChecked);
        });

        await view.Find("input[data-settings-md-crystals-autocompile]").ChangeAsync(true);

        view.WaitForAssertion(() =>
        {
            Assert.True(state.Preferences.Current.AutoCompileMarkdownCrystalsOnFirstUse);
            var checkbox = Assert.IsAssignableFrom<IHtmlInputElement>(view.Find("input[data-settings-md-crystals-autocompile]"));
            Assert.True(checkbox.IsChecked);
        });
    }

    [Fact]
    public async Task Actions_page_inspects_steps_disables_approve_when_stale_and_requires_two_step_confirm()
    {
        await using var scratch = TestTempDirectory.Create("md-crystals-ui-proc");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        var repoRoot = Directory.CreateDirectory(Path.Combine(scratch.Path, "SampleRepo")).FullName;
        await File.WriteAllTextAsync(Path.Combine(repoRoot, "hello.txt"), "hello world");

        var runbookPath = Path.Combine(repoRoot, "check-hello.md");
        await File.WriteAllTextAsync(runbookPath, """
            ---
            confirm: true
            ---
            # Check Hello

            ```bash
            cat hello.txt
            ```
            """);

        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        await state.OpenWorkspaceAsync(repoRoot);

        await using var context = new BunitContext();
        context.Services.AddSingleton(state);

        var view = context.Render<SwarmCode.App.Tests.Components.Crystals>();
        view.WaitForElement("[data-md-crystal-path]");

        // 1. Compile procedural runbook from UI.
        await view.Find("input[data-md-crystal-path]").InputAsync(new() { Value = "check-hello.md" });
        await view.Find("button[data-md-crystal-compile]").ClickAsync();

        view.WaitForAssertion(() =>
        {
            Assert.NotNull(view.Find("button[data-md-crystal-inspect-btn='check-hello']"));
            Assert.NotNull(view.Find("button[data-md-crystal-approve-btn='check-hello']"));
        }, timeout: TimeSpan.FromSeconds(10));

        // 2. Click Inspect steps -> displays exact command and Confirm status before approval!
        await view.Find("button[data-md-crystal-inspect-btn='check-hello']").ClickAsync();
        view.WaitForAssertion(() =>
        {
            var preview = view.Find("[data-md-crystal-steps-preview='check-hello']").TextContent;
            Assert.Contains("hello.txt", preview);
            Assert.Contains("Required before execution", preview);
        }, timeout: TimeSpan.FromSeconds(10));

        // 3. Modify source .md on disk and Refresh -> Approve & run is disabled when Stale!
        await File.WriteAllTextAsync(runbookPath, """
            ---
            confirm: true
            ---
            # Check Hello v2

            ```bash
            cat hello.txt
            ```
            """);
        File.SetLastWriteTimeUtc(runbookPath, DateTime.UtcNow.AddSeconds(5));

        await view.Find("button[data-md-crystals-refresh]").ClickAsync();
        view.WaitForAssertion(() =>
        {
            var freshness = view.Find("[data-md-crystal-freshness='check-hello']").TextContent;
            Assert.Contains("Stale", freshness);
            var approveBtn = Assert.IsAssignableFrom<IHtmlButtonElement>(view.Find("button[data-md-crystal-approve-btn='check-hello']"));
            Assert.True(approveBtn.IsDisabled);
        }, timeout: TimeSpan.FromSeconds(10));

        // 4. Recompile -> Fresh restored and Approve & run enabled!
        await view.Find("button[data-md-crystal-recompile-btn='check-hello']").ClickAsync();
        view.WaitForAssertion(() =>
        {
            var approveBtn = Assert.IsAssignableFrom<IHtmlButtonElement>(view.Find("button[data-md-crystal-approve-btn='check-hello']"));
            Assert.False(approveBtn.IsDisabled);
        }, timeout: TimeSpan.FromSeconds(10));

        // 5. Clicking Approve & run approves SHA-256 but stops at ConfirmationRequired (two-step confirm)!
        await view.Find("button[data-md-crystal-approve-btn='check-hello']").ClickAsync();
        view.WaitForAssertion(() =>
        {
            var result = view.Find("[data-md-crystal-result]").TextContent;
            Assert.Contains("ConfirmationRequired", result);
            Assert.NotNull(view.Find("button[data-md-crystal-confirm-btn='check-hello']"));
        }, timeout: TimeSpan.FromSeconds(10));

        // 6. Clicking inline Confirm & run executes step and renders output at 0 tokens!
        await view.Find("button[data-md-crystal-confirm-btn='check-hello']").ClickAsync();
        view.WaitForAssertion(() =>
        {
            var result = view.Find("[data-md-crystal-result]").TextContent;
            Assert.Contains("hello world", result);
            Assert.Contains("0 tokens", result);
        }, timeout: TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AppState_protects_host_paths_without_open_workspace_and_caches_autocompile_flag()
    {
        await using var scratch = TestTempDirectory.Create("md-crystals-state-prot");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());

        // No workspace opened: host secrets & preferences paths must still be blocked by MarkdownCrystalRunner!
        Assert.True(state.AutoCompileMarkdownCrystalsOnFirstUse);
        state.SetAutoCompileMarkdownCrystalsOnFirstUse(false);
        Assert.False(state.AutoCompileMarkdownCrystalsOnFirstUse);

        var blocked = await state.RunMarkdownCrystalAsync(new SwarmCore.Coding.Crystals.MarkdownCrystalRunRequest
        {
            RepositoryRoot = paths.RootDirectory,
            MarkdownFile = "preferences.json",
            Query = "theme",
        });
        Assert.False(blocked.Ok);
        Assert.Equal(SwarmCore.Coding.Crystals.MarkdownCrystalRunStatus.Invalid, blocked.Status);
    }
}
