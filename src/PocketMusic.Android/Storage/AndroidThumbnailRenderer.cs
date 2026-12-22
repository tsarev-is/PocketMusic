using Android.Graphics;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Storage;

/// <summary>
/// Cover thumbnails with <see cref="BitmapFactory"/>: decoded with <c>inSampleSize</c>, scaled by the long side, JPEG 85.
/// </summary>
internal sealed class AndroidThumbnailRenderer : IThumbnailRenderer
{
    private const int JpegQuality = 85;

    /// <inheritdoc />
    public bool TryRender(byte[] image, int longSide, string targetPath)
    {
        var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
        BitmapFactory.DecodeByteArray(image, 0, image.Length, bounds);
        if (bounds.OutWidth <= 0 || bounds.OutHeight <= 0)
        {
            return false;
        }

        var sample = 1;
        while (Math.Max(bounds.OutWidth, bounds.OutHeight) / (sample * 2) >= longSide)
        {
            sample *= 2;
        }

        using var decoded = BitmapFactory.DecodeByteArray(image, 0, image.Length, new BitmapFactory.Options { InSampleSize = sample });
        if (decoded is null)
        {
            return false;
        }

        var scale = Math.Min(1.0, (double)longSide / Math.Max(decoded.Width, decoded.Height));
        var width = Math.Max(1, (int)Math.Round(decoded.Width * scale));
        var height = Math.Max(1, (int)Math.Round(decoded.Height * scale));
        var scaled = scale < 1.0 ? Bitmap.CreateScaledBitmap(decoded, width, height, filter: true) : decoded;
        try
        {
            using var stream = File.Create(targetPath);
            // The image decoded: a failure here is one of the storage, and false would mean a broken cover.
            return scaled.Compress(Bitmap.CompressFormat.Jpeg!, JpegQuality, stream) ? true : throw new IOException("The thumbnail could not be written.");
        }
        finally
        {
            if (!ReferenceEquals(scaled, decoded))
            {
                scaled.Dispose();
            }
        }
    }
}
