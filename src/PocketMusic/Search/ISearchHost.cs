using Avalonia.Media.Imaging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Shell;

namespace PocketMusic.Search;

/// <summary>
/// What the search screen needs from the rest of the app: navigation, playing an object like its own page does, the track menu,
/// covers, messages and the confirmation sheet.
/// </summary>
public interface ISearchHost
{
    /// <summary>
    /// Raised (on any thread) when the library changed: tracks were added, hidden, trashed or removed, or a playlist changed.
    /// </summary>
    event Action? LibraryChanged;

    /// <summary>
    /// Opens a screen in the stack of the «Поиск» tab.
    /// </summary>
    /// <param name="target">
    /// The screen.
    /// </param>
    void Open(NavRef target);

    /// <summary>
    /// Reads the edition once when an otherwise matching album card lacks its track count.
    /// </summary>
    Task<Core.Acquisition.Discography.DiscographyEdition?> ReadEditionAsync(NetworkAlbumRef album, CancellationToken token);

    /// <summary>
    /// Whether a screen can open: the app has a page for it.
    /// </summary>
    /// <param name="target">
    /// The screen.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when <see cref="Open"/> shows a page for it.
    /// </returns>
    bool CanOpen(NavRef target) => true;

    /// <summary>
    /// Plays an artist, album, playlist or folder as «Играть» on its page does.
    /// </summary>
    /// <param name="target">
    /// The object.
    /// </param>
    /// <param name="title">
    /// Name of the object for «Играет из ...».
    /// </param>
    /// <returns>
    /// A task that completes when playback was asked to start.
    /// </returns>
    Task PlayAsync(NavRef target, string title);

    /// <summary>
    /// Opens the same menu as the library for a track.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    void ShowTrackMenu(long trackId);

    /// <summary>
    /// Opens the same album menu as the library.
    /// </summary>
    /// <param name="releaseId">
    /// Library release to show in the menu.
    /// </param>
    void ShowAlbumMenu(long releaseId);

    /// <summary>
    /// Adds a track to the end of the queue (swipe of a row).
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// A task that completes after the track was added.
    /// </returns>
    Task AddToEndAsync(long trackId);

    /// <summary>
    /// Loads a cover.
    /// </summary>
    /// <param name="cover">
    /// Hash of the cover.
    /// </param>
    /// <param name="size">
    /// Size in pixels.
    /// </param>
    /// <returns>
    /// The image, or <see langword="null"/>.
    /// </returns>
    Task<Bitmap?> LoadCoverAsync(string? cover, int size);

    /// <summary>
    /// Gets the cover hash used by playback for a track of the collection.
    /// </summary>
    /// <param name="trackId">
    /// The ID of the track in the collection.
    /// </param>
    /// <returns>
    /// The cover hash, or <see langword="null"/> when the track or its cover is unavailable.
    /// </returns>
    Task<string?> TrackArtworkHashAsync(long trackId) => Task.FromResult<string?>(null);

    /// <summary>
    /// Finds an album cover through the album catalog, using only saved data when requested.
    /// </summary>
    /// <param name="artist">
    /// The artist name supplied by the search result.
    /// </param>
    /// <param name="album">
    /// The album title supplied by the search result.
    /// </param>
    /// <param name="artworkIntent">
    /// The search's artwork permission and journal run, or <see langword="null"/> to read only from cache.
    /// </param>
    /// <param name="token">
    /// Cancels the lookup.
    /// </param>
    /// <returns>
    /// The path of the album cover, or <see langword="null"/> when no cover is available.
    /// </returns>
    Task<string?> FindAlbumCoverAsync(string artist, string album, OutboundIntent? artworkIntent, CancellationToken token) =>
        Task.FromResult<string?>(null);

    /// <summary>
    /// Loads the picture of a playlist without its own cover, as the library shows it (a mosaic or the cover of its tracks).
    /// </summary>
    /// <param name="playlistId">
    /// ID of the playlist.
    /// </param>
    /// <param name="size">
    /// Size in pixels.
    /// </param>
    /// <param name="covers">
    /// The hashes of the covers when they are known already.
    /// </param>
    /// <returns>
    /// The image, or <see langword="null"/> when its tracks have no covers.
    /// </returns>
    Task<Bitmap?> LoadPlaylistArtAsync(long playlistId, int size, IReadOnlyList<string>? covers = null) => Task.FromResult<Bitmap?>(null);

    /// <summary>
    /// Shows a message in the snackbar.
    /// </summary>
    /// <param name="text">
    /// The message.
    /// </param>
    void ShowMessage(string text);

    /// <summary>
    /// Asks the owner to confirm that the search history is cleared.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the owner confirmed; <see langword="false"/> when the sheet was closed without it.
    /// </returns>
    Task<bool> ConfirmClearHistoryAsync();

    /// <summary>
    /// Hides the on-screen keyboard.
    /// </summary>
    void HideKeyboard();

    /// <summary>
    /// Starts «Добавить файлы» of the import.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the import can be started from here.
    /// </returns>
    bool AddFiles();

    /// <summary>
    /// «Найти "..." в сети»: goes over to the search of the sources with the query in the field; nothing is sent by the switch itself.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the host has no such mode.
    /// </returns>
    bool FindInNetwork() => false;
}
