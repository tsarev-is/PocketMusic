using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// The covers of the tracks from the network. A track names its cover by a key in place of the hash of a cover of the library, so the player,
/// the queue, the notification and the widget show it as any other one. The picture is read once, by the same rules as the sound of the track,
/// and kept among the thumbnails.
/// </summary>
public sealed class NetworkCovers(IArtworkSource pictures, INetworkTrackAccess access, Func<bool> wifiOnly, ThumbnailCache thumbnails)
{
    private static readonly ConcurrentDictionary<string, (string TrackId, string Url)> Known = new(StringComparer.Ordinal);

    /// <summary>
    /// The key of the cover of a track.
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <returns>
    /// The key, or <see langword="null"/> when the track came without a picture.
    /// </returns>
    internal static string? KeyOf(NetworkTrack track)
    {
        if (track.Copy?.ThumbnailUrl is not { Length: > 0 } url || !Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            return null;
        }

        var key = "network-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
        Known[key] = (track.Id, url);
        return key;
    }

    /// <summary>
    /// Finds the thumbnail of a cover, and reads the picture from the network when it is not on the phone.
    /// </summary>
    /// <param name="key">
    /// What <see cref="KeyOf"/> gave.
    /// </param>
    /// <param name="size">
    /// One of <see cref="ThumbnailSizes"/>.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the wait.
    /// </param>
    /// <returns>
    /// The path, or <see langword="null"/>: the placeholder stays.
    /// </returns>
    public async Task<string?> GetThumbnailAsync(string key, int size, CancellationToken cancellationToken = default)
    {
        if (!Known.TryGetValue(key, out var cover))
        {
            return null;
        }

        var path = thumbnails.GetPath(key, size);
        if (File.Exists(path))
        {
            return path;
        }

        if (access.Refusal != NetworkTrackRefusal.None)
        {
            return null;
        }

        var intent = OutboundIntent.NetworkTrack(cover.TrackId, wifiOnly(), Guid.NewGuid());
        return await pictures.LoadAsync(intent, cover.Url, size, cancellationToken).ConfigureAwait(false) is { } bytes
            ? await thumbnails.SaveAsync(key, size, bytes, cancellationToken).ConfigureAwait(false) : null;
    }
}
