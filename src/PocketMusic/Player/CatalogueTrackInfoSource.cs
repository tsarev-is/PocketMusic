using Avalonia.Media.Imaging;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback;

namespace PocketMusic.Player;

/// <summary>
/// Track facts from the playback catalogue and covers from the thumbnail cache.
/// </summary>
public sealed class CatalogueTrackInfoSource(IPlaybackCatalogue catalogue, ThumbnailCache thumbnails, ILogger<CatalogueTrackInfoSource> logger,
    NetworkCovers? network = null)
    : ITrackInfoSource
{
    /// <inheritdoc />
    public Task<IReadOnlyDictionary<long, PlaybackTrack>> GetTracksAsync(IReadOnlyList<long> trackIds)
    {
        return Task.Run(() => catalogue.GetTracks(trackIds));
    }

    /// <inheritdoc />
    public Task<Bitmap?> LoadCoverAsync(string? artworkHash, int size)
    {
        if (string.IsNullOrEmpty(artworkHash))
        {
            return Task.FromResult<Bitmap?>(null);
        }

        // Library rows already run their artwork port on a worker. Playback can request a cache hit on the UI thread.
        if (Thread.CurrentThread.IsThreadPoolThread && SynchronizationContext.Current == null)
            return ReadThumbnailAsync(artworkHash, size);
        return Task.Run(() => ReadThumbnailAsync(artworkHash, size));
    }

    private async Task<Bitmap?> ReadThumbnailAsync(string artworkHash, int size)
    {
        try
        {
            var path = await thumbnails.GetThumbnailAsync(artworkHash, size).ConfigureAwait(false)
                ?? (network is null ? null : await network.GetThumbnailAsync(artworkHash, size).ConfigureAwait(false));
            return path == null ? null : new Bitmap(path);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogDebug(exception, "Cover {Hash} could not be shown.", artworkHash);
            return null;
        }
    }
}
