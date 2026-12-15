using Shubbak.Core.Geometry;
using Shubbak.Core.Rendering;

namespace Shubbak.Ui.Rendering;

/// <summary>
/// Fills and strokes with a colour that changes across the shape.
/// </summary>
/// <remarks>
/// A capability beside <see cref="IRenderer"/>, for the reason pictures and lines are:
/// every member on that interface is one every renderer must implement. The painter
/// draws a gradient through this when the renderer offers it, and the gradient's
/// average through <see cref="IRenderer.FillRectangle"/> when it does not - a plain
/// pill rather than a missing one.
/// </remarks>
public interface IGradientRenderer
{
    /// <summary>
    /// Fills a rectangle with the part of a gradient laid across <paramref name="extent"/>.
    /// </summary>
    /// <remarks>
    /// The extent and the rectangle are usually the same. They differ for a border
    /// drawn as strips: the strip along the bottom of a bar shows the stretch of the
    /// gradient laid across the whole bar, not the whole gradient squeezed into itself.
    /// </remarks>
    void FillGradient(Rect rect, Gradient gradient, Rect extent, int cornerRadius = 0);

    /// <summary>Strokes a rectangle's outline in a gradient laid across the rectangle.</summary>
    void DrawGradientRectangle(Rect rect, Gradient gradient, int thickness, int cornerRadius = 0);
}
