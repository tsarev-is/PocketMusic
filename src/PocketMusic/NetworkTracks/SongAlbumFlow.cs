using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.DesignSystem;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.NetworkTracks;

/// <summary>
/// «К альбому» of a track outside the collection and «Весь альбом» of an album of the collection that has only some of its tracks: finds the album
/// in the network and opens its page.
/// </summary>
/// <param name="albums">
/// The finder.
/// </param>
/// <param name="navigator">
/// Opens the page.
/// </param>
/// <param name="messages">
/// The snackbars.
/// </param>
/// <param name="clock">
/// The clock.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
public sealed class SongAlbumFlow(SongAlbums albums, INavigator navigator, SnackbarQueue messages, TimeProvider clock, ILogger<SongAlbumFlow> logger)
{
    /// <summary>
    /// How long an answer may take before the owner is told that the album is being looked up.
    /// </summary>
    internal static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// How long the album is looked up: a page that opened later would come out of nowhere.
    /// </summary>
    internal static readonly TimeSpan Longest = TimeSpan.FromSeconds(25);

    private CancellationTokenSource? _finding;

    internal Task OpenOfTrackAsync(long trackId) => OpenAsync(token => albums.FindAsync(trackId, token), null, null);

    /// <summary>
    /// Opens the whole album of an album of the collection.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <param name="wanted">
    /// Whether the page that asked is still on the screen.
    /// </param>
    /// <param name="otherwise">
    /// What is done when no source of music knows the album: the catalog of MusicBrainz is asked.
    /// </param>
    /// <returns>
    /// A task that ends with the page or a message.
    /// </returns>
    internal Task OpenOfReleaseAsync(long releaseId, Func<bool> wanted, Action? otherwise) =>
        OpenAsync(token => albums.FindOfReleaseAsync(releaseId, token), wanted, otherwise);

    private async Task OpenAsync(Func<CancellationToken, Task<SongAlbum?>> find, Func<bool>? wanted, Action? otherwise)
    {
        _finding?.Cancel();
        using var finding = new CancellationTokenSource(Longest, clock);
        _finding = finding;
        SnackbarMessage? looking = null;
        SongAlbum? album = null;
        var text = ShellTexts.AlbumNotFound;
        try
        {
            var search = Task.Run(() => find(finding.Token), finding.Token);
            if (otherwise is null && await Task.WhenAny(search, Task.Delay(Quiet, clock)) != search)
                messages.Show(looking = new(ShellTexts.LookingForAlbum));
            album = await search;
        }
        catch (Exception exception) when (exception is OperationCanceledException || DiscographyDownloads.IsSourceFailure(exception))
        {
            logger.LogInformation("The album of a track was not found ({Error}).", exception.GetType().Name);
            text = ShellTexts.AlbumUnavailable;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The album of a track could not be looked up.");
            text = ShellTexts.AlbumUnavailable;
        }

        if (looking is not null)
            messages.Dismiss(looking);
        // Another album was asked for meanwhile, or the page that asked is gone.
        if (_finding != finding)
            return;
        _finding = null;
        if (wanted?.Invoke() == false)
            return;
        if (album is not null)
            navigator.Open(new NetworkAlbumRef(album.Id, album.Title, album.Artist, album.Source, album.ArtistId, album.ThumbnailUrl));
        else if (otherwise is not null)
            otherwise();
        else
            messages.Show(new(text));
    }
}
