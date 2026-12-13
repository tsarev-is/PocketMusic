using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources;

/// <summary>
/// The pictures of network search results (covers, avatars, and video frames).
/// </summary>
public interface IArtworkSource
{
    /// <summary>
    /// Gets the picture of a result: from the memory of the screen when it is there, otherwise from the network.
    /// </summary>
    /// <param name="intent">
    /// The intent of the search or restored artwork, or <see langword="null"/> to read only cached pictures.
    /// </param>
    /// <param name="url">
    /// The address that the source gave for the result.
    /// </param>
    /// <param name="sizePx">
    /// The size that the row needs, in pixels; the source is asked for no more.
    /// </param>
    /// <param name="token">
    /// Cancels the load: the screen goes away or the next search starts.
    /// </param>
    /// <returns>
    /// The encoded picture, or <see langword="null"/> when there is none (switched off, offline, refused or not an image).
    /// </returns>
    Task<byte[]?> LoadAsync(OutboundIntent? intent, string url, int sizePx, CancellationToken token);
}
