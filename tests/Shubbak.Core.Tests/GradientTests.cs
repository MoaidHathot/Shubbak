using Shubbak.Core.Rendering;

namespace Shubbak.Core.Tests;

/// <summary>
/// Reading and sampling the gradients a background may be written as.
/// </summary>
public sealed class GradientTests
{
    private static readonly Colour Base = new(0x11, 0x11, 0x1B);
    private static readonly Colour Teal = new(0x14, 0x36, 0x3C);

    private static Gradient Parse(string text)
    {
        Assert.True(Gradient.TryParse(text, out Gradient? gradient), text);
        return gradient!;
    }

    [Fact]
    public void TwoColoursAreAGradientLeftToRight()
    {
        Gradient gradient = Parse("#11111b #14363c");

        Assert.Equal(GradientDirection.Horizontal, gradient.Direction);
        Assert.Equal([Base, Teal], gradient.Stops);
    }

    [Theory]
    [InlineData("vertical #11111b #14363c", GradientDirection.Vertical)]
    [InlineData("Vertical #11111b #14363c", GradientDirection.Vertical)]
    [InlineData("horizontal #11111b #14363c", GradientDirection.Horizontal)]
    [InlineData("  vertical   #11111b\t#14363c ", GradientDirection.Vertical)]
    public void TheDirectionIsAWordInFront(string text, GradientDirection expected)
    {
        Gradient gradient = Parse(text);

        Assert.Equal(expected, gradient.Direction);
        Assert.Equal([Base, Teal], gradient.Stops);
    }

    [Fact]
    public void AnOpacityBelongsToTheColourBeforeIt()
    {
        // The rule a single colour already has, so `accent 40%` reads the same inside a
        // gradient as outside one.
        Gradient gradient = Parse("#8dbcff 50% #11111b #14363c 25%");

        Assert.Equal(new Colour(0x8D, 0xBC, 0xFF, 128), gradient.Stops[0]);
        Assert.Equal(Base, gradient.Stops[1]);
        Assert.Equal(Teal with { A = 64 }, gradient.Stops[2]);
    }

    [Theory]
    [InlineData("#11111b")]
    [InlineData("vertical #11111b")]
    [InlineData("vertical")]
    [InlineData("#11111b #12345")]
    [InlineData("diagonal #11111b #14363c")]
    [InlineData("#11111b 50%")]
    [InlineData("50% #11111b #14363c")]
    [InlineData("")]
    [InlineData(null)]
    public void WhatIsNotTwoColoursIsNotAGradient(string? text)
    {
        // One colour is a colour, read by Colour.TryParse; refusing it here means a
        // value is read one way only, whichever is tried first.
        Assert.False(Gradient.TryParse(text, out Gradient? gradient));
        Assert.Null(gradient);
    }

    [Fact]
    public void StopsAreSpreadEvenly()
    {
        Gradient gradient = Parse("#000000 #808080 #ffffff");

        Assert.Equal(new Colour(0, 0, 0), gradient.At(0));
        Assert.Equal(new Colour(0x40, 0x40, 0x40), gradient.At(0.25));
        Assert.Equal(new Colour(0x80, 0x80, 0x80), gradient.At(0.5));
        Assert.Equal(new Colour(0xFF, 0xFF, 0xFF), gradient.At(1));
    }

    [Fact]
    public void BeyondTheEndsIsTheEnds()
    {
        Gradient gradient = Parse("#11111b #14363c");

        Assert.Equal(Base, gradient.At(-1));
        Assert.Equal(Teal, gradient.At(2));
    }

    [Fact]
    public void ARepeatedColourHoldsItsPlace()
    {
        // No positions: three of the base and a teal is a bar that only starts to
        // glow in its last third.
        Gradient gradient = Parse("vertical #11111b #11111b #11111b #14363c");

        Assert.Equal(Base, gradient.At(0.5));
        Assert.Equal(Base, gradient.At(2.0 / 3));
        Assert.NotEqual(Base, gradient.At(0.9));
    }

    [Fact]
    public void FadingToTransparentKeepsTheColour()
    {
        // Mixed premultiplied, as CSS does: halfway from blue to transparent is a blue
        // at half strength, not a grey-blue at half strength.
        Gradient gradient = Parse("#8dbcff #00000000");

        Colour halfway = gradient.At(0.5);

        Assert.Equal(new Colour(0x8D, 0xBC, 0xFF, 128), halfway);
    }

    [Fact]
    public void TheAverageStandsInForTheGradient()
    {
        Assert.Equal(new Colour(0x80, 0x80, 0x80), Parse("#000000 #ffffff").Average);

        // Weighted by opacity, so a transparent stop does not pull the colour to black.
        Assert.Equal(new Colour(0x8D, 0xBC, 0xFF, 128), Parse("#8dbcff #00000000").Average);
    }

    [Fact]
    public void LightenedEveryStopMoves()
    {
        Gradient lighter = Parse("vertical #000000 #808080").Lerp(Colour.White, 0.5);

        Assert.Equal(GradientDirection.Vertical, lighter.Direction);
        Assert.Equal([new Colour(0x80, 0x80, 0x80), new Colour(0xC0, 0xC0, 0xC0)], lighter.Stops);
    }

    [Fact]
    public void TwoGradientsWrittenAlikeAreEqual()
    {
        // Compared by their colours rather than by which list holds them, so a style
        // read twice from the same file is the same style.
        Assert.Equal(Parse("vertical #11111b #14363c"), Parse("vertical #11111b #14363c"));
        Assert.Equal(Parse("#11111b #14363c").GetHashCode(), Parse("horizontal #11111b #14363c").GetHashCode());
        Assert.NotEqual(Parse("vertical #11111b #14363c"), Parse("#11111b #14363c"));
        Assert.NotEqual(Parse("#11111b #14363c"), Parse("#14363c #11111b"));
    }

    [Fact]
    public void ItSaysItselfTheWayItIsWritten()
    {
        Gradient gradient = Parse("vertical #11111b #14363c80");

        Assert.Equal("vertical #11111B #14363C80", gradient.ToString());
        Assert.Equal(gradient, Parse(gradient.ToString()));
    }
}
