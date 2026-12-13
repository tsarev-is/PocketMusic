using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using PocketMusic.Core.Presentation.Color;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Crossfades album backdrops and uses an album-name gradient when artwork is unavailable.
/// </summary>
public sealed class ArtworkBackground : Panel
{
    private long revision;
    private readonly Border previous = new(), current = new();

    /// <summary>
    /// Creates two reusable layers for crossfading backdrops.
    /// </summary>
    public ArtworkBackground()
    {
        ClipToBounds = true;
        Children.AddRange([previous, current]);
        DetachedFromVisualTree += (_, _) => { revision++; Clear(previous); Clear(current); };
    }

    private static void Clear(Border layer)
    {
        if (layer.Child is Grid g && g.Children[0] is Image { Source: Bitmap image }) image.Dispose();
        layer.Child = null;
        layer.Background = null;
    }

    /// <summary>
    /// Replaces the background with the latest requested artwork or its album gradient.
    /// </summary>
    public async Task SetAsync(string album, string? id, Func<Stream>? open, BackgroundCache cache, CancellationToken token = default)
    {
        long request = ++revision;
        BackgroundFrame? frame = null;
        if (id != null && open != null)
        {
            try { frame = await cache.LoadAsync(id, open, token); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // Missing and unreadable artwork share the album's deterministic fallback.
            }
        }
        if (request != revision || token.IsCancellationRequested) return;
        Clear(previous);
        var last = current.Child;
        current.Child = null;
        previous.Child = last;
        previous.Background = current.Background;
        current.Background = null;
        if (frame == null)
        {
            var color = Color.FromUInt32(0xff000000 | ArtworkScrim.AlbumColor(album).Packed);
            current.Background = Gradient(color, Color.FromRgb(11, 12, 15));
        }
        else
        {
            using var stream = new MemoryStream(frame.Png);
            var image = new Image { Source = new Bitmap(stream), Stretch = Stretch.UniformToFill };
            byte Alpha(double opacity) => (byte)Math.Ceiling(opacity * 255);
            var scrim = new Border
            {
                Background = Gradient(Color.FromArgb(Alpha(frame.TopScrim), 0, 0, 0),
                Color.FromArgb(Alpha(frame.BottomScrim), 0, 0, 0))
            };
            current.Child = new Grid { Children = { image, scrim } };
        }
        Motion.Motion.Animate(current, "Opacity", Motion.Motion.Long, 0, 1);
    }

    private static LinearGradientBrush Gradient(Color top, Color bottom) => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = [new GradientStop(top, 0), new GradientStop(bottom, 1)]
    };

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var layer in Children) layer.Measure(availableSize);
        return new Size(0, 0);
    }
}
