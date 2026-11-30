using SwarmCore.Coding.Computer;
using SwarmCore.Coding.Projects;

namespace SwarmCore.Coding.Tests;

public sealed class TaskPreviewDiagnosticBufferTests
{
    private static TaskPreviewRun Run() => new(new("profile", "task", "workspace", "checkout", "identity"),
        Guid.NewGuid(), 1, DateTime.UnixEpoch, "http://localhost:8080", "tab");

    [Fact]
    public void Diagnostic_text_and_locations_are_sanitized_before_retention()
    {
        var buffer = new TaskPreviewDiagnosticBuffer();
        var (source, line, column) = ChromeComputerSession.ParseConsoleLocation(
            "https://site-user:site-pass@example.invalid/source.js?private=query-value#source-fragment:2:5");
        buffer.Add(TaskPreviewDiagnosticKind.ConsoleWarning, source,
            "Retry https://other-user:other-pass@example.invalid/load?private=url-value#url-fragment /fetch?private=relative-value "
            + "//other.invalid/static#relative-fragment password=fixture-secret Authorization: Basic fixture-auth", line: line, column: column);
        buffer.Add(TaskPreviewDiagnosticKind.PageError, "http://localhost:8080/", "Error: failed to render\n  at https://example.invalid/?a=stack-value");
        buffer.Add(TaskPreviewDiagnosticKind.RequestFailed, "data:text/plain,browser-private", "net::ERR_ABORTED");

        var snapshot = buffer.Snapshot(Run());
        var warning = snapshot.Entries[0];
        Assert.Equal("https://example.invalid/source.js", warning.Location);
        Assert.Equal(3, warning.Line);
        Assert.Equal(6, warning.Column);
        Assert.Equal("Retry https://example.invalid/load /fetch //other.invalid/static password=[redacted] Authorization: [redacted]", warning.Message);
        Assert.Equal("Error: failed to render", snapshot.Entries[1].Message);
        Assert.Null(snapshot.Entries[2].Location);
        Assert.Equal("net::ERR_ABORTED", snapshot.Entries[2].Message);
        Assert.Equal(1, snapshot.Summary.Truncated);
    }

    [Theory]
    [InlineData("password%3Dfixture-secret", null)]
    [InlineData("failed https%3A%2F%2Ffixture-user%3Afixture-pass%40example.invalid%2F%3Fprivate%3Dfixture-query", null)]
    [InlineData("failed https://example.invalid/?private=prefix'fixture-query-suffix", "failed https://example.invalid/")]
    [InlineData("failed https://fixture-user:prefix'fixture-password-suffix@example.invalid/", "failed https://example.invalid/")]
    [InlineData("failed https://example.invalid/api?value=first%20fixture-suffix", "failed https://example.invalid/api")]
    [InlineData("pass\u200Bword=fixture-value", "password=[redacted]")]
    [InlineData("Cookie:session_id=fixture-cookie", "Cookie: [redacted]")]
    [InlineData("Set-Cookie: session_id=fixture-cookie; HttpOnly\n  continuation", "Set-Cookie: [redacted]")]
    public void Diagnostic_messages_drop_encoded_secrets_and_redact_complete_tokens(string input, string? expected)
    {
        var buffer = new TaskPreviewDiagnosticBuffer();
        buffer.Add(TaskPreviewDiagnosticKind.ConsoleError, "https://example.invalid/password%3Dfixture-url-secret", input);
        var snapshot = buffer.Snapshot(Run());
        var entry = Assert.Single(snapshot.Entries);
        Assert.Equal(expected, entry.Message);
        Assert.Equal("https://example.invalid", entry.Location);
        if (expected is null) Assert.Equal(1, snapshot.Summary.Truncated);
    }

    [Theory]
    [InlineData("password%253Dfixture-url-secret", "https://example.invalid")]
    [InlineData("password%25253Dfixture-url-secret", "https://example.invalid")]
    [InlineData("docs/heading%20one", "https://example.invalid/docs/heading%20one")]
    public void Diagnostic_locations_drop_nested_url_encodings_and_retain_safe_paths(string path, string expected)
    {
        var buffer = new TaskPreviewDiagnosticBuffer();
        buffer.Add(TaskPreviewDiagnosticKind.HttpError, $"https://example.invalid/{path}?private=fixture-query", httpStatus: 503);
        Assert.Equal(expected, Assert.Single(buffer.Snapshot(Run()).Entries).Location);
    }

