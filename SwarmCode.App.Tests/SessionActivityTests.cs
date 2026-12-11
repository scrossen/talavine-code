using Bunit;
using SwarmCode.App.Components.Chat;
using SwarmCore.Agent.Continual;
using SwarmCode.Hosting;
using SwarmCore.Coding.Planning;

namespace SwarmCode.App.Tests;

public sealed class SessionActivityTests : BunitContext
{
    private static readonly DateTimeOffset At = new(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);
    private static ContinualObjectiveSnapshot Goal(ContinualObjectiveStatus status) => new()
    {
        Id = Guid.NewGuid(), Surface = "coding-goal", PartitionKey = "test", ConversationId = "chat", ExecutorKey = "test",
        IdempotencyKey = "test", ObjectiveText = "Full objective stays out of the activity panel", ObjectiveSummary = "Test",
        Authority = ContinualObjectiveAuthority.UserRequested("test"), Status = status, LastProgressAtUtc = At,
    };

    [Theory]
    [InlineData(ContinualObjectiveStatus.Paused, "Paused")]
    [InlineData(ContinualObjectiveStatus.RetryScheduled, "Waiting to retry")]
    [InlineData(ContinualObjectiveStatus.AttentionRequired, "Needs attention")]
    [InlineData(ContinualObjectiveStatus.Uncertain, "Needs attention")]
    [InlineData(ContinualObjectiveStatus.WaitingForInput, "Needs your input")]
    public void Durable_state_wins_over_a_running_goal_loop(ContinualObjectiveStatus status, string expected)
    {
        var activity = SessionActivityView.Create(true, "Running", Goal(status), []);
        Assert.Equal(expected, activity.State);
        Assert.False(activity.Busy);
        Assert.DoesNotContain("Current action", activity.Action);
    }

    [Fact]
    public void Uncertain_reason_is_plain_and_full_diagnostics_are_folded()
    {
        var activity = SessionActivityView.Create(true, "Running", Goal(ContinualObjectiveStatus.Uncertain) with
        { LastFailure = new string('x', 5000), LastOutput = "Last verified file readback" }, []);
        var view = Render<SessionActivity>(p => p.Add(c => c.Activity, activity).Add(c => c.InboxUrl, "/goals/test"));
        Assert.Contains("Choose Resume", view.Find(".sess-current__reason").TextContent);
        Assert.Equal(5000, view.Find("details pre").TextContent.Length);
        Assert.False(view.Find("details").HasAttribute("open"));
        Assert.DoesNotContain("Full objective", view.Markup);
        Assert.Equal("/goals/test", view.Find("a").GetAttribute("href"));
    }

    [Fact]
    public void Stopped_work_keeps_complete_explanation_in_readable_details_with_a_real_next_action()
    {
        var text = "Technical saved receipt " + new string('x', 900) + " final recovery instructions";
        var activity = SessionActivityView.Create(false, "Incomplete", Goal(ContinualObjectiveStatus.Uncertain) with
        { LastOutput = text, LastFailure = "RetainedIntegrationReceipts missing" }, []);
        var view = Render<SessionActivity>(p => p.Add(c => c.Activity, activity).Add(c => c.ReviewUrl, "/goals/test/progress"));
        Assert.Equal(text, view.Find(".sess-current__update").TextContent.Replace(activity.UpdateLabel, "").Trim());
        Assert.False(view.Find(".sess-current__recorded").HasAttribute("open"));
        Assert.DoesNotContain("RetainedIntegrationReceipts", view.Find(".sess-current__reason").TextContent);
        Assert.Equal("/goals/test/progress", view.Find("a").GetAttribute("href"));
        Assert.Contains("Get help continuing", view.Find("a").TextContent);
    }

    [Fact]
    public void Resume_checks_show_plain_progress_and_keep_internal_diagnosis_in_details()
    {
        var goal = Goal(ContinualObjectiveStatus.InProgress);
        goal = goal with { Receipts = [new(goal.Id, 1, 1, "internal-call", "remote.write", ContinualToolReceiptState.Completed,
            ContinualSideEffectClass.ExternalSend, "{}", "Timed out", true, At, At.AddSeconds(1))], LastOutput = "cli_123 has no retained integration receipts" };
        var activity = SessionActivityView.Create(true, "Running", goal, []);
        var view = Render<SessionActivity>(p => p.Add(c => c.Activity, activity).Add(c => c.ReviewUrl, "/goals/test/progress"));
        Assert.True(activity.Busy);
        Assert.Equal("Checking earlier work", activity.State);
        Assert.Contains("No action is needed", view.Find(".sess-current__reason").TextContent);
        Assert.DoesNotContain("cli_123", view.Find(".sess-current__heading").TextContent);
        Assert.False(view.Find(".sess-current__recorded").HasAttribute("open"));
        Assert.Empty(view.FindAll("a"));
    }

