using Bunit;
using SwarmCode.App.Components.Chat;
using SwarmCode.App.Components.Shared;
using SwarmCode.App.Services;
using SwarmCore.Agent.Communication;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Observability;

namespace SwarmCode.App.Tests;

public sealed class GoalPresentationTests : BunitContext
{
    private const string Instructions = "Maintain this responsibility and all of its saved runtime instructions.\nPRIVATE INTERNAL EXECUTION MARKER: " +
        "Preserve source bindings, cycle metadata and worker evidence. Repeat all of the checked procedure steps only under current authority.";

    public GoalPresentationTests() => JSInterop.Mode = JSRuntimeMode.Loose;

    [Fact]
    public void Progress_uses_exact_saved_conversation_title_and_keeps_instructions_optional_and_failure_visible()
    {
        var id = Guid.NewGuid();
        var data = Data(id, Instructions) with { LastFailure = "CRM sign-in needs attention.",
            AttentionSummary = GoalProgressView.Attention(ContinualObjectiveStatus.WaitingForInput) };
        string? lookedUp = null;
        var page = Render<GoalProgressPanel>(p => p.Add(x => x.GoalId, id).Add(x => x.Reader, new Reader(data))
            .Add(x => x.ReadConversationTitle, (string conversation, CancellationToken ct) =>
            { lookedUp = conversation; return Task.FromResult<string?>("Find my next customers — saved batch"); }));
        page.WaitForAssertion(() => Assert.Equal("Find my next customers — saved batch", page.Find(".sc-goal-progress__hero h2").TextContent));
        Assert.Equal(data.ConversationId, lookedUp);
        Assert.DoesNotContain("INTERNAL EXECUTION", page.Find(".sc-goal-progress__hero").TextContent);
        var instructions = page.FindAll("details").Single(d => d.QuerySelector("summary")?.TextContent == "Goal instructions");
        Assert.False(instructions.HasAttribute("open"));
        Assert.Equal(Instructions, instructions.QuerySelector("p")!.TextContent);
        Assert.Contains("Open work to read its question and reply.", page.Find("[role=alert]").TextContent);
        Assert.DoesNotContain("CRM sign-in", page.Find("[role=alert]").TextContent);
        Assert.Null(page.Find("[role=alert]").Closest("details"));
        Assert.Contains("Open work", page.Markup);
        Assert.Contains("No recorded outcomes yet", page.Markup);
        Assert.Empty(page.FindAll("[role=progressbar]"));
    }

