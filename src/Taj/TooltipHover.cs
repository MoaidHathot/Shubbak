using Shubbak.Ui.Layout;

namespace Taj;

internal enum TooltipChange { None, Wait, Show, Hide }

/// <summary>One hover per bar. The window supplies the timer and the actual popup.</summary>
internal sealed class TooltipHover
{
    private VisualNode? _target;
    private bool _waiting;

    public string? ShownText { get; private set; }

    public TooltipChange PointAt(VisualNode? target, bool rebuilt = false)
    {
        VisualNode? previous = _target;
        if (ReferenceEquals(previous, target)) return TooltipChange.None;
        _target = target;
        if (target is null) return Dismiss();

        // A clock can rebuild the tree faster than the hover delay. Keep the wait
        // (or the open tip) across a rebuild, but not across two adjacent widgets
        // both called "text" in the same tree. The caller hit-tests the new tree.
        if (rebuilt && previous?.Id == target.Id)
        {
            if (ShownText is null || ShownText == target.Tooltip) return TooltipChange.None;
            ShownText = target.Tooltip;
            return TooltipChange.Show;
        }

        ShownText = null;
        _waiting = true;
        return TooltipChange.Wait;
    }

    public TooltipChange Elapsed()
    {
        if (!_waiting) return TooltipChange.None;
        _waiting = false;
        ShownText = _target?.Tooltip;
        return TooltipChange.Show;
    }

    /// <summary>Keep the target so a click followed by a redraw does not reopen the tip.</summary>
    public TooltipChange Dismiss()
    {
        if (!_waiting && ShownText is null) return TooltipChange.None;
        _waiting = false;
        ShownText = null;
        return TooltipChange.Hide;
    }
}
