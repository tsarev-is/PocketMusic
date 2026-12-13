using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace PocketMusic.Player;

/// <summary>
/// The cover of the current track as the views show it. The session releases the bitmap a moment after the next cover arrives;
/// a view that still holds it (a layer that faded out, a page detached in the background) then draws nothing instead of
/// touching a released bitmap.
/// </summary>
/// <param name="bitmap">
/// The decoded cover.
/// </param>
/// <param name="owned">
/// Whether releasing the image disposes the bitmap; a shared bitmap (a placeholder picture) is only let go.
/// </param>
public sealed class CoverImage(Bitmap bitmap, bool owned = true) : IImage, IDisposable
{
    private Bitmap? _bitmap = bitmap;
    private int _leases;
    private bool _disposed;

    // A held gesture can outlast the session's delay for releasing the previous track.
    internal IDisposable Retain()
    {
        _leases++;
        return new Lease(this);
    }

    private sealed class Lease(CoverImage image) : IDisposable
    {
        private bool _returned;

        public void Dispose()
        {
            if (_returned) return;
            _returned = true;
            if (--image._leases == 0 && image._disposed) image.Dispose();
        }
    }

    /// <summary>
    /// Gets the decoded cover, or <see langword="null"/> once released.
    /// </summary>
    public Bitmap? Bitmap => _bitmap;

    /// <summary>
    /// Gets whether the bitmap was released.
    /// </summary>
    public bool IsReleased => _bitmap is null;

    /// <inheritdoc />
    public Size Size { get; } = bitmap.Size;

    /// <inheritdoc />
    public void Draw(DrawingContext context, Rect sourceRect, Rect destRect)
    {
        if (_bitmap is { } current)
        {
            context.DrawImage(current, sourceRect, destRect);
        }
    }

    /// <summary>
    /// Releases the bitmap; called on the UI thread, where the views draw.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        if (_leases != 0) return;
        var current = _bitmap;
        _bitmap = null;
        if (owned)
        {
            current?.Dispose();
        }
    }
}
