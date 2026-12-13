using PocketMusic.Search;
using SkiaSharp;

namespace PocketMusic.Tests.Search;

public sealed class ArtistImageTests
{
    [Test]
    public void RemovesTheWhiteMarginOfAnArtistPicture()
    {
        using var source = new SKBitmap(64, 64);
        using var canvas = new SKCanvas(source);
        using var paint = new SKPaint { Color = SKColors.DarkBlue };
        canvas.Clear(SKColors.White);
        canvas.DrawRect(8, 8, 48, 48, paint);
        using var png = source.Encode(SKEncodedImageFormat.Png, 100);

        using var trimmed = SKBitmap.Decode(ArtistImagePadding.Trim(png.ToArray()));

        Assert.That((trimmed.Width, trimmed.Height), Is.EqualTo((48, 48)));
        Assert.That(trimmed.GetPixel(0, 0), Is.EqualTo(SKColors.DarkBlue));
    }
}
