using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Sources.Bandcamp;

/// <summary>
/// Bandcamp removed or renamed the selected page.
/// </summary>
public sealed class BandcampPageNotFoundException : IOException;

/// <summary>
/// Adapts Bandcamp pages and releases to the shared discography and download models.
/// </summary>
public sealed class BandcampDiscography(BandcampClient client)
{
    internal async Task<IReadOnlyList<CatalogRelease>> CatalogAsync(string id, CancellationToken token)
    {
        if (await client.CatalogAsync(id, OutboundIntent.ArtistDiscography, token).ConfigureAwait(false) is not { } items)
            throw new BandcampPageNotFoundException();

        return items.Select(item => new CatalogRelease(Key(item.Type, item.Id), item.Title, ReleaseTypes.None, item.Date)
        {
            Source = SourceIds.Bandcamp, SourceId = item.Id, SourcePageId = item.BandId, SourceType = item.Type,
            Artist = item.Artist, ArtworkUrl = item.Artwork,
        }).DistinctBy(item => item.Id).ToList();
    }

    internal async Task<IReadOnlyList<CatalogRelease>> FindArtistAsync(string artist, CancellationToken token)
    {
        if (!client.IsEnabled)
            return [];
        var name = NameNormalizer.Normalize(artist);
        var results = await client.SearchResultsAsync(artist, OutboundIntent.ArtistDiscography, token, "b").ConfigureAwait(false);
        var pages = results.Where(r => !r.IsLabel && NameNormalizer.Normalize(r.Title) == name).DistinctBy(r => r.Id).Take(2).ToList();
        if (pages is not [var page])
            return [];
        var releases = await CatalogAsync(page.Id, token).ConfigureAwait(false);
        return releases.Where(r => NameNormalizer.Normalize(r.Artist ?? "") == name).ToList();
    }

    internal async Task<DiscographyEdition?> EditionAsync(CatalogRelease release, CancellationToken token)
    {
        if (release is not { SourcePageId: { } band, SourceId: { } id, SourceType: { } type })
            return null;
        var item = await client.ReleaseAsync(band, id, type, OutboundIntent.ArtistDiscography, token).ConfigureAwait(false);
        if (item is null)
            throw new BandcampPageNotFoundException();
        return new DiscographyEdition(release.Id, release.Id, item.Title, item.Artist, item.Date ?? release.Date, null, true,
            item.Tracks.Select((t, i) => new DiscographyTrack(i + 1, 1, t.Number, t.Title, t.DurationMs, VideoId: t.Id, Artist: t.Artist)
            {
                SourceUrl = t.Url ?? item.Url, StreamAvailable = t.Available,
            }).ToList(), CoverUrl: item.Artwork)
        {
            Source = SourceIds.Bandcamp, SourcePageId = band, SourceType = type, SourceId = id, SourceUrl = item.Url, FreeArchive = item.Free,
        };
    }

    /// <summary>
    /// Finds the albums of Bandcamp with the artist and the title of an edition of another catalog, as candidates of that album.
    /// </summary>
    /// <param name="edition">
    /// The edition of MusicBrainz or YouTube Music.
    /// </param>
    /// <param name="token">
    /// Cancels the lookup.
    /// </param>
    /// <returns>
    /// The albums with the tracks Bandcamp gives to listen; empty when the source is off or has nothing of the same name.
    /// </returns>
    internal async Task<IReadOnlyList<AlbumCopy>> AlbumCopiesAsync(DiscographyEdition edition, CancellationToken token)
    {
        if (!client.IsEnabled)
            return [];
        var artist = NameNormalizer.Normalize(edition.Artist);
        var title = NameNormalizer.Normalize(edition.Title);
        var results = await client.SearchResultsAsync(edition.Artist + " " + edition.Title, OutboundIntent.ArtistDiscography, token, "a")
            .ConfigureAwait(false);
        var copies = new List<AlbumCopy>();
        foreach (var album in results.Where(r => r is { Kind: RawKind.Album, ArtistId: not null } && NameNormalizer.Normalize(r.Title) == title &&
                     r.Artists.Any(a => NameNormalizer.Normalize(a) == artist)).DistinctBy(r => r.Id).Take(MaxAlbumCopies))
        {
            var release = await client.ReleaseAsync(album.ArtistId!, album.AlbumId ?? album.Id, "a", OutboundIntent.ArtistDiscography, token)
                .ConfigureAwait(false);
            var tracks = release?.Tracks.Select((t, i) => (Track: t, Index: i + 1)).Where(x => x.Track.Available)
                .Select(x => new AlbumCopyTrack(x.Index, x.Track.Id, x.Track.Title, x.Track.DurationMs) { Url = x.Track.Url ?? release.Url, Format = BandcampClient.Mp3 })
                .ToList();
            if (release is null || tracks is not { Count: > 0 })
                continue;
            copies.Add(new AlbumCopy(Key("a", release.Id), release.Title, release.Artist, tracks, 1, BandcampClient.Mp3, SourceIds.Bandcamp, IsPlaylist: false)
            {
                Page = new(release.Url, release.BandId, release.Id),
            });
        }
        return copies;
    }

