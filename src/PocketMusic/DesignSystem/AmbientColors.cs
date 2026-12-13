using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using PocketMusic.Core.Presentation.Color;

namespace PocketMusic.DesignSystem;

/// <summary>
/// Keeps the colors of the backdrop of the screens: those of the page on top, else of the cover that plays, else the calm default.
/// </summary>
public sealed class AmbientColors
{
    private const int Width = 180, Height = 250;

    private readonly Func<ArtworkPalette?, AmbientBackdrop> _resolve;
    private ArtworkPalette? _page;
    private AmbientBackdrop? _backdrop, _shown;
    private byte[]? _pixels;

    internal AmbientColors(Func<ArtworkPalette?, AmbientBackdrop> resolve) => _resolve = resolve;

    /// <summary>
    /// Raised on the UI thread when another picture is ready; the argument tells whether it may fade in.
    /// </summary>
    public event Action<bool>? Changed;

    /// <summary>
    /// Gets the colors the latest picture was asked for.
    /// </summary>
    internal AmbientBackdrop? Backdrop => _backdrop;

    /// <summary>
    /// Gives the backdrop the colors of the page on top.
    /// </summary>
    /// <param name="palette">
    /// The colors of its cover, or <see langword="null"/> for a page without colors of its own.
    /// </param>
    public void SetPage(ArtworkPalette? palette)
    {
        if (_page == palette)
        {
            return;
        }

        _page = palette;
        Refresh(true);
    }

    /// <summary>
    /// Creates the picture for one view, which owns it.
    /// </summary>
    /// <returns>
    /// The picture, or <see langword="null"/> before the first one is drawn.
    /// </returns>
    internal Bitmap? CreatePicture()
    {
        if (_pixels is not { } pixels)
        {
            return null;
        }

        // The picture copies the pixels.
        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Opaque, pinned.AddrOfPinnedObject(), new PixelSize(Width, Height), new Vector(96, 96), Width * 4);
        }
        finally
        {
            pinned.Free();
        }
    }

    internal void Refresh(bool animate)
    {
        var backdrop = _resolve(_page);
        if (backdrop == _backdrop)
        {
            return;
        }

        // A change of the theme must not leave the old colors under the new ones for a frame; everything else is drawn aside.
        var wait = !animate && _pixels is not null;
        _backdrop = backdrop;
        if (wait)
        {
            Show(backdrop, backdrop.Render(Width, Height), false);
            return;
        }

        _ = Task.Run(() =>
        {
            var pixels = backdrop.Render(Width, Height);
            Dispatcher.UIThread.Post(() => Show(backdrop, pixels, true));
        });
    }

    private void Show(AmbientBackdrop backdrop, byte[] pixels, bool animate)
    {
        // A picture of an earlier track may come after the one of the next.
        if (backdrop != _backdrop || backdrop == _shown)
        {
            return;
        }

        _shown = backdrop;
        _pixels = pixels;
        Changed?.Invoke(animate);
    }
}
