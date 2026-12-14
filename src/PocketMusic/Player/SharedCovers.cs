using Avalonia.Controls;
using Avalonia.Media;
using PocketMusic.Core.Library.Artwork;

namespace PocketMusic.Player;

/// <summary>
/// The small covers of one list. A cover loads when its row comes on the screen, the rows of one album share one picture, and the pictures
/// of the last rows that left are kept: a row that is built anew shows its cover at once instead of blinking.
/// </summary>
internal sealed class SharedCovers
{
    // A few screens of rows, each of another album.
    private const int Spare = 32;

    private readonly ITrackInfoSource _source;
    private readonly Dictionary<string, Cover> _covers = [];
    private readonly LinkedList<string> _unused = new();

    /// <summary>
    /// Creates the covers of a list; they are released when the list leaves the screen.
    /// </summary>
    /// <param name="list">
    /// The list.
    /// </param>
    /// <param name="source">
    /// Reads the covers.
    /// </param>
    internal SharedCovers(Control list, ITrackInfoSource source)
    {
        _source = source;
        list.DetachedFromVisualTree += (_, _) =>
        {
            foreach (var cover in _covers.Values)
            {
                _ = ReleaseAsync(cover);
            }

            _covers.Clear();
            _unused.Clear();
        };
    }

    /// <summary>
    /// Shows a cover in a row while the row is on the screen.
    /// </summary>
    /// <param name="row">
    /// The row.
    /// </param>
    /// <param name="hash">
    /// The cover, or <see langword="null"/> to leave the row its placeholder.
    /// </param>
    /// <param name="set">
    /// Puts the picture into the row.
    /// </param>
    internal void Show(Control row, string? hash, Action<IImage?> set)
    {
        if (hash is null)
        {
            return;
        }

        Cover? taken = null;
        row.AttachedToVisualTree += async (_, _) =>
        {
            var cover = taken = Take(hash);
            var image = await cover.Image;
            if (taken == cover)
            {
                set(image);
            }
        };
        row.DetachedFromVisualTree += (_, _) =>
        {
            set(null);
            if (taken is { } cover)
            {
                taken = null;
                Return(hash, cover);
            }
        };
    }

    private Cover Take(string hash)
    {
        if (!_covers.TryGetValue(hash, out var cover))
        {
            _covers[hash] = cover = new(LoadAsync(hash));
        }

        if (cover.Rows++ == 0)
        {
            _unused.Remove(hash);
        }

        return cover;
    }

    private void Return(string hash, Cover cover)
    {
        // The list may have left the screen before its rows: their covers are released already.
        if (--cover.Rows > 0 || _covers.GetValueOrDefault(hash) != cover)
        {
            return;
        }

        _unused.AddLast(hash);
        if (_unused.Count > Spare)
        {
            var oldest = _unused.First!.Value;
            _unused.RemoveFirst();
            _covers.Remove(oldest, out var released);
            _ = ReleaseAsync(released!);
        }
    }

    private async Task<CoverImage?> LoadAsync(string hash)
    {
        try
        {
            return await _source.LoadCoverAsync(hash, ThumbnailSizes.Small) is { } bitmap ? new CoverImage(bitmap) : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A cover that cannot be read is a cover that is not there: the placeholder stays.
            return null;
        }
    }

    private static async Task ReleaseAsync(Cover cover) => (await cover.Image)?.Dispose();

    private sealed class Cover(Task<CoverImage?> image)
    {
        public Task<CoverImage?> Image { get; } = image;

        public int Rows { get; set; }
    }
}
