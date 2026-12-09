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

        var path = thumbnails.GetPath(artworkHash, size);
        if (!File.Exists(path))
        {
            // A cover not rendered yet: render it now and show it once it is ready.
            thumbnails.Enqueue([artworkHash]);
            await thumbnails.Idle.ConfigureAwait(false);
            if (!File.Exists(path))
            {
                return null;
            }
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            return new Bitmap(new MemoryStream(bytes));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogDebug(exception, "Cover {Path} could not be shown.", path);
            return null;
        }
    }
}
