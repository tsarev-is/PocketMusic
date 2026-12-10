using SkiaSharp;

namespace PocketMusic.Search;

internal static class ArtistImagePadding
{
    internal static byte[] Trim(byte[] bytes)
    {
        using var bitmap = SKBitmap.Decode(bytes);
        if (bitmap is null || bitmap.Width < 8 || bitmap.Height < 8)
            return bytes;

        var left = CountPadding(bitmap.Width, bitmap.Height, bitmap.GetPixel);
        var right = CountPadding(bitmap.Width, bitmap.Height, (edge, offset) => bitmap.GetPixel(bitmap.Width - 1 - edge, offset));
        var top = CountPadding(bitmap.Height, bitmap.Width, (edge, offset) => bitmap.GetPixel(offset, edge));
        var bottom = CountPadding(bitmap.Height, bitmap.Width, (edge, offset) => bitmap.GetPixel(offset, bitmap.Height - 1 - edge));
        if (left + right + top + bottom == 0)
            return bytes;

        using var cropped = new SKBitmap();
        if (!bitmap.ExtractSubset(cropped, new SKRectI(left, top, bitmap.Width - right, bitmap.Height - bottom)))
            return bytes;
        using var data = cropped.Encode(SKEncodedImageFormat.Png, 100);
        return data?.ToArray() ?? bytes;
    }

    private static int CountPadding(int depth, int length, Func<int, int, SKColor> at)
    {
        var count = 0;
        var limit = depth / 5;
        for (; count < limit; count++)
        {
            var padded = 0;
            for (var offset = 0; offset < length; offset++)
            {
                var pixel = at(count, offset);
                if (pixel.Alpha < 20 || pixel.Red >= 245 && pixel.Green >= 245 && pixel.Blue >= 245)
                    padded++;
            }
            if (padded < length * 0.96)
                break;
        }
        // A uniformly pale photograph has no identifiable padding edge within a reasonable margin.
        return count == limit ? 0 : count;
    }
}
