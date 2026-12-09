using Avalonia.Media.Imaging;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Playback;

namespace PocketMusic.Player;

/// <summary>
/// Track facts from the playback catalogue and covers from the thumbnail cache.
/// </summary>
public sealed class CatalogueTrackInfoSource(IPlaybackCatalogue catalogue, ThumbnailCache thumbnails, ILogger<CatalogueTrackInfoSource> logger)
    : ITrackInfoSource
{
    /// <inheritdoc />
    public Task<IReadOnlyDictionary<long, PlaybackTrack>> GetTracksAsync(IReadOnlyList<long> trackIds)
    {
        return Task.Run(() => catalogue.GetTracks(trackIds));
    }

    /// <inheritdoc />
    public async Task<Bitmap?> LoadCoverAsync(string? artworkHash, int size)
    {
        if (string.IsNullOrEmpty(artworkHash))
        {
            return null;
        }

        try
        {
            var path = await thumbnails.GetThumbnailAsync(artworkHash, size).ConfigureAwait(false);
            if (path == null) return null;
            var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            return new Bitmap(new MemoryStream(bytes));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogDebug(exception, "Cover {Hash} could not be shown.", artworkHash);
            return null;
        }
    }
}
