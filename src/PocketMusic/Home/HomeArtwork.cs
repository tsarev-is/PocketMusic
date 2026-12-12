using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Microsoft.Extensions.Logging;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Library;
using SkiaSharp;

namespace PocketMusic.Home;

/// <summary>
/// Composes the Home pictures off the UI thread. The cache owns encoded data, never a bitmap in use by a card.
/// </summary>
public sealed class HomeArtwork(IHomeSource source, BackgroundCache backgrounds, ILogger<HomeArtwork> logger)
{
    private readonly OrderedDictionary<string, byte[]> _cache = [];
    private readonly Lock _gate = new();

    // Every visual (including a menu above a card) owns its decode for one attachment.
    internal static void Bind(Control owner, Func<Task<Bitmap?>> load, Action<Bitmap?> display)
    {
        int generation = 0;
        Bitmap? current = null;
        owner.AttachedToVisualTree += async (_, _) =>
        {
            var version = ++generation;
            var bitmap = await load();
            if (version != generation)
            {
                bitmap?.Dispose();
                return;
            }

            current = bitmap;
            display(current);
        };
        owner.DetachedFromVisualTree += (_, _) =>
        {
            generation++;
            display(null);
            current?.Dispose();
            current = null;
        };
    }

    internal Task<Bitmap?> LoadAsync(IReadOnlyList<long> covers, Color tint, long? issue = null) => Task.Run<Bitmap?>(async () =>
    {
        if (covers.Count == 0) return null;
        var key = $"home/{issue}/{tint}/" + string.Join('/', covers);
        try
        {
            byte[]? bytes;
            lock (_gate)
            {
                if (_cache.Remove(key, out bytes)) _cache.Add(key, bytes);
            }
            if (bytes is null)
            {
                var paths = await Task.WhenAll(covers.Select(source.GetThumbnailAsync)).ConfigureAwait(false);
                var mosaic = LibraryMosaicCache.Compose(paths, new SKColor(tint.R, tint.G, tint.B));
                if (mosaic is null) return null;
                bytes = issue.HasValue ? mosaic : (await backgrounds.LoadAsync(key, () => new MemoryStream(mosaic)).ConfigureAwait(false)).Png;
                if (paths.All(path => path is not null))
                {
                    lock (_gate)
                    {
                        _cache.Remove(key);
                        if (_cache.Count >= 24) _cache.RemoveAt(0);
                        _cache.Add(key, bytes);
                    }
                }
            }

            using var stream = new MemoryStream(bytes, writable: false);
            return new Bitmap(stream);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "Could not compose Home artwork.");
            return null;
        }
    });
}