    // Two albums of one name at most: a release and its deluxe edition; more would be another artist's.
    private const int MaxAlbumCopies = 2;

    /// <summary>
    /// Gives an album or single a unique catalog key.
    /// </summary>
    public static string Key(string type, string id) => SourceIds.Bandcamp + ":" + type + ":" + id;

    internal static IReadOnlyList<AlbumCandidate> Candidates(DiscographyEdition edition)
    {
        var tracks = edition.Tracks.Where(t => t.StreamAvailable == true && t.VideoId is not null)
            .Select(t => new AlbumCopyTrack(t.Position, t.VideoId!, t.Title, t.DurationMs)).ToList();
        return tracks.Count == 0 ? [] : [new(new AlbumCopy(edition.Id, edition.Title, edition.Artist, tracks, 1,
            BandcampClient.Mp3, SourceIds.Bandcamp, IsPlaylist: false),
            tracks.ToDictionary(t => t.Index), edition.Tracks.Count, tracks.Count(t => t.DurationMs is not null))];
    }

    internal static DownloadRequest Download(PreparedAlbum album, bool wifiOnly)
    {
        var edition = album.Edition with { CoverUrl = null };
        var job = new DiscographyJob(edition, Candidates: album.Candidates, CandidateIndex: album.Selected, EstimatedBytes: album.Estimate);
        var usable = edition.Tracks.Where(t => t.StreamAvailable == true).ToList();
        var parent = new DownloadItem(SourceIds.Bandcamp, edition.Id, null, edition.Title, edition.Artist, edition.Title,
            Quality: "MP3 128")
        {
            Discography = job,
            Artwork = new(SourceIds.Bandcamp, edition.Id, album.Edition.CoverUrl, edition.Tracks.Count),
            InitialReason = usable.Count == 0 ? DownloadReason.PurchaseRequired : DownloadReason.None,
            Link = new(LinkType.Album, Available: usable.Count, Total: edition.Tracks.Count),
        };
        var tracks = usable.Where(track => !album.Presence.HiddenMissing.ContainsKey(track.Position)).Select(track =>
        {
            var present = album.Presence.Tracks.GetValueOrDefault(track.Position);
            var child = new DownloadItem(SourceIds.Bandcamp, track.VideoId, track.SourceUrl, track.Title, track.Artist ?? edition.Artist,
                edition.Title, ExpectedDurationMs: track.DurationMs, ExpectedSize: DiscographyMatching.TrackEstimate(track.DurationMs, 128),
                Quality: "MP3 128")
            {
                InitialReason = present is null ? DownloadReason.None : DownloadReason.AlreadyInCollection,
                ExistingTrackId = present?.Id,
                Discography = new(Position: track.Position, Track: track),
                Link = new(LinkType.Track, edition.Artist, edition.Year, track.Number, "music_track", Container: "mp3", Bitrate: 128,
                    BandId: edition.SourcePageId, ReleaseId: edition.SourceType == "a" ? edition.SourceId : null,
                    SourcePage: BandcampAddresses.HomePage(edition.SourceUrl)),
            };
            return new DownloadRequest(DownloadKind.Track, child, WifiOnly: wifiOnly);
        }).ToList();
        return new(DownloadKind.Album, parent, tracks, wifiOnly);
    }
}