    [Fact]
    public void Progress_links_and_steps_are_actionable_without_exposing_raw_markup()
    {
        var activity = SessionActivityView.Create(false, "Incomplete", Goal(ContinualObjectiveStatus.WaitingForInput) with
        { LastOutput = "Open the [sign-in page](https://example.test/login).\n\n1. Choose Email.\n2. Return here." }, []);
        var view = Render<SessionActivity>(p => p.Add(c => c.Activity, activity));
        Assert.Equal("https://example.test/login", view.Find(".sess-current__update a").GetAttribute("href"));
        Assert.Equal(2, view.FindAll(".sess-current__update ol li").Count);
        Assert.DoesNotContain("[sign-in page]", view.Markup);
    }

    [Fact]
    public void Current_action_and_recorded_update_do_not_invent_a_timestamp_or_reuse_old_pending_tools()
    {
        var old = new ToolCallEntry { ToolCallId = "old", ToolName = "old.action", AtUtc = At.UtcDateTime };
        var user = new UserEntry { Text = "New turn", AtUtc = At.AddMinutes(1).UtcDateTime };
        var empty = SessionActivityView.Create(true, "Running", null, [old, user]);
        Assert.Null(empty.RecordedAt);
        Assert.Equal("No progress update recorded yet.", empty.Update);
        Assert.DoesNotContain("old.action", empty.Action);
        var assistant = new AssistantEntry { AtUtc = At.AddMinutes(2).UtcDateTime };
        assistant.AppendText("Checking the saved changes.");
        var current = new ToolCallEntry { ToolCallId = "current", ToolName = "fs.read_file", AtUtc = At.AddMinutes(3).UtcDateTime };
        var activity = SessionActivityView.Create(true, "Running", null, [old, user, assistant, current]);
        Assert.Equal("Reading a saved file", activity.Action);
        Assert.Equal(assistant.AtUtc, activity.RecordedAt!.Value.UtcDateTime);
        Assert.Equal(assistant.Text, activity.Update);
    }

    [Fact]
    public void Retry_date_is_only_the_saved_schedule_and_pending_question_remains_visible()
    {
        var retry = At.AddMinutes(5);
        var waiting = SessionActivityView.Create(true, "Running", Goal(ContinualObjectiveStatus.RetryScheduled) with { NextAttemptAtUtc = retry }, []);
        Assert.Equal(retry, waiting.RetryAt);
        var question = new QuestionEntry { RequestId = "q", Question = "Which folder?" };
        var activity = SessionActivityView.Create(true, "Running", null, [question]);
        Assert.Equal("Needs your input", activity.State);
        Assert.Equal(question.Question, activity.Reason);
        Assert.False(activity.Busy);
    }

    [Theory]
    [InlineData(ContinualObjectiveStatus.Completed)]
    [InlineData(ContinualObjectiveStatus.Cancelled)]
    public void An_ordinary_turn_does_not_inherit_a_previous_goals_terminal_status(ContinualObjectiveStatus status)
    {
        var activity = SessionActivityView.Create(true, "Running", Goal(status), [], useGoalState: false);
        Assert.Equal("Working", activity.State);
        Assert.True(activity.Busy);
    }

    [Fact]
    public void Header_waiting_label_does_not_weaken_running_fork_guard()
    {
        var view = Render<SessionHeader>(p => p.Add(c => c.IsRunning, true).Add(c => c.DisplayStatus, "Waiting to retry")
            .Add(c => c.ActiveAgents, 1).Add(c => c.WaitingAgents, 2));
        Assert.Equal("Waiting to retry", view.Find("[role=status]").TextContent);
        Assert.True(view.FindAll("button").Single(b => b.TextContent == "Fork conversation").HasAttribute("disabled"));
        Assert.Contains("1 agent working", view.Markup);
        Assert.Contains("2 agents waiting", view.Markup);
    }

