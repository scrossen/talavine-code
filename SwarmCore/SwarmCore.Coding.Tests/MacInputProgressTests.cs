using SwarmCore.Abstractions.Computer;
using SwarmCore.Coding.Computer;

namespace SwarmCore.Coding.Tests;

/// <summary>
/// The Mac driver's exact accounting of posted input: the totals it announces per action type and the events that
/// advance them. The driver records a post only after CGEvent.Post returned, so these counts are what reached the
/// HID tap, and the snapshot is what a guard failure part-way through an action reports as PartialAction.
/// </summary>
public sealed class MacInputProgressTests
{
    [Theory]
    [InlineData("type", 121, "characters")]
    [InlineData("keypress", 2, "keys")]
    [InlineData("click", 3, "events")]
    [InlineData("double_click", 5, "events")]
    [InlineData("drag", 5, "events")]
    [InlineData("scroll", 2, "events")]
    [InlineData("move", 1, "events")]
    [InlineData("wait", 0, "events")]
    [InlineData("screenshot", 0, "events")]
    public void Totals_and_units_follow_the_drivers_event_sequence_per_action_type(string type, int total, string unit)
    {
        var action = new ComputerAction(type)
        {
            Text = new string('x', 121), Keys = ["CMD", "A"], X = 1, Y = 1,
            Path = [new(0, 0), new(1, 1), new(2, 2)], // drag: move, press, 2 dragged moves, release = 5
        };
        var progress = MacInputProgress.Begin(action);
        Assert.Equal((type, total, unit), (progress.Type, progress.Total, progress.Unit));
        Assert.False(progress.HasPosted);
        Assert.Equal(new ComputerActionProgress(type, 0, total, unit), progress.Snapshot());
    }

    [Fact]
    public void Type_counts_runes_not_utf16_code_units_and_pairs_press_with_release()
    {
        // "a😀b" is 4 UTF-16 code units but 3 runes; the driver posts one press/release pair per rune.
        var progress = MacInputProgress.Begin(new ComputerAction("type") { Text = "a😀b" });
        Assert.Equal(3, progress.Total);
        progress.Posted(MacInputEvent.Press);
        // A press without its release is still counted: the driver posts the release in a finally.
        Assert.True(progress.HasPosted);
        Assert.Equal(1, progress.Snapshot().Posted);
        progress.Posted(MacInputEvent.Release);
        Assert.Equal(1, progress.Snapshot().Posted);
        progress.Posted(MacInputEvent.Press); progress.Posted(MacInputEvent.Release);
        Assert.Equal(new ComputerActionProgress("type", 2, 3, "characters"), progress.Snapshot());
        // A release with no pending press (never happens in the driver) counts nothing; pointer events never count for type.
        progress.Posted(MacInputEvent.Release); progress.Posted(MacInputEvent.Move); progress.Posted(MacInputEvent.Scroll);
        Assert.Equal(2, progress.Snapshot().Posted);
        Assert.Equal(0, MacInputProgress.Begin(new ComputerAction("type")).Total);
    }

    [Fact]
    public void Keypress_counts_each_press_and_ignores_the_releases_posted_in_finally()
    {
        var progress = MacInputProgress.Begin(new ComputerAction("keypress") { Keys = ["CMD", "SHIFT", "A"] });
        Assert.Equal(3, progress.Total);
        progress.Posted(MacInputEvent.Press);
        Assert.Equal(1, progress.Snapshot().Posted);
        progress.Posted(MacInputEvent.Press);
        // Interrupted here: the finally releases the two held keys, which changes nothing about how many were pressed.
        progress.Posted(MacInputEvent.Release); progress.Posted(MacInputEvent.Release);
        Assert.Equal(new ComputerActionProgress("keypress", 2, 3, "keys"), progress.Snapshot());
    }

    [Fact]
    public void Click_counts_move_press_and_release_in_order()
    {
        var progress = MacInputProgress.Begin(new ComputerAction("click") { X = 10, Y = 10 });
        progress.Posted(MacInputEvent.Move);
        Assert.Equal(new ComputerActionProgress("click", 1, 3, "events"), progress.Snapshot());
        progress.Posted(MacInputEvent.Press); progress.Posted(MacInputEvent.Release);
        Assert.Equal(3, progress.Snapshot().Posted);
        var twice = MacInputProgress.Begin(new ComputerAction("double_click") { X = 10, Y = 10 });
        foreach (var kind in new[] { MacInputEvent.Move, MacInputEvent.Press, MacInputEvent.Release, MacInputEvent.Press, MacInputEvent.Release })
            twice.Posted(kind);
        Assert.Equal(new ComputerActionProgress("double_click", 5, 5, "events"), twice.Snapshot());
    }

