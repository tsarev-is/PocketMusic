using Avalonia.Media.Imaging;
using PocketMusic.Core.Playback;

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
