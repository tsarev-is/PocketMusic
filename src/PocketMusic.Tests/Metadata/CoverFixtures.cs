using SkiaSharp;

namespace PocketMusic.Tests.Metadata;

internal static class CoverFixtures
{
    internal static byte[] Image(int width, int? height = null, SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg, bool rotated = false)
    {
        using var bitmap = new SKBitmap(width, height ?? width);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { Color = SKColors.Coral, IsAntialias = true };
        canvas.Clear(SKColors.DarkBlue);
        if (rotated)
        {
            canvas.Translate(width, 0);
            canvas.RotateDegrees(90);
        }
        canvas.DrawOval(width * .32f, bitmap.Height * .42f, width * .26f, bitmap.Height * .37f, paint);
        paint.Color = SKColors.YellowGreen;
        canvas.DrawRect(width * .6f, bitmap.Height * .25f, width * .33f, bitmap.Height * .55f, paint);
        using var encoded = bitmap.Encode(format, 95);
        return encoded.ToArray();
    }
}
