using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using PocketMusic.Core.Presentation.Color;
using SkiaSharp;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Caches blurred artwork thumbnails and releases the least recently used bitmaps.
/// </summary>
public sealed class BackgroundCache : IDisposable
{
    private sealed record Entry(string Id, SKBitmap Bitmap, double Top, double Bottom)
    {
        internal BackgroundFrame Snapshot()
        {
            using var png = Bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return new BackgroundFrame(png.ToArray(), Top, Bottom);
        }
    }
    private readonly Dictionary<string, LinkedListNode<Entry>> entries = [];
    private readonly LinkedList<Entry> lru = new();
    private readonly object gate = new();
    private bool disposed;

    /// <summary>
    /// Returns an owned snapshot of the cached or newly blurred image.
    /// </summary>
    public Task<BackgroundFrame> LoadAsync(string id, Func<Stream> open, CancellationToken token = default) =>
        Task.Run(() =>
        {
            // Serialize tiny bitmap work so concurrent requests share the same allocation.
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                token.ThrowIfCancellationRequested();
                if (entries.TryGetValue(id, out var hit))
                {
                    lru.Remove(hit); lru.AddFirst(hit);
                    return hit.Value.Snapshot();
                }
                using var input = open();
                using var codec = SKCodec.Create(input) ?? throw new InvalidDataException("Invalid artwork.");
                var scale = Math.Min(1, 96f / Math.Max(codec.Info.Width, codec.Info.Height));
                var scaled = codec.GetScaledDimensions(scale);
                using var source = SKBitmap.Decode(codec, new SKImageInfo(scaled.Width, scaled.Height))
                    ?? throw new InvalidDataException("Could not decode artwork.");
                var size = new SKImageInfo(96, 96);
                var blurred = new SKBitmap(size);
                try
                {
                    Blur(source, blurred);
                    token.ThrowIfCancellationRequested();
                    var colors = blurred.Pixels.Select(c => Rgb.FromBytes(c.Red, c.Green, c.Blue)).ToArray();
                    var top = ArtworkScrim.Opacity(colors.Take(colors.Length / 2), .4);
                    var bottom = ArtworkScrim.Opacity(colors.Skip(colors.Length / 2), .7);
                    var entry = new Entry(id, blurred, top, bottom);
                    var frame = entry.Snapshot();
                    entries.Add(id, lru.AddFirst(entry));
                    if (entries.Count > 32)
                    {
                        var oldest = lru.Last!.Value;
                        entries.Remove(oldest.Id); lru.RemoveLast(); oldest.Bitmap.Dispose();
                    }
                    return frame;
                }
                catch { blurred.Dispose(); throw; }
            }
        }, token);

    // The playing track already has a decoded cover. Downsample it once and run the same filter as
    // the gallery cache, without another file read or a full-window effect on every frame.
    internal static Bitmap BlurThumbnail(Bitmap cover)
    {
        var size = new PixelSize(96, 96);
        var pixels = cover.PixelSize;
        using var source = new SKBitmap(pixels.Width, pixels.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var buffer = new LockedFramebuffer(source.GetPixels(), pixels, source.RowBytes, cover.Dpi, PixelFormat.Bgra8888, AlphaFormat.Premul, null);
        cover.CopyPixels(buffer);
        using var blurred = new SKBitmap(96, 96, SKColorType.Bgra8888, SKAlphaType.Premul);
        Blur(source, blurred);
        return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, blurred.GetPixels(), size, new Vector(96, 96), blurred.RowBytes);
    }

    private static void Blur(SKBitmap source, SKBitmap blurred)
    {
        using var resized = new SKBitmap(blurred.Info);
        using (var resize = new SKCanvas(resized))
        {
            float edge = Math.Min(source.Width, source.Height);
            var crop = SKRect.Create((source.Width - edge) / 2, (source.Height - edge) / 2, edge, edge);
            using var original = SKImage.FromBitmap(source);
            resize.DrawImage(original, crop, SKRect.Create(96, 96), new SKSamplingOptions(SKFilterMode.Linear));
        }
        using var canvas = new SKCanvas(blurred);
        using var filter = SKImageFilter.CreateBlur(6, 6, SKShaderTileMode.Clamp);
        using var paint = new SKPaint { ImageFilter = filter };
        canvas.DrawBitmap(resized, 0, 0, paint);
        canvas.Flush();
    }

    /// <summary>
    /// Evicts the cached bitmaps so future artwork requests render them again.
    /// </summary>
    public void Clear()
    {
        lock (gate) ReleaseEntries();
    }

    /// <summary>
    /// Releases decoded bitmaps owned by the cache.
    /// </summary>
    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            ReleaseEntries();
        }
    }

    private void ReleaseEntries()
    {
        foreach (var entry in lru) entry.Bitmap.Dispose();
        lru.Clear();
        entries.Clear();
    }
}