    [Fact]
    public void An_accepted_continuation_does_not_hide_a_still_running_batch()
    {
        var tool = new ToolCallEntry { ToolCallId = "active", ToolName = "fs.read_file", AtUtc = At.AddMinutes(1).UtcDateTime };
        var correction = new UserEntry { Text = "A new inbox message", IsContinuation = true, AtUtc = At.AddMinutes(2).UtcDateTime };
        var activity = SessionActivityView.Create(true, "Running", null,
            [new UserEntry { Text = "Start", AtUtc = At.UtcDateTime }, tool, correction], phase: "working", jobStartedUtc: At.UtcDateTime);
        Assert.Equal("Reading a saved file", activity.Action);
        Assert.Equal(tool.AtUtc, activity.ActionStartedAt!.Value.UtcDateTime);
    }

    [Fact]
    public void A_previous_job_tool_is_not_presented_as_current_after_resume()
    {
        var old = new ToolCallEntry { ToolCallId = "stale", ToolName = "old.action", AtUtc = At.UtcDateTime };
        var activity = SessionActivityView.Create(true, "Running", Goal(ContinualObjectiveStatus.InProgress) with { LastOutput = "An earlier result" },
            [old], phase: "working", jobStartedUtc: At.AddMinutes(1).UtcDateTime);
        Assert.Equal("No current action reported yet.", activity.Action);
        Assert.Equal("Previous saved result", activity.UpdateLabel);
        Assert.Equal("An earlier result", activity.Update);
        Assert.Null(activity.RecordedAt);
        Assert.Null(activity.ActionStartedAt);
    }

    [Fact]
    public void Plan_content_is_labelled_recorded_and_only_current_job_plan_can_supply_action()
    {
        var plan = new ConversationPlan([new("Inspect files", PlanItemStatus.Completed), new("Repair the Windows build", PlanItemStatus.InProgress)], At.UtcDateTime);
        var current = SessionActivityView.Create(true, "Running", null, [], localStatus: "Working", phase: "working", plan: plan, jobStartedUtc: At.UtcDateTime);
        Assert.Equal("Recorded plan · 1/2 marked done: Repair the Windows build", current.Action);
        Assert.Null(current.PlanStep); // the same plan step is not repeated below the heading
        Assert.Equal(At, current.PlanRecordedAt);
        var previous = SessionActivityView.Create(true, "Running", null, [], phase: "working", plan: plan, jobStartedUtc: At.AddMinutes(1).UtcDateTime);
        Assert.Equal("No current action reported yet.", previous.Action);
        Assert.StartsWith("Saved plan", previous.PlanStep);
        Assert.Null(previous.RetryAt);
    }

    [Fact]
    public void Streaming_commentary_preview_shows_new_tail_and_honest_entry_start_time()
    {
        var assistant = new AssistantEntry { AtUtc = At.UtcDateTime };
        var text = new string('x', 350) + " Now checking the new patch.";
        assistant.AppendText(text);
        var activity = SessionActivityView.Create(true, "Running", null, [assistant], phase: "working");
        Assert.Equal("Receiving agent commentary", activity.Action);
        Assert.Equal("Live commentary", activity.UpdateLabel);
        Assert.Equal("Commentary began", activity.RecordedAtLabel);
        Assert.EndsWith("Now checking the new patch.", activity.Update);
        Assert.StartsWith("…", activity.Update);
        Assert.Equal(At, activity.RecordedAt);
        Assert.Equal(text, assistant.Text); // preview never changes the transcript
    }

    [Fact]
    public void Generic_phase_is_not_repeated_but_real_runtime_wait_stays_visible()
    {
        var empty = SessionActivityView.Create(true, "Running", null, [], localStatus: "Working", phase: "working");
        var view = Render<SessionActivity>(p => p.Add(c => c.Activity, empty));
        Assert.DoesNotContain("WorkingWorking", view.Find(".sess-current__heading").TextContent.Replace(" ", ""));
        var queued = SessionActivityView.Create(true, "Running", null, [], localStatus: "Waiting for the local model slot", phase: "working");
        Assert.Equal("Waiting for the local model slot", queued.Action);
    }

