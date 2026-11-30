using SwarmCore.Abstractions.Computer;

namespace SwarmCore.Coding.Computer;

/// <summary>The kinds of input event the Mac driver posts; the accounting decides which of them count for each action type.</summary>
public enum MacInputEvent
{
    /// <summary>A pointer move, including the dragged moves of a <c>drag</c>.</summary>
    Move,
    /// <summary>A mouse-button or key press.</summary>
    Press,
    /// <summary>A mouse-button or key release.</summary>
    Release,
    /// <summary>A scroll-wheel event.</summary>
    Scroll,
}

/// <summary>
/// Exact accounting of the input the Mac driver has posted for one action, so a guard that fails part-way can report
/// how much reached the surface instead of leaving the outcome uncertain. <see cref="Begin"/> fixes the action's total
/// and unit; the driver calls <see cref="Posted"/> after every successful <c>CGEvent.Post</c>; <see cref="Snapshot"/>
/// is the immutable <see cref="ComputerActionProgress"/> for the failure envelope.
/// <list type="bullet">
/// <item><c>type</c>: unit <c>characters</c>, total = runes of the text. A character counts once both its press and
/// release were posted; a press without its release yet is still counted by <see cref="Snapshot"/>, because the driver
/// posts the release in a <c>finally</c>.</item>
/// <item><c>keypress</c>: unit <c>keys</c>, total = keys in the chord; a key counts once its press was posted (the
/// releases happen in a <c>finally</c>, in reverse order, and are not counted).</item>
/// <item><c>click</c>/<c>double_click</c>: unit <c>events</c>, total = 1 move + press and release per click.</item>
/// <item><c>drag</c>: unit <c>events</c>, total = move, press, one dragged move per further path point, release. Posted
/// counts the move, the press and the dragged moves already posted; its release at the last reached point follows in the
/// <c>finally</c> and is not in Posted.</item>
/// <item><c>scroll</c>: unit <c>events</c>, total = move + scroll. <c>move</c>: one event.</item>
/// <item><c>wait</c>/<c>screenshot</c>: total 0; nothing is posted.</item>
/// </list>
/// A snapshot a failing guard takes is the prefix of that nominal sequence posted so far; no post was in flight; afterwards the host only released the mouse button or keys that input still held (a drag's button at the last point it reached, a keypress's pressed keys in reverse order) and posted nothing else. Those
/// releases advance only the live count, never a snapshot already taken. Events that do not belong to the action's type
/// are ignored; the count is never clamped, so a driver that posts more than its total shows <c>Posted &gt; Total</c> and
/// the inspector declines the envelope rather than trusting it.
/// </summary>
public sealed class MacInputProgress
{
    private int posted;
    private bool pendingPress;

    private MacInputProgress(string type, int total, string unit) { Type = type; Total = total; Unit = unit; }

    public string Type { get; }
    public int Total { get; }
    public string Unit { get; }

    /// <summary>True once any event of the action was posted, a <c>type</c> press without its release included.</summary>
    public bool HasPosted => posted > 0 || pendingPress;

    public static MacInputProgress Begin(ComputerAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action.Type switch
        {
            "type" => new(action.Type, RuneCount(action.Text), "characters"),
            "keypress" => new(action.Type, action.Keys.Count, "keys"),
            "click" => new(action.Type, 1 + 2 * 1, "events"),
            "double_click" => new(action.Type, 1 + 2 * 2, "events"),
            "drag" => new(action.Type, 1 + 1 + Math.Max(0, action.Path.Count - 1) + 1, "events"),
            "scroll" => new(action.Type, 2, "events"),
            "move" => new(action.Type, 1, "events"),
            _ => new(action.Type, 0, "events"),
        };
    }

    /// <summary>Records one event the driver has posted; call it only after <c>CGEvent.Post</c> returned.</summary>
    public void Posted(MacInputEvent kind)
    {
        switch (Type)
        {
            case "type":
                if (kind == MacInputEvent.Press) pendingPress = true;
                else if (kind == MacInputEvent.Release && pendingPress) { pendingPress = false; posted++; }
                break;
            case "keypress":
                if (kind == MacInputEvent.Press) posted++;
                break;
            case "click" or "double_click" or "drag":
                if (kind is MacInputEvent.Move or MacInputEvent.Press or MacInputEvent.Release) posted++;
                break;
            case "scroll":
                if (kind is MacInputEvent.Move or MacInputEvent.Scroll) posted++;
                break;
            case "move":
                if (kind == MacInputEvent.Move) posted++;
                break;
        }
    }

    /// <summary>The progress as of now; later posts do not change a snapshot already taken.</summary>
    public ComputerActionProgress Snapshot() => new(Type, posted + (pendingPress ? 1 : 0), Total, Unit);

    private static int RuneCount(string? text)
    {
        var count = 0;
        foreach (var _ in (text ?? "").EnumerateRunes()) count++;
        return count;
    }
}
