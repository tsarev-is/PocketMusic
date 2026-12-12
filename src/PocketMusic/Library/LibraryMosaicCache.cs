using Avalonia.Media.Imaging;
using PocketMusic.Core.Library.Artwork;
using SkiaSharp;

namespace PocketMusic.Library;

/// <summary>
/// Shares encoded two-by-two mosaics between playlist rows, pins and headers. Each view owns its decoded bitmap.
/// </summary>
internal sealed class LibraryMosaicCache(ThumbnailCache thumbnails)
{
    private readonly Dictionary<string, byte[]> pictures = [];
    private readonly LinkedList<string> recent = [];
    private readonly Lock gate = new();

    internal Task<Bitmap?> LoadAsync(IReadOnlyList<string> covers) => Task.Run(async () =>
    {
        var key = string.Join('/', covers);
        byte[]? bytes;
        lock (gate)
        {
            if (pictures.TryGetValue(key, out bytes))
            {
                recent.Remove(key);
                recent.AddFirst(key);
            }
        }
        if (bytes == null)
        {
            var paths = await Task.WhenAll(covers.Select(hash => thumbnails.GetThumbnailAsync(hash, 160))).ConfigureAwait(false);
            if (paths.Any(path => path == null)) return null;
            bytes = Compose(paths.Select(path => path!).ToArray());
            if (bytes == null) return null;
            lock (gate)
            {
                if (!pictures.ContainsKey(key) && pictures.Count == 32)
                {
                    pictures.Remove(recent.Last!.Value);
                    recent.RemoveLast();
                }
                pictures[key] = bytes;
                recent.Remove(key);
                recent.AddFirst(key);
            }
        }
        using var encoded = new MemoryStream(bytes, writable: false);
        return new Bitmap(encoded);
    });

    internal static byte[]? Compose(IReadOnlyList<string?> paths, SKColor? fill = null)
    {
        const int edge = 160;
        using var result = new SKBitmap(2 * edge, 2 * edge);
        using var canvas = new SKCanvas(result);
        canvas.Clear(fill ?? SKColors.Transparent);
        for (var index = 0; index < Math.Min(paths.Count, 4); index++)
        {
            if (paths[index] is not { } path) continue;
            using var tile = SKBitmap.Decode(path);
            if (tile == null && fill.HasValue) continue;
            if (tile == null) return null;
            using var image = SKImage.FromBitmap(tile);
            var side = Math.Min(tile.Width, tile.Height);
            var crop = SKRect.Create((tile.Width - side) / 2f, (tile.Height - side) / 2f, side, side);
            canvas.DrawImage(image, crop, SKRect.Create(index % 2 * edge, index / 2 * edge, edge, edge),
                new SKSamplingOptions(SKFilterMode.Linear));
        }
        using var data = result.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }
}
