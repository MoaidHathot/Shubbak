using Shubbak.Ui.Rendering;
using Shubbak.Ui.Layout;

namespace Shubbak.Ui.Tests;

public sealed class IconPaintTests
{
    [Fact]
    public void DirectBase64PixelsKeepBgraWhitespaceAndRejectInvalidDimensionsBeforeAllocation()
    {
        var bitmap = ImageBitmap.FromBase64Bgra(2, 1, " AQID\nBAUGBwg= ");
        Assert.NotNull(bitmap);
        Assert.Equal([0x04030201u, 0x08070605u], bitmap.Pixels.ToArray());
        Assert.Null(ImageBitmap.FromBase64Bgra(1, 1, "AQIDBAUGBwg="));
        Assert.Null(ImageBitmap.FromBase64Bgra(2, 1, "AQIDBAU!Bwg="));
        Assert.Null(ImageBitmap.FromBase64Bgra(int.MaxValue, int.MaxValue, "AQIDBA=="));
        Assert.Same(bitmap, BitmapResampler.Resize(bitmap, 2, 1));
    }

    [Theory]
    [InlineData(2, 0xFF000000u)]
    [InlineData(1, 0xFF808080u)]
    public void RepaintingUsesExistingPixelsOrScratch(int width, uint expectedFirst)
    {
        var image = new ImageBitmap(2, 2, [0xFF000000, 0xFFFFFFFF, 0xFFFFFFFF, 0xFF000000]);
        uint[] dib = new uint[width * width];
        void Draw() => BitmapResampler.Scale(image, width, width, dib);
        for (int i = 0; i < 10; i++) Draw();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) Draw();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(expectedFirst, dib[0]);
        Assert.Equal(0, bytes);
    }
}