    [Fact]
    public void Drag_counts_move_press_each_dragged_move_and_release()
    {
        var progress = MacInputProgress.Begin(new ComputerAction("drag") { Path = [new(0, 0), new(5, 5)] });
        Assert.Equal(4, progress.Total);
        progress.Posted(MacInputEvent.Move); progress.Posted(MacInputEvent.Press); progress.Posted(MacInputEvent.Move);
        Assert.Equal(3, progress.Snapshot().Posted);
        progress.Posted(MacInputEvent.Release);
        Assert.Equal(new ComputerActionProgress("drag", 4, 4, "events"), progress.Snapshot());
        // A one-point path still moves, presses and releases.
        Assert.Equal(3, MacInputProgress.Begin(new ComputerAction("drag") { Path = [new(0, 0)] }).Total);
    }

    [Fact]
    public void Drag_interrupted_mid_path_reports_the_prefix_posted_before_the_guard_failed()
    {
        // A three-point path: move, press, dragged move, dragged move, release = 5. The guard before the second dragged move
        // fails, so the snapshot holds move, press and one dragged move. The driver's finally then releases the button at the
        // last reached point; that release advances only the live count, never the snapshot already taken.
        var progress = MacInputProgress.Begin(new ComputerAction("drag") { Path = [new(0, 0), new(5, 5), new(9, 9)] });
        Assert.Equal(5, progress.Total);
        progress.Posted(MacInputEvent.Move); progress.Posted(MacInputEvent.Press); progress.Posted(MacInputEvent.Move);
        var interrupted = progress.Snapshot();
        Assert.Equal(new ComputerActionProgress("drag", 3, 5, "events"), interrupted);
        progress.Posted(MacInputEvent.Release);
        Assert.Equal(3, interrupted.Posted);
        Assert.Equal(4, progress.Snapshot().Posted);
    }

    [Fact]
    public void Keypress_interrupted_with_keys_held_reports_the_presses_and_the_finally_releases_change_nothing()
    {
        var progress = MacInputProgress.Begin(new ComputerAction("keypress") { Keys = ["CMD", "SHIFT", "A"] });
        progress.Posted(MacInputEvent.Press); progress.Posted(MacInputEvent.Press);
        var interrupted = progress.Snapshot();
        // The finally releases the two held keys in reverse order after the snapshot; presses alone count.
        progress.Posted(MacInputEvent.Release); progress.Posted(MacInputEvent.Release);
        Assert.Equal(new ComputerActionProgress("keypress", 2, 3, "keys"), interrupted);
        Assert.Equal(interrupted, progress.Snapshot());
    }

    [Fact]
    public void Scroll_counts_the_move_then_the_scroll_and_nothing_else()
    {
        var progress = MacInputProgress.Begin(new ComputerAction("scroll") { X = 1, Y = 1, ScrollY = 100 });
        progress.Posted(MacInputEvent.Move);
        Assert.Equal(1, progress.Snapshot().Posted);
        progress.Posted(MacInputEvent.Press); progress.Posted(MacInputEvent.Release);
        Assert.Equal(1, progress.Snapshot().Posted);
        progress.Posted(MacInputEvent.Scroll);
        Assert.Equal(new ComputerActionProgress("scroll", 2, 2, "events"), progress.Snapshot());
    }

    [Fact]
    public void Wait_and_screenshot_post_nothing_and_count_nothing()
    {
        foreach (var type in new[] { "wait", "screenshot" })
        {
            var progress = MacInputProgress.Begin(new ComputerAction(type));
            foreach (var kind in Enum.GetValues<MacInputEvent>()) progress.Posted(kind);
            Assert.False(progress.HasPosted);
            Assert.Equal(new ComputerActionProgress(type, 0, 0, "events"), progress.Snapshot());
        }
    }

    [Fact]
    public void Snapshots_are_immutable_and_overcounting_is_never_hidden()
    {
        var progress = MacInputProgress.Begin(new ComputerAction("keypress") { Keys = ["A"] });
        progress.Posted(MacInputEvent.Press);
        var snapshot = progress.Snapshot();
        progress.Posted(MacInputEvent.Press);
        Assert.Equal(1, snapshot.Posted);
        // A driver that posts more than it announced shows Posted > Total, which the inspector declines rather than trusts.
        Assert.Equal(new ComputerActionProgress("keypress", 2, 1, "keys"), progress.Snapshot());
        Assert.Throws<ArgumentNullException>(() => MacInputProgress.Begin(null!));
    }

    [Fact]
    public void The_interrupted_exception_carries_its_progress_and_stays_a_computer_operation_failure()
    {
        var progress = new ComputerActionProgress("type", 57, 121, "characters");
        var interrupted = new ComputerInputInterruptedException("Window focus or bounds changed; observe again.", progress);
        Assert.Same(progress, interrupted.Progress);
        Assert.IsAssignableFrom<ComputerOperationException>(interrupted);
        Assert.IsNotType<ComputerInputRefusedException>(interrupted);
        var inner = new ComputerOperationException("The macOS window server is unavailable.");
        var wrapped = new ComputerInputInterruptedException(inner.Message, progress, inner);
        Assert.Same(inner, wrapped.InnerException);
        Assert.Throws<ArgumentNullException>(() => new ComputerInputInterruptedException("x", null!));
    }
}
