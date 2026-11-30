using SwarmCode.Hosting.Projects;
using SwarmCore.Coding.Projects;
using SwarmCore.Testing;

namespace SwarmCode.Hosting.Tests;

public sealed partial class MyAppsTests
{
    [InstalledPreviewChromeFact]
    public async Task Saved_preview_checks_verify_real_elements_and_replay_after_restart()
    {
        var app = App();
        var file = Path.Combine(app.Root, "page.html");
        File.WriteAllText(file, """
            <!doctype html><h1 aria-label="Status">Ready</h1><h2>Duplicate</h2><h2>Duplicate</h2>
            <button style="opacity:0">Invisible</button>
            <div style="overflow:hidden;height:32px;width:70px;position:relative">
              <h3 style="position:absolute;top:0;left:100px;margin:0">Clipped</h3>
              <h3 style="position:absolute;top:0;left:60px;width:100px;margin:0">Partial</h3>
              <h3 id="moving" aria-label="Before reveal" style="position:absolute;top:0;left:120px;margin:0">Ready</h3>
            </div>
            <div data-private><h2>Internal title</h2></div><input aria-label="Public label">
            <script>
            const observe = IntersectionObserver.prototype.observe;
            IntersectionObserver.prototype.observe = function(target) {
              if (target.id === 'moving' && target.getAttribute('aria-label') === 'Before reveal') {
                target.setAttribute('aria-label', 'After reveal');
                target.style.left = '0px';
              }
              return observe.call(this, target);
            };
            </script>
            """);
        TestGit.RunChecked(app.Root, "init");
        TestGit.RunChecked(app.Root, "add", "page.html");
        TestGit.RunChecked(app.Root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-m", "fixture");
        var port = Port();
        Manifest(app, Worker("http", port.ToString(), "0", "page.html") with { Url = $"http://127.0.0.1:{port}/?transient=yes" });
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var ct = budget.Token;
        var sessions = new WorkspaceSessionCatalog(Paths);
        var task = await sessions.CreateAsync(app.Root);
        await using var runtime = Runtime();
        await using var service = new TaskPreviewService(runtime, sessions, Paths, () => true);
        var plan = await service.ReviewAsync(task.Id, app.Root, ct);
        var run = await service.OpenAsync(plan, _ => Task.CompletedTask, ct);
        var definition = new TaskPreviewCheckDefinition("Page status", TaskPreviewViewport.Desktop, "heading", "Status", "Ready");
        var check = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.VerifyAndSaveAsync(run, 1, check, 0, definition, ct));
        var epoch = (await service.TakeAsync(run, 1, ct)).Epoch;
        var saved = await service.VerifyAndSaveAsync(run, epoch, check, 0, definition, ct);
        Assert.True(saved.Passed, saved.Message);
        Assert.Equal(TaskPreviewCheckSource.Stable, saved.SourceState);
        Assert.DoesNotContain("transient", saved.Observation.Location);
        var first = Assert.Single(await service.ListAsync(run, ct));
        Assert.Equal(saved.SourceBefore!.ContentSha256, Assert.Single(first.Revisions).SourceFingerprint);
        var negative = await service.RunAsync(run, epoch, check, first.Version, new(ExactText: "Wrong"), ct);
        Assert.False(negative.Passed);
        Assert.Equal(first.ActiveRevisionId, negative.RevisionId);
        var ambiguous = await service.VerifyAndSaveAsync(run, epoch, check, first.Version, definition with { Name = "Duplicate" }, ct);
        Assert.False(ambiguous.Passed);
        Assert.Contains("Multiple", ambiguous.Message);
        var invisible = await service.VerifyAndSaveAsync(run, epoch, check, first.Version,
            definition with { Role = "button", Name = "Invisible", ExactText = null }, ct);
        Assert.False(invisible.Passed);
        foreach (var unavailable in new[] { "Clipped", "Internal title" })
        {
            var unverified = await service.VerifyAndSaveAsync(run, epoch, check, first.Version,
                definition with { Name = unavailable, ExactText = null }, ct);
            Assert.False(unverified.Passed);
        }
        Assert.Equal(first.Version, Assert.Single(await service.ListAsync(run, ct)).Version);
        var moved = await service.VerifyAndSaveAsync(run, epoch, check, first.Version, definition with { Name = "Before reveal" }, ct);
        Assert.False(moved.Passed, "The old name was only present while the heading was fully clipped.");
        Assert.Equal(first.Version, Assert.Single(await service.ListAsync(run, ct)).Version);
        var revealed = await service.RunAsync(run, epoch, check, first.Version, new(Name: "After reveal"), ct);
        Assert.True(revealed.Passed, revealed.Message);
        Assert.True((await service.RunAsync(run, epoch, check, first.Version, new(Name: "Partial", ExactText: "Partial"), ct)).Passed);
        var publicLabel = await service.VerifyAndSaveAsync(run, epoch, Guid.NewGuid(), 0,
            definition with { Role = "textbox", Name = "Public label", ExactText = null }, ct);
        Assert.True(publicLabel.Passed, publicLabel.Message);
        // Uncommitted source differs while the existing browser document still faithfully shows Ready.
        File.WriteAllText(file, "<h1 aria-label='Status'>Changed</h1>");
        var oldPage = await service.RunAsync(run, epoch, check, first.Version, new(TaskPreviewViewport.Mobile), ct);
        Assert.True(oldPage.Passed, oldPage.Message);
        Assert.Equal((390, 844), (oldPage.Observation.Width, oldPage.Observation.Height));
        Assert.NotEqual(saved.SourceBefore, oldPage.SourceBefore);
        await service.StopAsync(run, ct);
        var reopened = await service.OpenAsync(plan, _ => Task.CompletedTask, ct);
        var nextEpoch = (await service.TakeAsync(reopened, 1, ct)).Epoch;
        var failed = await service.RunAsync(reopened, nextEpoch, check, first.Version, null, ct);
        Assert.False(failed.Passed);
        Assert.NotEqual(saved.Run.RunId, failed.Run.RunId);
        var repaired = await service.VerifyAndSaveAsync(reopened, nextEpoch, check, first.Version, definition with { ExactText = "Changed" }, ct);
        Assert.True(repaired.Passed, repaired.Message);
        var second = Assert.Single(await service.ListAsync(reopened, ct), row => row.Id == check);
        Assert.Equal(2, second.Revisions.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RollbackAsync(reopened, nextEpoch, check,
            first.Version, first.ActiveRevisionId!.Value, ct));
        await service.RollbackAsync(reopened, nextEpoch, check, second.Version, first.ActiveRevisionId!.Value, ct);
        var restored = Assert.Single(await service.ListAsync(reopened, ct), row => row.Id == check);
        Assert.Equal(first.ActiveRevisionId, restored.ActiveRevisionId);
        Assert.False((await service.RunAsync(reopened, nextEpoch, check, restored.Version, null, ct)).Passed);
        var disk = Directory.EnumerateFiles(Path.Combine(Paths.RootDirectory, "app-procedures"), "*.json")
            .Select(File.ReadAllText).Single(s => s.Contains("preview.assertVisible", StringComparison.Ordinal) && s.Contains(check.ToString("N"), StringComparison.Ordinal));
        Assert.DoesNotContain(run.RunId.ToString(), disk);
        Assert.DoesNotContain(run.TargetId, disk);
        Assert.DoesNotContain("transient", disk);
    }
}
