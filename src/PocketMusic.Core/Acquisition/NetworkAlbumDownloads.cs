using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// How the download of a network album ended.
/// </summary>
/// <param name="Queued">
/// How many tracks were queued (including those that wait for the choice).
/// </param>
/// <param name="Skipped">
/// How many tracks no copy fits, so they were left out.
/// </param>
/// <param name="Unavailable">
/// Whether the album page could not be read; nothing was queued.
/// </param>
public sealed record AlbumDownloadResult(int Queued, int Skipped, bool Unavailable);

/// <summary>
/// Downloads an album of the network from its page: every track of the edition is a known target, so each one goes through stage 1
/// (the version and the artist must match) and a live or remix substitute of an original never reaches the queue.
/// </summary>
/// <param name="albums">
/// The album pages.
/// </param>
/// <param name="search">
/// The YouTube Music search, for the tracks that the page gives without a recording.
/// </param>
/// <param name="downloads">
/// The downloads.
/// </param>
public sealed class NetworkAlbumDownloads(YouTubeAlbums albums, YouTubeMusicSearch search, DownloadCoordinator downloads)
{
    private const string SourceName = "YouTubeMusic";

    /// <summary>
    /// Downloads an album.
    /// </summary>
    /// <param name="browseId">
    /// The ID of the album page.
    /// </param>
    /// <param name="title">
    /// The title shown when the page does not tell it.
    /// </param>
    /// <param name="artist">
    /// The artist shown when the page does not tell it.
    /// </param>
    /// <param name="token">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// How it ended.
    /// </returns>
    public async Task<AlbumDownloadResult> DownloadAsync(string browseId, string title, string? artist, CancellationToken token = default)
    {
        var edition = await albums.OpenAsync(browseId, token).ConfigureAwait(false);
        if (edition is null || edition.Tracks.Count == 0)
            return new AlbumDownloadResult(0, 0, true);

        var albumTitle = edition.Title ?? title;
        var albumArtist = edition.Artist ?? artist;
        var children = new List<DownloadRequest>();
        var skipped = 0;
        for (var i = 0; i < edition.Tracks.Count; i++)
        {
            var position = i + 1;
            var track = edition.Tracks[i];
            var child = string.IsNullOrWhiteSpace(track.Title) ? null : await ChildAsync(track, position, albumTitle, albumArtist, edition.Year, token).ConfigureAwait(false);
            if (child is null)
                skipped++;
            else
                children.Add(child);
        }

        if (children.Count == 0)
            return new AlbumDownloadResult(0, skipped, false);

        var owner = new DownloadItem(SourceName, browseId, "https://music.youtube.com/browse/" + Uri.EscapeDataString(browseId),
            albumArtist is null ? albumTitle : albumArtist + " — " + albumTitle, albumArtist, albumTitle)
        {
            Link = new LinkMetadata(LinkType.Album, albumArtist, edition.Year, Available: children.Count, Total: edition.Tracks.Count),
        };
        await downloads.EnqueueAsync(new DownloadRequest(DownloadKind.Album, owner, children)).ConfigureAwait(false);
        return new AlbumDownloadResult(children.Count, skipped, false);
    }

    private async Task<DownloadRequest?> ChildAsync(EditionTrack track, int position, string albumTitle, string? artist, int? year, CancellationToken token)
    {
        var title = track.Title!;
        var query = new MatchQuery(title, artist is null ? [] : [artist], track.DurationMs);
        IEnumerable<NormalizedCopy> copies;
        if (track.VideoId is { Length: > 0 } videoId)
        {
            // The page names the recording itself: it is a candidate like any other and passes the same stage 1.
            copies = [ResultNormalizer.Normalize(new RawResult(RawKind.Track, SourceName, videoId, title, artist is null ? [] : [artist], albumTitle, track.DurationMs, 1.0))];
        }
        else
        {
            var raws = await search.FindCopiesAsync(string.Join(' ', new[] { artist, title }.Where(s => !string.IsNullOrWhiteSpace(s))), OutboundIntent.FindSelectedCopies, token)
                .ConfigureAwait(false);
            copies = raws.Select(ResultNormalizer.Normalize);
        }

        var decision = KnownTargetMatcher.Decide(query, copies);
        if (NetworkDownloads.Target(title, artist, albumTitle, track.DurationMs, decision) is not { } request)
            return null;
        return request with
        {
            Item = request.Item with
            {
                Index = position,
                Link = new LinkMetadata(LinkType.Track, artist, year, position, Matched: true),
            },
        };
    }
}
