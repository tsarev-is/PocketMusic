using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// Downloads one track chosen in the network search. The copy of the card is the start: when it is a video, the release audio of the
/// same recording (the song of the album) is taken instead, and the title, album, year and track number that the app matched go into
/// the job, so that the title of the video never reaches the tags or the file name.
/// </summary>
/// <param name="search">
/// The YouTube Music search, for the copies of the recording.
/// </param>
/// <param name="albums">
/// The album pages, for the year and the track number.
/// </param>
/// <param name="downloads">
/// The downloads.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
public sealed class NetworkTrackDownloads(YouTubeMusicSearch search, YouTubeAlbums albums, DownloadCoordinator downloads, ILogger<NetworkTrackDownloads> logger)
{
    /// <summary>
    /// Enqueues the download of a copy.
    /// </summary>
    /// <param name="shown">
    /// The copy of the card at the moment of the tap.
    /// </param>
    /// <param name="token">
    /// Cancels the look-ups that come before the job.
    /// </param>
    /// <param name="exposureId">
    /// The shown recommendation the copy stands for (<c>exposure.id</c>); the finished download is credited to it.
    /// </param>
    /// <returns>
    /// The job.
    /// </returns>
    public async Task<long> DownloadAsync(NormalizedCopy shown, CancellationToken token = default, long? exposureId = null)
    {
        var copy = shown.Raw.Officiality < 1.0 ? await ReleaseAudioAsync(shown, token).ConfigureAwait(false) ?? shown : shown;
        var request = NetworkDownloads.Track(copy with { TargetIsrc = shown.TargetIsrc });
        if (await EditionAsync(copy, token).ConfigureAwait(false) is { } edition)
        {
            request = request with
            {
                Item = request.Item with
                {
                    Album = edition.Album.Title ?? request.Item.Album,
                    Artwork = DownloadArtwork.Combine(DownloadArtwork.YouTubeAlbum(copy.Raw.AlbumId!, edition.Album), request.Item.Artwork),
                    Link = request.Item.Link! with { AlbumArtist = edition.Album.Artist, Year = edition.Album.Year ?? copy.Raw.Year, TrackNumber = edition.Number },
                },
            };
        }

        // The count belongs to the copy that was recommended; another source counts differently.
        if (exposureId is { } exposure)
            request = request with { Recommendation = new RecommendedDownload(exposure, shown.Raw.Source == copy.Raw.Source ? shown.Raw.Popularity : null) };
        return await downloads.EnqueueAsync(request).ConfigureAwait(false);
    }

    private sealed record Edition(AlbumEdition Album, int? Number);

    // The song of the album that is the same recording as the video the owner chose; null when the search does not know one.
    private async Task<NormalizedCopy?> ReleaseAudioAsync(NormalizedCopy shown, CancellationToken token)
    {
        try
        {
            var query = string.Join(' ', new[] { shown.Artists.FirstOrDefault(), shown.Title }.Where(p => !string.IsNullOrWhiteSpace(p)));
            var raws = await search.FindCopiesAsync(query, OutboundIntent.FindSelectedCopies, token).ConfigureAwait(false);
            return raws.Select(ResultNormalizer.Normalize)
                .Where(c => c.Raw.Officiality >= 1.0 && c.Raw.Ref != shown.Raw.Ref && RecordingClusterer.SameRecording(shown, c))
                .OrderBy(c => CopyRanking.Of(c.Raw), CopyRanking.Instance)
                .ThenBy(c => Math.Abs((c.Raw.DurationMs ?? 0) - (shown.Raw.DurationMs ?? 0)))
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is SourceSearchException or HttpRequestException or IOException or OperationCanceledException && !token.IsCancellationRequested)
        {
            logger.LogInformation("The release audio of the copy could not be looked up ({Error}); the copy of the card is downloaded.", ex.GetType().Name);
            return null;
        }
    }

    // The page of the album of the copy: its title, year and the place of the recording on it.
    private async Task<Edition?> EditionAsync(NormalizedCopy copy, CancellationToken token)
    {
        if (copy.Raw.AlbumId is not { Length: > 0 } albumId)
            return null;
        try
        {
            if (await albums.ReadAsync(albumId, OutboundIntent.SelectedDownload(false), token).ConfigureAwait(false) is not { } edition)
                return null;
            var at = edition.Tracks.ToList().FindIndex(t => t.VideoId == copy.Raw.Id);
            if (at < 0)
                at = edition.Tracks.ToList().FindIndex(t => t.Title is { } title && RecordingMatcher.TitleSimilarity(title, copy.Title) >= RecordingClusterer.TitleThreshold);
            return at < 0 ? null : new Edition(edition, at + 1);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Text.Json.JsonException)
        {
            logger.LogInformation("The page of the album could not be read ({Error}).", ex.GetType().Name);
            return null;
        }
    }
}
