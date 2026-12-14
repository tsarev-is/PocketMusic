using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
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

    private readonly Func<string, Task<Bitmap?>> _read;
    private readonly int _spare;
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
        : this(list, hash => source.LoadCoverAsync(hash, ThumbnailSizes.Small), Spare)
    {
    }

    /// <summary>
    /// Creates the covers of a list that reads them its own way.
    /// </summary>
    /// <param name="list">
    /// The list.
    /// </param>
    /// <param name="read">
    /// Reads a cover by its name.
    /// </param>
    /// <param name="spare">
    /// How many pictures no row shows are kept.
    /// </param>
    internal SharedCovers(Control list, Func<string, Task<Bitmap?>> read, int spare)
    {
        _read = read;
        _spare = spare;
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

        IDisposable? taken = null;
        row.AttachedToVisualTree += (_, _) =>
        {
            taken?.Dispose();
            taken = Show(hash, set);
        };
        row.DetachedFromVisualTree += (_, _) =>
        {
            taken?.Dispose();
            taken = null;
        };
    }

    /// <summary>
    /// Shows a cover until the caller lets it go. A picture that is kept is there at once.
    /// </summary>
    /// <param name="hash">
    /// The cover.
    /// </param>
    /// <param name="set">
    /// Puts the picture into the row, or takes it out.
    /// </param>
    /// <param name="read">
    /// Reads the picture, when it is not a cover of the source.
    /// </param>
    /// <returns>
    /// Takes the picture out of the row when disposed.
    /// </returns>
    internal IDisposable Show(string hash, Action<IImage?> set, Func<Task<Bitmap?>>? read = null)
    {
        var shown = new Shown(this, hash, Take(hash, read), set);
        shown.Start();
        return shown;
    }

    private sealed class Shown(SharedCovers covers, string hash, Cover cover, Action<IImage?> set) : IDisposable
    {
        private bool _gone;

        internal async void Start()
        {
            var image = await cover.Image;
            if (!_gone)
            {
                set(image);
            }
        }

        public void Dispose()
        {
            if (_gone)
            {
                return;
            }

            _gone = true;
            set(null);
            covers.Return(hash, cover);
        }
    }

    private Cover Take(string hash, Func<Task<Bitmap?>>? read)
    {
        if (!_covers.TryGetValue(hash, out var cover))
        {
            _covers[hash] = cover = new(LoadAsync(read ?? (() => _read(hash))));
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
        if (_unused.Count > _spare)
        {
            var oldest = _unused.First!.Value;
            _unused.RemoveFirst();
            _covers.Remove(oldest, out var released);
            _ = ReleaseAsync(released!);
        }
    }

    private static async Task<CoverImage?> LoadAsync(Func<Task<Bitmap?>> read)
    {
        try
        {
            return await read() is { } bitmap ? new CoverImage(bitmap) : null;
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