    [Fact]
    public void Live_progress_card_renders_steps_telemetry_and_clickable_files_and_collapses_interactively()
    {
        var plan = new ConversationPlan(
        [
            new("Audit MCP surfaces against Talavine features", PlanItemStatus.Completed),
            new("Fix MCP startup DI and loopback test bugs", PlanItemStatus.Completed),
            new("Add Today, Signals, and Memory tools", PlanItemStatus.InProgress),
            new("Update MCP docs and run full test verification", PlanItemStatus.Pending),
        ], At.UtcDateTime);
        var files = new SwarmCore.Coding.Files.LiveFileChange[]
        {
            new("Talavine.McpServer/CalendarTools.cs", SwarmCore.Coding.Files.LiveFileChangeKind.Created, At.UtcDateTime),
            new("Talavine.McpServer/MeetingTools.cs", SwarmCore.Coding.Files.LiveFileChangeKind.Created, At.UtcDateTime),
            new("Talavine.McpServer/MatterTools.cs", SwarmCore.Coding.Files.LiveFileChangeKind.Updated, At.UtcDateTime),
        };
        var activity = SessionActivityView.Create(true, "Running", null, [], phase: "working", plan: plan, jobStartedUtc: At.UtcDateTime, focus: "Adding briefing tools");
        Assert.Equal("Adding briefing tools", activity.Action);

        string? openedFile = null;
        var openedChanges = false;
        var view = Render<SessionActivity>(p => p
            .Add(c => c.Activity, activity)
            .Add(c => c.Plan, plan)
            .Add(c => c.LiveFiles, files)
            .Add(c => c.CompletedTools, 222)
            .Add(c => c.ModelName, "gemini-4-neon-high")
            .Add(c => c.ReportedCostUsd, 0m)
            .Add(c => c.Elapsed, TimeSpan.FromMinutes(15))
            .Add(c => c.OnOpenFile, Microsoft.AspNetCore.Components.EventCallback.Factory.Create<string>(this, path => openedFile = path))
            .Add(c => c.OnOpenChanges, Microsoft.AspNetCore.Components.EventCallback.Factory.Create(this, () => openedChanges = true)));

        var telemetry = view.Find(".sess-current__telemetry").TextContent;
        Assert.Contains("2 of 4 steps done", telemetry);
        Assert.Contains("Step 222", telemetry);
        Assert.Contains("gemini-4-neon-high", telemetry);
        Assert.Contains("$0.00", telemetry);
        Assert.Contains("15m 0s", telemetry);

        var renderedSteps = view.FindAll(".sess-current__step");
        Assert.Equal(4, renderedSteps.Count);
        Assert.Contains("done", renderedSteps[0].TextContent);
        Assert.Contains("in progress", renderedSteps[2].TextContent);
        Assert.Contains("pending", renderedSteps[3].TextContent);

        Assert.Contains("New (2):", view.Markup);
        Assert.Contains("Updated (1):", view.Markup);

        view.FindAll("button.sess-current__file").Single(b => b.TextContent == "CalendarTools.cs").Click();
        Assert.Equal("Talavine.McpServer/CalendarTools.cs", openedFile);

        view.Find("button.sess-current__link-btn").Click();
        Assert.True(openedChanges);

        // Collapsing steps hides the checklist interactively and clicking again restores it.
        view.Find("button.sess-current__toggle").Click();
        Assert.Empty(view.FindAll(".sess-current__step"));
        view.Find("button.sess-current__toggle").Click();
        Assert.Equal(4, view.FindAll(".sess-current__step").Count);
    }

    [Fact]
    public void Session_header_explains_temporary_chat_in_menu_and_shows_badge_only_when_active()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var toggled = false;
        var projectOpened = false;
        var view = Render<SessionHeader>(p => p
            .Add(c => c.Title, "New session")
            .Add(c => c.RepositoryName, "SwarmMarshal")
            .Add(c => c.Lane, "gemini-cli")
            .Add(c => c.ShowTemporaryControl, true)
            .Add(c => c.Temporary, false)
            .Add(c => c.CanShowProjectCommands, true)
            .Add(c => c.OnOpenProjectCommands, () => { projectOpened = true; })
            .Add(c => c.OnToggleTemporary, (Microsoft.AspNetCore.Components.ChangeEventArgs _) => { toggled = true; }));

        Assert.Empty(view.FindAll(".sess-chip--warn"));
        Assert.Contains("Temporary chat", view.Find(".sess-menu__list").TextContent);
        Assert.Contains("Memory off", view.Find(".sess-menu__list").TextContent);

        view.Find(".sess-menu__list input[type=checkbox]").Change(true);
        Assert.True(toggled);

        view.FindAll(".sess-menu__item").Single(b => b.TextContent.Trim() == "Build / Run / Test").Click();
        Assert.True(projectOpened);