    [Theory]
    [InlineData(ContinualObjectiveStatus.InProgress)]
    [InlineData(ContinualObjectiveStatus.RetryScheduled)]
    [InlineData(ContinualObjectiveStatus.VerificationPending)]
    [InlineData(ContinualObjectiveStatus.Completed)]
    public void A_historical_tool_error_does_not_ask_for_help_while_work_continues_or_has_finished(ContinualObjectiveStatus status)
    {
        var id = Guid.NewGuid();
        var raw = "{\"ExitCode\":1,\"Stderr\":\"Get-FileHash is not recognized\"}";
        var data = Data(id, Instructions) with { LastFailure = raw, AttentionSummary = GoalProgressView.Attention(status) };
        var page = Render<GoalProgressPanel>(p => p.Add(x => x.GoalId, id).Add(x => x.Reader, new Reader(data)));
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("details")));
        Assert.Empty(page.FindAll("[role=alert]"));
        var details = page.FindAll("details").Single(d => d.QuerySelector("summary")?.TextContent == "Earlier issue · technical details");
        Assert.False(details.HasAttribute("open"));
        Assert.Equal(raw, details.QuerySelector("p")!.TextContent);
    }

    [Fact]
    public void Missing_optional_title_does_not_hide_results_or_expose_an_instruction_wall_as_heading()
    {
        var id = Guid.NewGuid();
        var page = Render<GoalProgressPanel>(p => p.Add(x => x.GoalId, id).Add(x => x.Reader, new Reader(Data(id, Instructions)))
            .Add(x => x.ReadConversationTitle, (string _, CancellationToken ct) => Task.FromException<string?>(new IOException("Missing session title"))));
        page.WaitForAssertion(() => Assert.NotEmpty(page.Find(".sc-goal-progress__hero h2").TextContent));
        Assert.True(page.Find(".sc-goal-progress__hero h2").TextContent.Length <= 89);
        Assert.DoesNotContain("PRIVATE INTERNAL", page.Find(".sc-goal-progress__hero").TextContent);
        Assert.Contains("No recorded outcomes yet", page.Markup);
        Assert.Empty(page.FindAll("[role=alert]"));
    }

    [Fact]
    public void Long_report_keeps_its_complete_actionable_links_in_an_expandable_update()
    {
        var id = Guid.NewGuid();
        var body = "Review [the saved draft](https://example.com/draft).\n\n" + new string('x', 300);
        var report = new GoalReport("report", id, 1, 1, DateTimeOffset.UtcNow, new DateOnly(2026, 11, 12),
            "New messages ready", body, new Dictionary<string, string>(), [], [], [], "fixture", null);
        var page = Render<GoalProgressPanel>(p => p.Add(x => x.GoalId, id)
            .Add(x => x.Reader, new Reader(Data(id, Instructions) with { Reports = [report] })));
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".sc-progress-report")));
        var update = page.Find(".sc-progress-report details");
        Assert.False(update.HasAttribute("open"));
        Assert.Equal("https://example.com/draft", update.QuerySelector("a")!.GetAttribute("href"));
        Assert.Equal("the saved draft", update.QuerySelector("a")!.TextContent);
    }

    [Theory]
    [InlineData(0, "Find my next customers")]
    [InlineData(1, "My customer team")]
    public void Inbox_uses_saved_title_for_automatic_name_and_preserves_explicit_rename(long revision, string expected)
    {
        var id = Guid.NewGuid();
        var contact = new GoalContact(id, "same-exact-conversation", revision == 0 ? Instructions : "My customer team", "customers", null, "Paused", revision)
            { Blocker = "Reconnect CRM before continuing." };
        var mailbox = new Mailbox(contact);
        var lookups = 0;
        var page = Render<GoalInboxPanel>(p => p.Add(x => x.Mailbox, mailbox).Add(x => x.InitialGoalId, id).Add(x => x.Poll, false)
            .Add(x => x.ReadConversationTitle, (string conversation, CancellationToken ct) =>
            { Assert.Equal(contact.ConversationId, conversation); Interlocked.Increment(ref lookups); return Task.FromResult<string?>("Find my next customers"); }));
        page.WaitForAssertion(() => Assert.Equal(expected, page.Find(".sc-goals__header h2").TextContent));
        Assert.Equal(expected, page.Find(".sc-goals__contact strong").TextContent);
        Assert.Contains("Reconnect CRM before continuing.", page.Markup);
        Assert.DoesNotContain("PRIVATE INTERNAL", page.Find(".sc-goals__header").TextContent);
        if (revision == 0)
        {
            Assert.True(lookups > 0);
            var details = page.FindAll("details").Single(d => d.QuerySelector("summary")?.TextContent == "Saved agent name");
            Assert.False(details.HasAttribute("open")); Assert.Contains(Instructions, details.TextContent);
        }
        else Assert.Equal(0, lookups);
        Assert.Equal(0, mailbox.Writes);
    }

    [Fact]
    public void Display_summary_bounds_graphemes_and_redacts_private_query_without_changing_source()
    {
        var original = "Build https://example.com/?token=PRIVATE " + new string('a', 160) + "\nDo not show these runtime instructions as a title";
        var result = GoalDisplayText.Title(original);
        Assert.True(result.Length <= 89);
        Assert.DoesNotContain("PRIVATE", result);
        Assert.DoesNotContain("runtime", result);
        Assert.Contains("token=PRIVATE", original);
        var emoji = string.Concat(Enumerable.Repeat("👨‍👩‍👧‍👦", 4));
        Assert.Equal("👨‍👩‍👧‍👦👨‍👩‍👧‍👦…", GoalDisplayText.Preview(emoji, 2));
    }

    private static GoalProgressData Data(Guid id, string objective)
        => new(id, "exact-saved-conversation", objective, "Paused", 1, [], 0, 0, 0, false, [], 0, 0, 0, false, [], [], null);
    private sealed class Reader(GoalProgressData data) : ICodingGoalProgressReader
    {
        public Task<GoalProgressData?> ReadAsync(Guid goalId, int resultOffset = 0, int activityOffset = 0, CancellationToken ct = default)
            => Task.FromResult<GoalProgressData?>(data);
    }
    private sealed class Mailbox(GoalContact contact) : IGoalMailbox
    {
        public int Writes;
        public Task<GoalMailboxIdentity> GetIdentityAsync(CancellationToken ct = default) => Task.FromResult(new GoalMailboxIdentity("test", "test"));
        public Task<IReadOnlyList<GoalContact>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<GoalContact>>([contact]);
        public Task<GoalMessageThread> ReadAsync(Guid id, long afterSequence = 0, int take = 200, CancellationToken ct = default)
            => Task.FromResult(new GoalMessageThread(contact, [], [], 0, false));
        public Task<GoalContact> RenameAsync(Guid id, string name, string handle, long expectedRevision, CancellationToken ct = default) { Writes++; throw new NotSupportedException(); }
        public Task<GoalInboxMessage> SendAsync(Guid id, GoalMessageCommand command, CancellationToken ct = default) { Writes++; throw new NotSupportedException(); }
        public Task<GoalDelivery?> BeginDeliveryAsync(Guid id, string conversation, string worker, int maxCharacters = 16000, CancellationToken ct = default) { Writes++; throw new NotSupportedException(); }
        public Task RecordDeliveryAsync(string id, GoalDeliveryState state, string? detail = null, CancellationToken ct = default) { Writes++; throw new NotSupportedException(); }
        public Task<GoalReply> ReplyAsync(Guid id, string conversation, string delivery, string message, string text, GoalDeliveryState state, CancellationToken ct = default) { Writes++; throw new NotSupportedException(); }
    }
}
