using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Projects;
using SwarmCore.Coding.Routing;
using SwarmCore.Testing;
using Talavine.TestSupport;

namespace SwarmCore.Coding.Tests;

public sealed class TaskPreviewCheckProcedureTests
{
    private sealed class Store : IAgentProcedureStore
    {
        public AgentProcedureHistory? History { get; private set; }
        public Task<AgentProcedureHistory?> GetAsync(AgentProcedureKey key, CancellationToken ct = default)
            => Task.FromResult(History?.Key == key ? History : null);
        public Task<bool> CompareExchangeAsync(AgentProcedureKey key, long expectedVersion, AgentProcedureHistory replacement, CancellationToken ct = default)
        {
            if ((History?.Version ?? 0) != expectedVersion) return Task.FromResult(false);
            History = replacement;
            return Task.FromResult(true);
        }
        public Task<IReadOnlyList<AgentProcedureHistory>> ListAsync(string profileId, string agentId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AgentProcedureHistory>>(History?.Key.ProfileId == profileId && History.Key.AgentId == agentId ? [History] : []);
    }
    private readonly Store _store = new();
    private readonly TaskPreviewRun _run = new(new("profile", "task", "binding", "root", "checkout"), Guid.NewGuid(), 102, DateTime.UtcNow,
        "http://localhost:53212", "fixture-target");
    private readonly Guid _id = Guid.NewGuid();
    private readonly TaskPreviewCheckDefinition _definition = new("Check title", TaskPreviewViewport.Desktop, "heading", "Status", "Ready");
    private readonly CodingTestSourceSnapshot _source = new("checkout", "main", "commit", new string('A', 64));
    private string _path = "/page";
    private Task<TaskPreviewCheckObservation> Observe(TaskPreviewCheckDefinition d, CancellationToken ct)
        => Task.FromResult(new TaskPreviewCheckObservation(true, "Matched", 1, _run.Origin + _path, TaskPreviewCheckProcedure.Hash(_path),
            d.Viewport, 1280, 800, DateTimeOffset.UtcNow));
    private Task<TaskPreviewCheckReceipt> Execute(TaskPreviewCheckDefinition? definition, long version,
        Func<string, CancellationToken, Task<CodingTestSourceSnapshot?>>? source = null,
        Func<TaskPreviewCheckObservation, CancellationToken, Task>? validate = null)
        => new TaskPreviewCheckProcedure(_store).ExecuteAsync(_run, _id, version, definition, null, "launch", Observe,
            validate ?? ((_, _) => Task.CompletedTask), default,
            async (root, token) => new(source is null ? _source : await source(root, token)));

    [Fact]
    public async Task Changed_source_blocks_promotion_even_when_visible_assertion_matched()
    {
        var saved = await Execute(_definition, 0);
        var calls = 0;
        var changed = await Execute(_definition with { Title = "Edited check" }, 1, (_, _) =>
            Task.FromResult<CodingTestSourceSnapshot?>(++calls == 1 ? _source : _source with { ContentSha256 = new string('B', 64) }));
        Assert.True(changed.Observation.Matched);
        Assert.False(changed.Passed);
        Assert.Equal(TaskPreviewCheckSource.Changed, changed.SourceState);
        Assert.Equal(saved.RevisionId, _store.History!.ActiveRevisionId);
        Assert.Single(_store.History.Revisions);
    }

    [Fact]
    public async Task Unknown_source_and_another_page_have_distinct_results()
    {
        var saved = await Execute(_definition, 0, (_, _) => Task.FromResult<CodingTestSourceSnapshot?>(null));
        Assert.True(saved.Passed);
        Assert.Equal(TaskPreviewCheckSource.Unavailable, saved.SourceState);
        Assert.Null(_store.History!.Revisions.Single().Verification!.PreconditionsFingerprint);
        _path = "/other";
        var crossed = await Execute(null, 1);
        Assert.False(crossed.Passed);
        Assert.Contains("different page", crossed.Message);
        Assert.Equal(saved.RevisionId, _store.History.ActiveRevisionId);
        Assert.Empty(await new TaskPreviewCheckProcedure(_store).ListAsync(_run with { Binding = _run.Binding with { TaskId = "other" } }, default));
    }

    [GitFact]
    public async Task Changes_detected_inside_both_source_captures_cannot_pass_as_unavailable()
    {
        using var folder = TestTempDirectory.Create("preview-source-changing");
        var root = Directory.CreateDirectory(folder.Combine("checkout")).FullName;
        TestGit.InitRepository(root);
        var file = Path.Combine(root, "page.html");
        File.WriteAllText(file, "first");
        TestGit.RunChecked(root, "add", "page.html");
        TestGit.RunChecked(root, "commit", "-qm", "preview");
        var run = _run with { Binding = _run.Binding with { WorkingRoot = root } };
        var reads = 0;
        var result = await new TaskPreviewCheckProcedure(_store).ExecuteAsync(run, _id, 0, _definition, null,
            "launch", Observe, (_, _) => Task.CompletedTask, default, (path, token) =>
                CodingTestEvidenceSource.ReadCaptureAsync(path, token, name =>
                {
                    if (name == "page.html") File.WriteAllText(file, (++reads).ToString());
                }));
        Assert.Equal(2, reads);
        Assert.True(result.Observation.Matched);
        Assert.False(result.Passed);
        Assert.Equal(TaskPreviewCheckSource.Changed, result.SourceState);
        Assert.Null(result.SourceBefore);
        Assert.Null(result.SourceAfter);
        Assert.Null(_store.History);
    }

    [Fact]
    public async Task Newer_verified_edit_wins_against_inflight_repair()
    {
        await Execute(_definition, 0);
        var newer = _definition with { Title = "Concurrent replacement" };
        var calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Execute(_definition with { Title = "Old editor" }, 1,
            validate: async (_, _) =>
            {
                // Interleave a second writer immediately before acceptance of the first candidate.
                if (++calls == 2) Assert.True((await Execute(newer, 1)).Passed);
            }));
        var check = Assert.Single(await new TaskPreviewCheckProcedure(_store).ListAsync(_run, default));
        Assert.Equal(2, check.Version);
        Assert.Equal(newer, check.Revisions[^1].Definition);
    }

    [Fact]
    public async Task Lost_document_during_acceptance_prevents_initial_save()
    {
        var calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Execute(_definition, 0, validate: (_, _) =>
        {
            if (++calls == 2) throw new InvalidOperationException("Task preview disappeared.");
            return Task.CompletedTask;
        }));
        Assert.Null(_store.History);
    }
}