        view.Render(p => p.Add(c => c.Temporary, true));
        Assert.Contains("Temporary · memory off", view.Find(".sess-chip--warn").TextContent);
    }

    [Fact]
    public void Inline_activity_card_stays_expanded_while_busy_compacts_when_finished_and_reexpands_on_click()
    {
        var plan = new ConversationPlan(
        [
            new("Review UI", PlanItemStatus.Completed),
            new("Verify build", PlanItemStatus.InProgress),
        ], At.UtcDateTime);
        var files = new SwarmCore.Coding.Files.LiveFileChange[]
        {
            new("SwarmCode.App/Components/Pages/Session.razor", SwarmCore.Coding.Files.LiveFileChangeKind.Updated, At.UtcDateTime),
        };
        var busy = SessionActivityView.Create(true, "Running", null, [], phase: "working", plan: plan, jobStartedUtc: At.UtcDateTime);
        var done = SessionActivityView.Create(false, "Completed", null, [], plan: plan, jobStartedUtc: At.UtcDateTime);

        var view = Render<SessionActivity>(p => p
            .Add(c => c.Inline, true)
            .Add(c => c.ShowUpdatePreview, false)
            .Add(c => c.Activity, busy)
            .Add(c => c.Plan, plan)
            .Add(c => c.LiveFiles, files));

        Assert.Contains("sess-current--inline", view.Find("section").ClassList);
        Assert.Equal(2, view.FindAll(".sess-current__step").Count);
        Assert.Contains("Hide details", view.Find("button.sess-current__collapse").TextContent);

        // When the turn finishes, the inline card compacts automatically into a tidy summary line.
        view.Render(p => p.Add(c => c.Activity, done));
        Assert.Contains("sess-current--collapsed", view.Find("section").ClassList);
        Assert.Empty(view.FindAll(".sess-current__step"));
        Assert.Contains("1 file changed", view.Find(".sess-current__telemetry").TextContent);
        Assert.Empty(view.FindAll(".sess-current__update"));

        // Clicking Show details expands the steps and changed files back on demand.
        view.Find("button.sess-current__collapse").Click();
        Assert.Equal(2, view.FindAll(".sess-current__step").Count);
        Assert.Single(view.FindAll("button.sess-current__file"));
    }

    [Fact]
    public void Independent_review_phase_shows_reviewing_state_instead_of_generic_local_model_working()
    {
        var plan = new ConversationPlan(
        [
            new("Add splitter logic", PlanItemStatus.Completed),
            new("Wire layout", PlanItemStatus.Completed),
            new("Verify tests", PlanItemStatus.Completed),
        ], At.UtcDateTime);

        var reviewing = SessionActivityView.Create(
            running: true,
            jobState: "Running",
            goal: null,
            entries: [],
            localStatus: "Using local model",
            phase: "Reviewing with Ollama/Qwen3.8-27B",
            useGoalState: false,
            plan: plan,
            jobStartedUtc: At.UtcDateTime);

        Assert.Equal("Reviewing", reviewing.State);
        Assert.True(reviewing.Busy);
        Assert.Equal("with Ollama/Qwen3.8-27B", reviewing.Action);

        var view = Render<SessionActivity>(p => p
            .Add(c => c.Activity, reviewing)
            .Add(c => c.Plan, plan)
            .Add(c => c.ModelName, "Ollama/Qwen3.8-27B"));
        Assert.Contains("3 of 3 work steps done", view.Find(".sess-current__telemetry").TextContent);
        Assert.Contains("Ollama/Qwen3.8-27B", view.Find(".sess-current__telemetry").TextContent);

        var activeTool = new ToolCallEntry { ToolCallId = "diff", ToolName = "git.diff", AtUtc = At.AddSeconds(5).UtcDateTime };
        var reviewingDiff = SessionActivityView.Create(
            running: true,
            jobState: "Running",
            goal: null,
            entries: [activeTool],
            localStatus: "Using local model",
            phase: "Reviewing with Ollama/Qwen3.8-27B",
            useGoalState: false,
            plan: plan,
            jobStartedUtc: At.UtcDateTime);
        Assert.Equal("Reviewing", reviewingDiff.State);
        Assert.Equal("Inspecting git diff · with Ollama/Qwen3.8-27B", reviewingDiff.Action);

        var waitingSlot = SessionActivityView.Create(
            running: true,
            jobState: "Running",
            goal: null,
            entries: [],
            localStatus: "Waiting for the local model slot",
            phase: "Reviewing with Ollama/Qwen3.8-27B",
            useGoalState: false,
            plan: plan,
            jobStartedUtc: At.UtcDateTime);
        Assert.Equal("with Ollama/Qwen3.8-27B (Waiting for the local model slot)", waitingSlot.Action);
    }

    [Fact]
    public void Live_heartbeat_renders_while_busy_and_falls_back_during_quiet_periods()
    {
        var checkedAt = At.AddMinutes(3).UtcDateTime;
        var withSubprocess = SessionActivityView.Create(
            running: true,
            jobState: "Running",
            goal: null,
            entries: [new ToolCallEntry { ToolCallId = "cmd-1", ToolName = "run_command", AtUtc = At.UtcDateTime }],
            phase: "working",
            useGoalState: false,
            jobStartedUtc: At.UtcDateTime,
            heartbeat: "Still working · running notarytool submit (2m 34s) — process alive",
            heartbeatAtUtc: checkedAt);

        Assert.Equal("Running a command", withSubprocess.Action);
        Assert.Equal("Still working · running notarytool submit (2m 34s) — process alive", withSubprocess.Heartbeat);

        var view = Render<SessionActivity>(p => p
            .Add(c => c.Inline, true)
            .Add(c => c.Activity, withSubprocess)
            .Add(c => c.Elapsed, TimeSpan.FromMinutes(10)));

        var heartbeatEl = view.Find("[data-testid=session-heartbeat]");
        Assert.Contains("Heartbeat", heartbeatEl.TextContent);
        Assert.Contains("running notarytool submit (2m 34s)", heartbeatEl.TextContent);
        Assert.Contains("checked", heartbeatEl.TextContent);
        Assert.Contains("10m 0s", view.Find(".sess-current__telemetry").TextContent);

        // Quiet-period fallback when no native process monitor heartbeat has arrived yet (e.g. API/engine turn).
        var fallback = SessionActivityView.Create(
            running: true,
            jobState: "Running",
            goal: null,
            entries: [],
            phase: "working",
            useGoalState: false,
            jobStartedUtc: At.UtcDateTime,
            lastProgressEventUtc: At.UtcDateTime,
            nowUtc: At.AddSeconds(45).UtcDateTime);

        Assert.NotNull(fallback.Heartbeat);
        Assert.Contains("45s since last update", fallback.Heartbeat);

        // Completed runs never show a live heartbeat strip.
        var finished = SessionActivityView.Create(
            running: false,
            jobState: "Completed",
            goal: null,
            entries: [],
            useGoalState: false,
            heartbeat: "Still working · stale",
            heartbeatAtUtc: checkedAt);
        Assert.Null(finished.Heartbeat);
    }

    [Fact]
    public void Completed_plan_from_earlier_prompt_is_hidden_during_a_new_running_prompt()
    {
        var completedEarlier = new ConversationPlan(
        [
            new("Audit code", PlanItemStatus.Completed),
            new("Run tests", PlanItemStatus.Completed),
        ], At.UtcDateTime);
        var newPromptStarted = At.AddMinutes(5).UtcDateTime;

        // Running new prompt hides the already-completed board from the previous prompt.
        var hidden = completedEarlier.ForDisplay(isRunning: true, jobStartedUtc: newPromptStarted, isAssistanceStage: false);
        Assert.Equal(0, hidden.Total);

        // Same-turn completed plan (UpdatedUtc >= jobStartedUtc) and review/assistance stage remain visible.
        Assert.Equal(2, completedEarlier.ForDisplay(isRunning: true, jobStartedUtc: At.UtcDateTime, isAssistanceStage: false).Total);
        Assert.Equal(2, completedEarlier.ForDisplay(isRunning: true, jobStartedUtc: newPromptStarted, isAssistanceStage: true).Total);

        // Unfinished plan from earlier prompt remains visible.
        var unfinished = new ConversationPlan(
        [
            new("Audit code", PlanItemStatus.Completed),
            new("Run tests", PlanItemStatus.Pending),
        ], At.UtcDateTime);
        Assert.Equal(2, unfinished.ForDisplay(isRunning: true, jobStartedUtc: newPromptStarted, isAssistanceStage: false).Total);

        // Rendering SessionActivity with the filtered empty plan omits the stale steps board and progress bar.
        var activity = SessionActivityView.Create(true, "Running", null, [], phase: "working", plan: hidden, jobStartedUtc: newPromptStarted);
        var view = Render<SessionActivity>(p => p
            .Add(c => c.Inline, true)
            .Add(c => c.ShowUpdatePreview, false)
            .Add(c => c.Activity, activity)
            .Add(c => c.Plan, hidden));
        Assert.Empty(view.FindAll(".sess-current__step"));
        Assert.Empty(view.FindAll(".sess-current__steps-summary"));
    }
}
