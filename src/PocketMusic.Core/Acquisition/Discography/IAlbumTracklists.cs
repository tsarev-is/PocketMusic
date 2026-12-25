using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Acquisition.Discography;

/// <summary>
/// The tracklists of the albums of YouTube Music.
/// </summary>
public interface IAlbumTracklists
{
    /// <summary>
    /// Reads the tracks of an album, from the cache while it is fresh.
    /// </summary>
    /// <param name="id">
    /// The ID of the album page or of its playlist.
    /// </param>
    /// <param name="intent">
    /// The label of the request.
    /// </param>
    /// <param name="token">
    /// Cancels the request.
    /// </param>
    /// <returns>
    /// The tracks with their places on the album; none when the page has none.
    /// </returns>
    Task<IReadOnlyList<AlbumCopyTrack>> ReadAsync(string id, OutboundIntent intent, CancellationToken token);
}
