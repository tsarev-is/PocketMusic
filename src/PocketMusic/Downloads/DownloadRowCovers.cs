using Avalonia.Media.Imaging;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Playback;
using PocketMusic.Player;
using PocketMusic.ViewModels;

namespace PocketMusic.Downloads;

/// <summary>
/// The covers of the rows of «Загрузки». A cover is read when its row comes on the screen, and those of the rows that left last wait for them.
/// </summary>
internal sealed class DownloadRowCovers : IDisposable
{
    private const int CoverSize = 96;

    // A list goes back and forth under the finger.
    private const int MostResting = 48;

    private readonly ITrackInfoSource? _source;
    private readonly IReadOnlyDictionary<long, DownloadRowModel> _rows;
    private readonly Func<DownloadJob, Func<string?>> _discographyPicture;
    private readonly ILogger _logger;
    private readonly HashSet<DownloadRowModel> _waiting = [];
    private readonly LinkedList<DownloadRowModel> _resting = new();

    // The last read of a row until its picture comes: a picture of another read is late, and the cover the row still shows is an old one.
    private readonly Dictionary<DownloadRowModel, long> _reads = [];
    private long _lastRead;
    private bool _disposed;

    /// <summary>
    /// Creates the covers of a list.
    /// </summary>
    /// <param name="source">
    /// The covers of the library.
    /// </param>
    /// <param name="rows">
    /// The rows the list has now.
    /// </param>
    /// <param name="discographyPicture">
    /// Gives what finds the file with the picture of a discography, which has no track of its own; only the finding runs on a worker.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    internal DownloadRowCovers(ITrackInfoSource? source, IReadOnlyDictionary<long, DownloadRowModel> rows, Func<DownloadJob, Func<string?>> discographyPicture,
        ILogger logger)
    {
        _source = source;
        _rows = rows;
        _discographyPicture = discographyPicture;
        _logger = logger;
    }

    /// <summary>
    /// A row came on the screen.
    /// </summary>
    internal void Enter(DownloadRowModel row)
    {
        if (!_resting.Remove(row) || row.Cover is null || _reads.ContainsKey(row)) Request(row);
    }

    /// <summary>
    /// A row left the screen.
    /// </summary>
    internal void Leave(DownloadRowModel row)
    {
        if (_disposed || row.Cover is null || !IsListed(row))
        {
            Release(row);
            return;
        }

        _resting.AddLast(row);
        if (_resting.Count > MostResting) Release(_resting.First!.Value);
    }

    /// <summary>
    /// Gives a row the cover of a track.
    /// </summary>
    /// <param name="row">
    /// The row.
    /// </param>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <param name="arrived">
    /// Whether the track got its cover only now.
    /// </param>
    internal void Follow(DownloadRowModel row, long? track, bool arrived)
    {
        if (row.CoverTrackId != track) Release(row);
        else if (!arrived) return;
        row.CoverTrackId = track;
        Request(row);
    }

    /// <summary>
    /// Reads the covers of tracks that changed again.
    /// </summary>
    internal void Refresh(IReadOnlyList<long> tracks)
    {
        foreach (var row in _rows.Values.Where(row => row.CoverTrackId is { } id && tracks.Contains(id)))
            Request(row);
    }

    /// <summary>
    /// Lets go of the covers that wait for their rows.
    /// </summary>
    internal void ReleaseResting()
    {
        while (_resting.First is { } oldest) Release(oldest.Value);
    }

    /// <summary>
    /// Takes the cover out of a row; one that is still read does not come any more.
    /// </summary>
    internal void Release(DownloadRowModel row)
    {
        _resting.Remove(row);
        _waiting.Remove(row);
        _reads.Remove(row);
        Set(row, null);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        foreach (var row in _rows.Values) Release(row);
    }

    private bool IsListed(DownloadRowModel row) => _rows.GetValueOrDefault(row.Id) == row;

    private void Request(DownloadRowModel row)
    {
        if (_disposed || !IsListed(row)) return;
        if (!row.Observed)
        {
            // The cover that waits for the row is the one before the change: the row reads the new one when it comes back.
            if (row.Cover is not null) _reads[row] = ++_lastRead;
            return;
        }

        if ((_source is null || row.CoverTrackId is null) && row.Job.Kind != DownloadKind.Discography) return;
        _reads[row] = ++_lastRead;
        // Rows entering the window in one layout pass share a single catalogue read.
        if (_waiting.Add(row) && _waiting.Count == 1)
            UiThread.Post(() => _ = LoadAsync());
    }

    private async Task LoadAsync()
    {
        var requests = _waiting.Select(row => (Row: row, Read: _reads[row])).ToArray();
        _waiting.Clear();
        var ids = requests.Select(r => r.Row.CoverTrackId).OfType<long>().Distinct().ToList();
        IReadOnlyDictionary<long, PlaybackTrack>? tracks = null;
        if (_source is not null && ids.Count > 0)
        {
            try { tracks = await _source.GetTracksAsync(ids); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "The covers of the visible downloads could not be read.");
            }
        }

        foreach (var (row, read) in requests)
        {
            if (IsCurrent(row, read))
                _ = LoadAsync(row, read, row.CoverTrackId is { } id ? tracks?.GetValueOrDefault(id)?.ArtworkHash : null);
        }
    }

    private bool IsCurrent(DownloadRowModel row, long read) => _reads.GetValueOrDefault(row) == read;

    private async Task LoadAsync(DownloadRowModel row, long read, string? hash)
    {
        try
        {
            var bitmap = hash is null ? null : await _source!.LoadCoverAsync(hash, CoverSize);
            if (bitmap is null && IsCurrent(row, read) && row.Job is { Kind: DownloadKind.Discography } job)
            {
                var find = _discographyPicture(job);
                bitmap = await Task.Run(() =>
                {
                    if (find() is not { } path) return null;
                    using var stream = File.OpenRead(path);
                    return Bitmap.DecodeToWidth(stream, CoverSize);
                });
            }

            if (bitmap is null) return;
            if (!IsCurrent(row, read))
            {
                bitmap.Dispose();
                return;
            }

            _reads.Remove(row);
            Set(row, new CoverImage(bitmap));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, $"The cover of download {row.Id} could not be shown.");
        }
    }

    private static void Set(DownloadRowModel row, CoverImage? cover)
    {
        var previous = row.Cover;
        row.Cover = cover;
        (previous as CoverImage)?.Dispose();
    }
}
