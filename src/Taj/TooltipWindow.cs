using Shubbak.Companion;
using Shubbak.Core.Geometry;
using Shubbak.Core.Rendering;
using Shubbak.Ui.Gdi;
using Shubbak.Ui.Layout;
using Taj.Core;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Taj;

/// <summary>A non-activating popup, created on the first completed hover and reused by that bar.</summary>
internal sealed class TooltipWindow() : CompanionWindow(new WindowClassOptions("TajTooltipWindow", DropShadow: true))
{
    private CompositedGdiRenderer? _renderer;
    private string _text = string.Empty;
    private FontStyle _font;
    private Rect _frame, _content;
    private Colour _background, _foreground;
    private int _radius;

    public void Display(string text, int pointerX, Rect bar, Rect monitor, BarProfile profile, double scale)
    {
        if (!Exists)
        {
            if (!CreateWindow(
                (uint)(WINDOW_EX_STYLE.WS_EX_TOOLWINDOW | WINDOW_EX_STYLE.WS_EX_NOACTIVATE |
                       WINDOW_EX_STYLE.WS_EX_TOPMOST | WINDOW_EX_STYLE.WS_EX_TRANSPARENT),
                (uint)(WINDOW_STYLE.WS_POPUP | WINDOW_STYLE.WS_DISABLED), string.Empty,
                new Rect(bar.X, bar.Y, 1, 1))) return;

            BarWindow.HonourAlpha(new HWND(Handle));
        }

        _renderer ??= new CompositedGdiRenderer(Handle);
        // A glyph on the bar can be in an icon font. Its description needs a text face.
        _font = new FontStyle("Segoe UI", VisualScaling.ScaleAtLeastOne(13, scale));
        _radius = VisualScaling.Scale(6, scale);
        Gaps padding = Gaps.Symmetric(VisualScaling.Scale(10, scale), VisualScaling.Scale(6, scale));
        int gap = VisualScaling.Scale(4, scale);
        int maxWidth = Math.Min(VisualScaling.Scale(420, scale), monitor.Width - padding.Horizontal - 2 * gap);
        Size measured = _renderer.MeasureWrapped(text, _font, maxWidth);
        var size = new Size(Math.Min(maxWidth, measured.Width) + padding.Horizontal,
            Math.Min(VisualScaling.Scale(300, scale), measured.Height) + padding.Vertical);
        Rect bounds = Geometry(monitor, bar, profile.Edge, pointerX, size, gap);
        _frame = bounds with { X = 0, Y = 0 };
        _content = _frame.Deflate(padding);
        if (_content.IsEmpty)
        {
            Hide();
            return;
        }

        _text = text;
        bool dark = profile.Background.IsDark;
        _foreground = dark ? Colour.White : Colour.Black;
        _background = profile.Background.WithAlpha(255).Lerp(dark ? new Colour(35, 36, 42) : new Colour(250, 250, 252), 0.65);

        PInvoke.SetWindowPos(new HWND(Handle), HWND.Null, bounds.X, bounds.Y, bounds.Width, bounds.Height,
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_SHOWWINDOW);
        Repaint();
    }

    /// <summary>Anchor on the inside edge of the bar, keeping even a corner tooltip on its own display.</summary>
    internal static Rect Geometry(Rect monitor, Rect bar, BarEdge edge, int pointerX, Size size, int gap)
    {
        int available = edge == BarEdge.Top ? monitor.Bottom - bar.Bottom : bar.Top - monitor.Top;
        int width = Math.Min(size.Width, monitor.Width - 2 * gap);
        int height = Math.Min(size.Height, available - 2 * gap);
        if (width <= 0 || height <= 0) return Rect.Empty;

        int x = Math.Clamp(bar.Left + pointerX - width / 2, monitor.Left + gap, monitor.Right - gap - width);
        int y = edge == BarEdge.Top ? bar.Bottom + gap : bar.Top - gap - height;
        return new Rect(x, y, width, height);
    }

    protected override void OnPaint()
    {
        if (_renderer is null || _frame.IsEmpty) return;
        _renderer.BeginFrame(_frame, Colour.Transparent);
        try
        {
            _renderer.FillRectangle(_frame, _background, _radius);
            _renderer.DrawRectangle(_frame, _foreground.WithAlpha(45), 1, _radius);
            _renderer.DrawWrappedText(_text, _content, _foreground, _font);
        }
        finally { _renderer.EndFrame(); }
    }

    protected override bool OnMessage(uint message, nuint wParam, nint lParam, out nint result)
    {
        result = PInvoke.HTTRANSPARENT;
        return message == PInvoke.WM_NCHITTEST;
    }

    public override void Dispose()
    {
        _renderer?.Dispose();
        _renderer = null;
        base.Dispose();
    }
}
