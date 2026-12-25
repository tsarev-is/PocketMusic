using PocketMusic.Core.InternetRadio;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Podcasts;

namespace PocketMusic.Desktop.Playback;

/// <summary>
/// Opens the streams of the network for the player. The app sends every request itself, so that each one passes the permissions and
/// the journal; the player only reads the bytes.
/// </summary>
internal interface IStreamOpener
{
    /// <summary>
    /// Why YouTube does not give the audio of the open episode; <c>null</c> for any other failure.
    /// </summary>
    VideoFailure? EpisodeFailure { get; }

    /// <summary>
    /// Whether the audio of the open episode is another file now.
    /// </summary>
    bool HasEpisodeChanged { get; }

    /// <summary>
    /// Prepares the stream of a preview.
    /// </summary>
    /// <param name="item">
    /// The preview.
    /// </param>
    /// <returns>
    /// The address for the player.
    /// </returns>
    string Preview(PreviewItem item);

    /// <summary>
    /// Prepares the stream of an episode.
    /// </summary>
    /// <param name="episode">
    /// The episode.
    /// </param>
    /// <returns>
    /// The address for the player, or <c>null</c> when it is not permitted.
    /// </returns>
    string? Episode(Episode episode);

    /// <summary>
    /// Prepares the stream of a station.
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    /// <param name="generation">
    /// The number of the stream.
    /// </param>
    /// <returns>
    /// The address for the player.
    /// </returns>
    string Station(RadioStation station, long generation);

    /// <summary>
    /// Ends the open stream.
    /// </summary>
    void Close();
}
