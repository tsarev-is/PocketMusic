using Avalonia.Media.Imaging;
using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.Home;

/// <summary>
/// The thumbnail of one card of «Главная». It owns the picture it shows: the one before it goes when the next is there, the last one
/// when the card leaves its shelf for good. While the card stays, also on a page that is covered or left, the picture stays too, so
/// nothing blinks on the way back.
/// </summary>
/// <param name="target">
/// Where the picture is shown.
/// </param>
/// <param name="read">
/// Decodes a thumbnail for this card alone; <see langword="null"/> when it cannot be read.
/// </param>
internal sealed class OwnedCover(Artwork target, Func<long, Task<Bitmap?>> read) : IDisposable
{
    private Bitmap? _shown;
    private long? _artwork;
    private bool _loading;
    private int _version;

    /// <summary>
    /// Shows a cover; the old one stays until the new one is ready. One that could not be read is tried again.
    /// </summary>
    /// <param name="artwork">
    /// The artwork, or <see langword="null"/> for the placeholder.
    /// </param>
    internal void Show(long? artwork)
    {
        if (_artwork == artwork && (_shown is not null || _loading)) return;
        _artwork = artwork;
        _version++;
        if (artwork is { } id) _ = LoadAsync(id, _version);
        else Put(null);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _artwork = null;
        _version++;
        Put(null);
    }

    /// <summary>
    /// Decodes a thumbnail away from the UI thread.
    /// </summary>
    /// <param name="path">
    /// Finds the file of the thumbnail.
    /// </param>
    /// <returns>
    /// The picture, or <see langword="null"/> when there is none: the placeholder stays.
    /// </returns>
    internal static async Task<Bitmap?> ReadAsync(Func<Task<string?>> path)
    {
        try
        {
            return await Task.Run(async () => await path().ConfigureAwait(false) is { } file ? new Bitmap(file) : null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private async Task LoadAsync(long artwork, int version)
    {
        _loading = true;
        var bitmap = await read(artwork);
        if (version != _version)
        {
            bitmap?.Dispose();
            return;
        }

        Put(bitmap);
    }

    private void Put(Bitmap? bitmap)
    {
        _loading = false;
        var before = _shown;
        _shown = bitmap;
        target.Source = bitmap;
        before?.Dispose();
    }
}
