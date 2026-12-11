using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Core.Acquisition.Discography;

/// <summary>
/// Resolves source copies for individual positions of an online edition.
/// </summary>
public static class EditionTrackCopies
{
    /// <summary>
    /// Checks whether a missing recording can be looked up for this edition.
    /// </summary>
    /// <param name="edition">
    /// The selected edition.
    /// </param>
    /// <returns>
    /// Whether recording lookup is supported.
    /// </returns>
    public static bool CanFind(DiscographyEdition edition) => edition.IsMusicBrainz || edition.Source is "YouTube" or "YouTubeMusic";

    /// <summary>
    /// Builds a copy from the source recording listed on the album.
    /// </summary>
    /// <param name="edition">
    /// The selected edition.
    /// </param>
    /// <param name="track">
    /// The track at the selected position.
    /// </param>
    /// <returns>
    /// The source copy, or null when the row has no usable source address.
    /// </returns>
    public static NormalizedCopy? Direct(DiscographyEdition edition, DiscographyTrack track)
    {
        if (track.SoundCloudCopy is { } copy)
            return ResultNormalizer.Normalize(copy with { Album = edition.Title, StreamAvailable = track.StreamAvailable });
        if (track.VideoId is not { Length: > 0 } id || track.SourceUrl is null && edition.Source is not ("YouTube" or "YouTubeMusic"))
            return null;

        var bandcamp = edition.Source == SourceIds.Bandcamp;
        var raw = new RawResult(RawKind.Track, edition.Source, id, track.Title, [track.Artist ?? edition.Artist],
            edition.Title, track.DurationMs, 1)
        {
            Url = track.SourceUrl, ReleaseUrl = edition.SourceUrl, StreamAvailable = track.StreamAvailable,
            ArtistId = edition.SourcePageId, AlbumId = bandcamp && edition.SourceType != "a" ? null : edition.SourceId ?? edition.Id,
            SourcePage = BandcampAddresses.HomePage(edition.SourceUrl),
            Format = bandcamp ? BandcampClient.Mp3 : null,
        };
        return ResultNormalizer.Normalize(raw);
    }

    /// <summary>
    /// Reads the source recording from the album row or its stored download selection.
    /// </summary>
    /// <param name="edition">
    /// The selected edition.
    /// </param>
    /// <param name="track">
    /// The track at the selected position.
    /// </param>
    /// <param name="job">
    /// The download job for this position, if available.
    /// </param>
    /// <returns>
    /// The identified copy, or null when a lookup is still needed.
    /// </returns>
    public static NormalizedCopy? FromPosition(DiscographyEdition edition, DiscographyTrack track, DownloadJob? job)
    {
        if (Direct(edition, track) is { } direct) return direct;
        // Album children already carry the copy matched to this position, including an explicit version choice.
        if (job is not { Source: { } source, SourceId: { Length: > 0 } id, Url: { } url } ||
            job.Discography?.Position != track.Position || job.Reason is DownloadReason.Unavailable or DownloadReason.NoMatchingCopy)
            return null;
        return ResultNormalizer.Normalize(new(RawKind.Track, source, id, track.Title, [track.Artist ?? edition.Artist],
            edition.Title, track.DurationMs, 1) { Url = url, ArtistId = job.Link?.BandId, AlbumId = job.Link?.ReleaseId });
    }

    internal static async Task<DownloadRequest?> FindAsync(YouTubeMusicSearch search, DiscographyEdition edition,
        DiscographyTrack track, CancellationToken token) =>
        NetworkDownloads.Target(track.Title, track.Artist ?? edition.Artist, edition.Title, track.DurationMs,
            await DecideAsync(search, edition, track, token).ConfigureAwait(false));

    internal static async Task<TargetDecision> DecideAsync(YouTubeMusicSearch search, DiscographyEdition edition,
        DiscographyTrack track, CancellationToken token)
    {
        var artist = track.Artist ?? edition.Artist;
        var found = await search.FindCopiesAsync(artist + " " + track.Title, OutboundIntent.FindSelectedCopies, token).ConfigureAwait(false);
        var copies = found.Where(c => c.StreamAvailable != false &&
            (track.DurationMs is null || DiscographyMatching.DurationMatches(track.DurationMs, c.DurationMs)) &&
            RecordingMatcher.VersionOf(c.Title) == RecordingMatcher.VersionOf(track.Title)).Select(ResultNormalizer.Normalize).ToList();
        var target = new MatchQuery(track.Title, [artist], track.DurationMs);
        var album = KnownTargetMatcher.Decide(target, copies.Where(c => c.Raw.Album is { } title &&
            DiscographyMatching.AlbumKey(title) == DiscographyMatching.AlbumKey(edition.Title)));
        return album.Outcome == TargetOutcome.Accept ? album : KnownTargetMatcher.Decide(target, copies);
    }
}
