using System.Collections.Concurrent;
using Android.Graphics;
using AndroidX.Palette.Graphics;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation.Color;

namespace PocketMusic.Android.DesignSystem;

internal sealed class AndroidArtworkPalette(ILogger<AndroidArtworkPalette> logger) : IArtworkPalette
{
    private ConcurrentDictionary<string, ArtworkPalette> cache = new();

    internal void Clear() => Interlocked.Exchange(ref cache, new());

    public Task<ArtworkPalette> ReadAsync(string artworkId, Func<Stream> openImage, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            try
            {
                return cache.GetOrAdd(artworkId, _ => Extract(openImage, cancellationToken));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Artwork is unavailable for palette extraction.");
                return new ArtworkPalette();
            }
        }, cancellationToken);

    private static ArtworkPalette Extract(Func<Stream> open, CancellationToken token)
    {
        using var options = new BitmapFactory.Options { InJustDecodeBounds = true };
        using (var stream = open()) BitmapFactory.DecodeStream(stream, null, options);
        int side = Math.Max(options.OutWidth, options.OutHeight);
        if (side <= 0) return new();
        options.InJustDecodeBounds = false;
        int sample = 1;
        while (side / sample > 256) sample *= 2;
        options.InSampleSize = sample;
        token.ThrowIfCancellationRequested();
        using var input = open();
        using var bitmap = BitmapFactory.DecodeStream(input, null, options);
        if (bitmap == null) return new();
        double ratio = 128d / Math.Max(bitmap.Width, bitmap.Height);
        using var thumbnail = Bitmap.CreateScaledBitmap(bitmap, Math.Max(1, (int)(bitmap.Width * ratio)),
            Math.Max(1, (int)(bitmap.Height * ratio)), true);
        using var palette = Palette.From(thumbnail)!.ResizeBitmapArea(128 * 128)!.MaximumColorCount(16)!.Generate();
        double total = thumbnail.Width * thumbnail.Height;
        Swatch? Convert(Palette.Swatch? s)
        {
            if (s == null) return null;
            int rgb = s.Rgb;
            return new(Rgb.FromBytes((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255), s.Population / total);
        }
        token.ThrowIfCancellationRequested();
        return new(Convert(palette!.VibrantSwatch), Convert(palette.MutedSwatch), Convert(palette.DominantSwatch))
        {
            Swatches = [.. palette.Swatches.Select(Convert).OfType<Swatch>()],
        };
    }
}