    [Theory]
    [InlineData("[build] module failed", "[build] module failed")]
    [InlineData("[runtime] password=fixture-secret", "[runtime] password=[redacted]")]
    [InlineData("[worker] https://example.invalid/source?secret=fixture-value", "[worker] https://example.invalid/source")]
    [InlineData("{load} module failed", "{load} module failed")]
    [InlineData("[module unavailable]", "[module unavailable]")]
    [InlineData("{\"message\":\"fixture payload\"}", null)]
    [InlineData("[\"fixture payload\",{\"nested\":true}]", null)]
    [InlineData("{\"email\":\"fixture@example.invalid\"}\nrequest failed", null)]
    [InlineData("[{\"email\":\"fixture@example.invalid\"}] request failed", null)]
    public void Diagnostic_messages_distinguish_bracketed_prose_from_serialized_payloads(string input, string? expected)
    {
        var buffer = new TaskPreviewDiagnosticBuffer();
        buffer.Add(TaskPreviewDiagnosticKind.ConsoleWarning, null, input);
        var snapshot = buffer.Snapshot(Run());
        Assert.Equal(expected, Assert.Single(snapshot.Entries).Message);
        Assert.Equal(expected is null ? 1 : 0, snapshot.Summary.Truncated);
    }

    [Fact]
    public void Diagnostic_message_bounds_apply_after_sanitizing_complete_input()
    {
        var buffer = new TaskPreviewDiagnosticBuffer();
        var prefix = new string('x', 502);
        buffer.Add(TaskPreviewDiagnosticKind.ConsoleError, null, prefix + " password=fixture-secret more text");
        buffer.Add(TaskPreviewDiagnosticKind.ConsoleError, null, new string('x', 4090) + " password=fixture-secret");
        var snapshot = buffer.Snapshot(Run());
        Assert.Equal(prefix + " password…", snapshot.Entries[0].Message);
        Assert.Null(snapshot.Entries[1].Message);
        Assert.Equal(2, snapshot.Summary.Truncated);
    }

    [Fact]
    public void Diagnostic_retention_counts_drops_and_clear_never_reuses_a_sequence()
    {
        var buffer = new TaskPreviewDiagnosticBuffer();
        var run = Run();
        buffer.Add(TaskPreviewDiagnosticKind.ConsoleError, run.Origin, "Old failure");
        for (var i = 0; i < TaskPreviewDiagnosticBuffer.Capacity; i++)
            buffer.Add(TaskPreviewDiagnosticKind.HttpError, run.Origin, httpStatus: 503);
        buffer.Add(TaskPreviewDiagnosticKind.RequestFailed, run.Origin, new string('x', 4_097));

        var before = buffer.Snapshot(run);
        Assert.Equal(run, before.Run);
        Assert.Equal(TaskPreviewDiagnosticBuffer.Capacity, before.Entries.Count);
        Assert.Equal(new TaskPreviewDiagnosticsSummary(0, 1, 0, 1, TaskPreviewDiagnosticBuffer.Capacity, 2, 1), before.Summary);
        Assert.Null(before.Entries[^1].Message);
        Assert.Equal(503, before.Entries[0].HttpStatus);

        buffer.Clear();
        Assert.Empty(buffer.Snapshot(run).Entries);
        Assert.Equal(new TaskPreviewDiagnosticsSummary(0, 0, 0, 0, 0, 0, 0), buffer.Snapshot(run).Summary);
        buffer.Add(TaskPreviewDiagnosticKind.ConsoleError, run.Origin, "New failure");
        Assert.True(Assert.Single(buffer.Snapshot(run).Entries).Sequence > before.Entries[^1].Sequence);
        buffer.Clear(close: true);
        buffer.Add(TaskPreviewDiagnosticKind.ConsoleError, run.Origin, "Late event");
        Assert.Empty(buffer.Snapshot(run).Entries);
    }
}
