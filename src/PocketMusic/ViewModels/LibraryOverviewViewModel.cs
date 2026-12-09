using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Avalonia.Media.Imaging;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.ViewModels;

/// <summary>
/// Interim view of the library until the library screens arrive: what is already committed (refreshed after every
/// committed batch, so finds appear while the scan runs) and the empty state after a completed scan with no tracks.
/// </summary>
public sealed partial class LibraryOverviewViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// Most album titles listed.
    /// </summary>
    public const int MaxAlbums = 50;

    private readonly LibraryQueries _queries;
    private readonly LibraryEvents _events;
    private readonly IScanProgress _progress;
    private readonly IArtworkProvider _artwork;
    private readonly ILogger<LibraryOverviewViewModel> _logger;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private bool _scanCompleted;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTracks))]
    private long _trackCount;

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private bool _isEmpty;

    public LibraryOverviewViewModel(
        LibraryQueries queries,
        LibraryEvents events,
        IScanProgress progress,
        IArtworkProvider artwork,
        ILogger<LibraryOverviewViewModel> logger)
    {
        _queries = queries;
        _artwork = artwork;
        _events = events;
        _progress = progress;
        _logger = logger;
        _events.Changed += OnLibraryChanged;
        _progress.Completed += OnScanCompleted;
    }

    /// <summary>
    /// The visible albums, in album order.
    /// </summary>
    public ObservableCollection<OverviewAlbum> Albums { get; } = [];

    /// <summary>
    /// Whether anything is in the library yet.
    /// </summary>
    public bool HasTracks => TrackCount > 0;

    /// <summary>
    /// Reloads the overview from the database.
    /// </summary>
    /// <returns>
    /// A task that completes when the properties are updated (on the UI thread).
    /// </returns>
    public async Task RefreshAsync()
    {
        await _refreshLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var tracks = await _queries.GetVisibleTracksAsync().ConfigureAwait(false);
            var albums = (await _queries.GetReleasesAsync().ConfigureAwait(false))
                .Where(r => !r.Hidden && tracks.Any(t => t.ReleaseId == r.Id))
                .ToList();
            var shown = albums.Take(MaxAlbums).Select(a => new OverviewAlbum(a.Id, a.Title, a.ArtworkId)).ToList();
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            UiThread.Run(() =>
            {
                TrackCount = tracks.Count;
                Summary = string.Format(Strings.LibrarySummary, RuPlural.Track.Count(tracks.Count), RuPlural.Album.Count(albums.Count));
                Albums.Clear();
                foreach (var album in shown)
                {
                    Albums.Add(album);
                }

                IsEmpty = _scanCompleted && tracks.Count == 0;
                completion.TrySetResult();
            });
            await completion.Task.ConfigureAwait(false);
            await LoadCoversAsync(shown).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "Library overview could not be loaded.");
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    /// <summary>
    /// Thumbnails come from the cache, which renders a missing one again from its source.
    /// </summary>
    private async Task LoadCoversAsync(IReadOnlyList<OverviewAlbum> albums)
    {
        foreach (var album in albums)
        {
            if (album.ArtworkId is not { } artworkId)
            {
                continue;
            }

            var path = await _artwork.GetThumbnailAsync(artworkId, ThumbnailSizes.Small).ConfigureAwait(false);
            if (path is null)
            {
                continue;
            }

            try
            {
                var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
                var bitmap = new Bitmap(new MemoryStream(bytes));
                UiThread.Run(() => album.Cover = bitmap);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The placeholder stays.
                _logger.LogDebug(exception, "Thumbnail {Path} could not be shown.", path);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _events.Changed -= OnLibraryChanged;
        _progress.Completed -= OnScanCompleted;
    }

    private void OnLibraryChanged(object? sender, LibraryChange change)
    {
        _ = RefreshAsync();
    }

    private void OnScanCompleted(object? sender, ScanResult result)
    {
        if (result.Ran)
        {
            _scanCompleted = true;
        }

        _ = RefreshAsync();
    }
}
