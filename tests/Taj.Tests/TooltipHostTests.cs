using Shubbak.Core.Geometry;
using Shubbak.Ui.Gdi;
using Shubbak.Ui.Layout;
using Taj.Core;

namespace Taj.Tests;

public sealed class TooltipHostTests
{
    private static VisualNode Label(string text) => new() { Id = "text", Tooltip = text };

    [Fact]
    public void AClockTickDoesNotRestartTheWaitAndAnOpenTipFollowsLiveValues()
    {
        var hover = new TooltipHover();
        VisualNode first = Label("Working");
        Assert.Equal(TooltipChange.Wait, hover.PointAt(first));
        Assert.Equal(TooltipChange.None, hover.PointAt(first));
        Assert.Equal(TooltipChange.None, hover.PointAt(Label("Waiting"), rebuilt: true));
        Assert.Null(hover.ShownText);
        Assert.Equal(TooltipChange.Show, hover.Elapsed());
        Assert.Equal("Waiting", hover.ShownText);
        Assert.Equal(TooltipChange.Show, hover.PointAt(Label("Finished"), rebuilt: true));
        Assert.Equal("Finished", hover.ShownText);
        Assert.Equal(TooltipChange.None, hover.PointAt(Label("Finished"), rebuilt: true));
        Assert.Equal(TooltipChange.Hide, hover.PointAt(null, rebuilt: true));
        Assert.Null(hover.ShownText);
    }

    [Fact]
    public void MovingBetweenLabelsWithTheSameDefaultIdStartsANewHover()
    {
        var hover = new TooltipHover();
        hover.PointAt(Label("One"));
        hover.Elapsed();
        Assert.Equal(TooltipChange.Wait, hover.PointAt(Label("Two")));
        Assert.Null(hover.ShownText);
        hover.Elapsed();
        Assert.Equal("Two", hover.ShownText);
        Assert.Equal(TooltipChange.Hide, hover.PointAt(null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APressCancelsBothPendingAndVisibleTipsUntilThePointerReturns(bool shown)
    {
        var hover = new TooltipHover();
        hover.PointAt(Label("Press"));
        if (shown) hover.Elapsed();
        Assert.Equal(TooltipChange.Hide, hover.Dismiss());
        Assert.Equal(TooltipChange.None, hover.Elapsed());
        Assert.Equal(TooltipChange.None, hover.PointAt(Label("Updated after click"), rebuilt: true));
        Assert.Null(hover.ShownText);
        hover.PointAt(null);
        Assert.Equal(TooltipChange.Wait, hover.PointAt(Label("Press")));
    }

    [Theory]
    [InlineData(BarEdge.Top, 0, -1914, -124)]
    [InlineData(BarEdge.Top, 950, -1080, -124)]
    [InlineData(BarEdge.Bottom, 1899, -246, 764)]
    public void ThePopupStaysOnTheBarsDisplayAndClearOfThePointer(BarEdge edge, int pointerX, int x, int y)
    {
        var monitor = new Rect(-1920, -200, 1920, 1080);
        var bar = new Rect(-1910, edge == BarEdge.Top ? -190 : 810, 1900, 60);
        Rect popup = TooltipWindow.Geometry(monitor, bar, edge, pointerX, new Size(240, 40), 6);
        Assert.Equal(new Rect(x, y, 240, 40), popup);
        Assert.False(popup.IntersectsWith(bar));
    }

    [Fact]
    public void ATinyDisplayCapsBothDimensions()
    {
        var monitor = new Rect(1920, 0, 200, 100);
        Assert.Equal(new Rect(1924, 34, 192, 62), TooltipWindow.Geometry(monitor,
            new Rect(1920, 0, 200, 30), BarEdge.Top, 5, new Size(500, 500), 4));
    }

    [Fact]
    public void DescriptionsWrapWithoutChangingTheBarsSingleLineMeasurement()
    {
        using var renderer = new CompositedGdiRenderer(0);
        var font = new FontStyle("Segoe UI", 16);
        const string line = "Rock & Roll";
        Size one = renderer.Measure(line, font);
        Assert.Equal(one, renderer.MeasureWrapped(line, font, 600));
        Size wrapped = renderer.MeasureWrapped($"{line} {line}", font, one.Width + 1);
        Assert.True(wrapped.Height >= 2 * one.Height);
        Assert.InRange(wrapped.Width, 1, one.Width + 1);
        Assert.Equal(wrapped, renderer.MeasureWrapped($"{line}\n{line}", font, 600));
    }
}
