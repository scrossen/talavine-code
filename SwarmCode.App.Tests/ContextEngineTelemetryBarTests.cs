using Bunit;
using SwarmCode.App.Components.Chat;
using SwarmCore.Coding.Context;

namespace SwarmCode.App.Tests;

public sealed class ContextEngineTelemetryBarTests : BunitContext
{
    [Fact]
    public void RendersLiveTelemetryPill_ExpandsSources_AndOpensFileChips()
    {
        var store = new CodingContextTelemetryStore();
        string? openedPath = null;

        var cut = Render<ContextEngineTelemetryBar>(parameters => parameters
            .Add(p => p.ConversationId, "sess-1")
            .Add(p => p.TelemetryStore, store)
            .Add(p => p.ContextEngineEnabled, true)
            .Add(p => p.OnOpenFile, path => openedPath = path));

        // Silent before first turn when enabled.
        Assert.Equal(string.Empty, cut.Markup.Trim());

        // Ignores updates for other conversations.
        store.Record(new CodingContextTurnTelemetry(
            "sess-other", DateTimeOffset.UtcNow, "injected", "code-or-file-anchor", 45, 180, 720, 2000, 1,
            [new CodingContextLaneSummary("markdown", "Docs", 1)],
            [new CodingContextSourceChip("markdown", "Docs", "docs/other.md", "docs/other.md", "Other", 5, "abc")]));
        Assert.Equal(string.Empty, cut.Markup.Trim());

        // Live update for this conversation renders collapsed summary pill immediately.
        store.Record(new CodingContextTurnTelemetry(
            "sess-1", DateTimeOffset.UtcNow, "injected", "code-or-file-anchor", 84.3, 340, 1360, 2000, 2,
            [
                new CodingContextLaneSummary("markdown", "Docs", 1),
                new CodingContextLaneSummary("code-symbol", "Symbols", 1)
            ],
            [
                new CodingContextSourceChip("markdown", "Docs", "docs/arch.md", "docs/arch.md", "Architecture overview", 21, "sha1"),
                new CodingContextSourceChip("code-symbol", "Symbols", "BillingService (src/BillingService.cs#L1-25)", "src/BillingService.cs", "public sealed class BillingService", 34, "sha2")
            ]));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Context Engine", cut.Markup);
            Assert.Contains("2 sources (1 Docs · 1 Symbols)", cut.Markup);
            Assert.Contains("340 tok", cut.Markup);
            Assert.Contains("84 ms", cut.Markup);
        });

        // Expand drawer and click a file-backed source chip.
        cut.Find("button.ctx-telemetry__pill").Click();
        Assert.Equal("true", cut.Find("button.ctx-telemetry__pill").GetAttribute("aria-expanded"));
        Assert.Contains("Architecture overview", cut.Markup);

        var fileButtons = cut.FindAll("button.ctx-telemetry__file-link");
        Assert.Equal(2, fileButtons.Count);
        fileButtons[1].Click();
        Assert.Equal("src/BillingService.cs", openedPath);
    }

    [Fact]
    public void RendersSkippedAndDisabledStatesClearly()
    {
        var store = new CodingContextTelemetryStore();
        store.Record(CodingContextTurnTelemetry.Skipped("sess-2", "skipped", "conversational-ack", 2000));

        var cut = Render<ContextEngineTelemetryBar>(parameters => parameters
            .Add(p => p.ConversationId, "sess-2")
            .Add(p => p.TelemetryStore, store)
            .Add(p => p.ContextEngineEnabled, true));

        Assert.Contains("Skipped (conversational reply) · 0 tok", cut.Markup);

        cut.Find("button.ctx-telemetry__pill").Click();
        Assert.Contains("zero extra tokens", cut.Markup);

        var offCut = Render<ContextEngineTelemetryBar>(parameters => parameters
            .Add(p => p.ConversationId, "sess-off")
            .Add(p => p.TelemetryStore, store)
            .Add(p => p.ContextEngineEnabled, false));

        Assert.Contains("Context Engine", offCut.Markup);
        Assert.Contains("Off", offCut.Markup);

        // Expanded Off panel must point to the real /settings/memory route.
        offCut.Find("button.ctx-telemetry__pill").Click();
        Assert.Equal("/settings/memory", offCut.Find("a").GetAttribute("href"));

        // Switching ConversationId must collapse an open drawer.
        offCut.Render(parameters => parameters
            .Add(p => p.ConversationId, "sess-other")
            .Add(p => p.TelemetryStore, store)
            .Add(p => p.ContextEngineEnabled, false));
        Assert.Equal("false", offCut.Find("button.ctx-telemetry__pill").GetAttribute("aria-expanded"));

        // Empty and audit-blocked states render clearly.
        store.Record(CodingContextTurnTelemetry.Skipped("sess-empty", "empty", "eligible", 2000, elapsedMs: 19.4));
        var emptyCut = Render<ContextEngineTelemetryBar>(parameters => parameters
            .Add(p => p.ConversationId, "sess-empty")
            .Add(p => p.TelemetryStore, store)
            .Add(p => p.ContextEngineEnabled, true));
        Assert.Contains("No matches · 19 ms", emptyCut.Markup);

        store.Record(CodingContextTurnTelemetry.Skipped("sess-blocked", "audit-blocked", "audit-blocked", 2000, elapsedMs: 12.0));
        var blockedCut = Render<ContextEngineTelemetryBar>(parameters => parameters
            .Add(p => p.ConversationId, "sess-blocked")
            .Add(p => p.TelemetryStore, store)
            .Add(p => p.ContextEngineEnabled, true));
        Assert.Contains("Withheld (grounding check)", blockedCut.Markup);
    }
}
