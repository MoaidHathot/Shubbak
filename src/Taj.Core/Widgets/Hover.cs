using Shubbak.Core.Rendering;
using Shubbak.Ui.Layout;

namespace Taj.Core.Widgets;

/// <summary>How a pill looks under the pointer: the one rule every clickable widget shares.</summary>
/// <remarks>
/// Five widgets each carried their own copy of this, and a sixth kind of background -
/// a gradient - would have had to be taught to all five. A gradient pill hovered by a
/// copy that only knew colours kept its gradient and lightened a colour nobody drew,
/// so the hover did nothing at all.
/// </remarks>
internal static class Hover
{
    /// <summary>The faint white pill a widget with no background of its own gains under the pointer.</summary>
    public static Colour Faint => new(0xFF, 0xFF, 0xFF, 0x1A);

    /// <summary>
    /// The style with its background as hovered: the hover background written for the
    /// widget, if there is one; its own background lightened by a fifth, if it has one;
    /// and otherwise the faint pill.
    /// </summary>
    public static VisualStyle Fill(VisualStyle style, VisualStyle? written) =>
        written is { } hover && hover.HasBackground
            ? style with { Background = hover.Background, Gradient = hover.Gradient }
            : style.HasBackground
                ? style.WithBackgroundTowards(Colour.White, 0.2)
                : style with { Background = Faint, Gradient = null };
}
