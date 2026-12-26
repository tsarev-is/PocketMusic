using Avalonia.Media.Imaging;
using PocketMusic.Core.Playback;
using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.Player;

/// <summary>
/// Where a track menu was opened from.
/// </summary>
public enum TrackMenuContext
{
    /// <summary>
    /// The mini player or «Сейчас играет».
    /// </summary>
    NowPlaying,

    /// <summary>
    /// A row of the queue.
    /// </summary>
    Queue,

    /// <summary>
    /// A track in search results.
    /// </summary>
    Search,
}

/// <summary>
/// Shows the menu of a track (built by the library screens).
/// </summary>
public interface ITrackMenuPresenter
{
    /// <summary>
    /// Shows the menu.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <param name="context">
    /// Where it was opened from.
    /// </param>
    void Show(long trackId, TrackMenuContext context);

    /// <summary>
    /// Asks for the playlist the track is added to.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    void ChoosePlaylist(long trackId);

    /// <summary>
    /// Reads the actions of a track for the menu of its row in the queue, which has actions of its own above them.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <param name="played">
    /// Whether the track has played already: only then it can be put into the queue again.
    /// </param>
    /// <param name="host">
    /// Where the menu stands.
    /// </param>
    /// <param name="show">
    /// Takes the groups of actions; none for a track that is gone.
    /// </param>
    void ReadForQueue(long trackId, bool played, SheetHost host, Action<IReadOnlyList<IEnumerable<MenuAction>>> show);
}

/// <summary>
/// Opens the sheet «О треке» for a track (the item «Подробнее о треке» of the track menu uses it).
/// </summary>
public interface ITrackDetailsPresenter
{
    /// <summary>
    /// Opens the sheet.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    void Show(long trackId);
}

/// <summary>
/// The system share sheet for text (<c>ACTION_SEND</c>, <c>text/plain</c>).
/// </summary>
public interface IShareText
{
    /// <summary>
    /// Opens the share sheet.
    /// </summary>
    /// <param name="text">
    /// The text.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the sheet could not open.
    /// </returns>
    bool Share(string text);

    /// <summary>
    /// Opens the share sheet and runs actions only when the owner has sent the text to an app and not closed the sheet.
    /// </summary>
    /// <param name="text">
    /// The text.
    /// </param>
    /// <param name="sent">
    /// Runs when an app was chosen.
    /// </param>
    /// <param name="returned">
    /// Runs after that when this app is in front again: a message shown earlier would pass behind the sheet.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the sheet could not open.
    /// </returns>
    bool Share(string text, Action sent, Action returned)
    {
        if (!Share(text))
            return false;
        sent();
        returned();
        return true;
    }
}

/// <summary>
/// The clipboard of a computer, which has no share sheet: the app itself says that the text is there.
/// </summary>
public interface ICopyText
{
    /// <summary>
    /// Puts a text on the clipboard. Called on the UI thread.
    /// </summary>
    /// <param name="text">
    /// The text.
    /// </param>
    /// <returns>
    /// Whether the clipboard took it.
    /// </returns>
    Task<bool> CopyAsync(string text);
}

/// <summary>
/// The system share sheet for a picture (<c>ACTION_SEND</c>, <c>image/png</c>).
/// </summary>
public interface IShareImage
{
    /// <summary>
    /// Opens the share sheet. The receiving app may read this one file and nothing else.
    /// </summary>
    /// <param name="path">
    /// The picture in the folder of <see cref="PocketMusic.Core.Platform.SharedImageFiles"/>.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the sheet could not open.
    /// </returns>
    bool Share(string path);
}

/// <summary>
/// Titles, artists, durations and covers of the tracks the player shows.
/// </summary>
public interface ITrackInfoSource
{
    /// <summary>
    /// Reads tracks off the UI thread.
    /// </summary>
    /// <param name="trackIds">
    /// Track IDs.
    /// </param>
    /// <returns>
    /// The tracks found.
    /// </returns>
    Task<IReadOnlyDictionary<long, PlaybackTrack>> GetTracksAsync(IReadOnlyList<long> trackIds);

    /// <summary>
    /// Loads a cover thumbnail.
    /// </summary>
    /// <param name="artworkHash">
    /// SHA-256 of the cover.
    /// </param>
    /// <param name="size">
    /// Thumbnail size.
    /// </param>
    /// <returns>
    /// The bitmap, or <see langword="null"/> for the placeholder.
    /// </returns>
    Task<Bitmap?> LoadCoverAsync(string? artworkHash, int size);
}

/// <summary>
/// The actions at the end of the sheet «О треке» that work on the file of a track. The library health change provides them; while
/// nothing does, the sheet shows both entries as unavailable.
/// </summary>
public interface ITrackFileActions
{
    /// <summary>
    /// «Найти копию лучше».
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    void FindBetterCopy(long trackId);

    /// <summary>
    /// «Изменить теги».
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    void EditTags(long trackId);

    /// <summary>
    /// Whether the track is marked «Искать лучше в Soulseek».
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <returns>
    /// The mark, or <see langword="null"/> when Soulseek is not used.
    /// </returns>
    Task<bool?> ReadMarkAsync(long trackId) => Task.FromResult<bool?>(null);

    /// <summary>
    /// Marks the track «Искать лучше в Soulseek» or takes the mark away.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <param name="marked">
    /// The mark.
    /// </param>
    /// <returns>
    /// The mark now.
    /// </returns>
    Task<bool> MarkAsync(long trackId, bool marked) => Task.FromResult(false);
}

/// <summary>
/// The file actions at the end of the menu of an album: «Найти копию лучше», «Дополнить альбом», «Изменить теги».
/// </summary>
public interface IAlbumFileActions
{
    /// <summary>
    /// «Найти копию лучше» for the whole album.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    void FindBetterCopy(long releaseId);

    /// <summary>
    /// «Дополнить альбом».
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    void Complete(long releaseId);

    /// <summary>
    /// «Изменить теги» of the album.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    void EditTags(long releaseId);
}

/// <summary>
/// What the sheet «О треке» can do beyond showing: open a page of the library, start «В плейлист...», and the file actions.
/// </summary>
/// <param name="Open">
/// Opens a page in the stack of the current tab; the caller closes the sheet and «Сейчас играет».
/// </param>
/// <param name="AddToPlaylist">
/// «В плейлист...» for the track of the sheet.
/// </param>
/// <param name="FileActions">
/// «Найти копию лучше» and «Изменить теги», when something provides them.
/// </param>
public sealed record TrackSheetActions(Action<PocketMusic.Shell.NavRef>? Open = null, Action<long>? AddToPlaylist = null, ITrackFileActions? FileActions = null);
