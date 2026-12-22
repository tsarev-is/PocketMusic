using Microsoft.Data.Sqlite;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Index;

namespace PocketMusic.Core.Metadata.CoverArt;

/// <summary>
/// Repairs missing download artwork and rechecks suspect legacy covers.
/// </summary>
public sealed class DownloadCoverRepair(LibraryDbWriter writer, ExternalServices services, DownloadCoverService covers,
    AlbumCoverPublisher publisher, LibraryEvents events, DownloadJobStore downloads, CoverArtClient cache)
{
    private const string StartedKey = "download_artwork.legacy_checked";
    private const string SinglesKey = "download_artwork.legacy_standalone_tracks";
    private const string SplitKey = "download_artwork.split_albums";

    internal async Task PrepareAsync(CancellationToken token)
    {
        var consent = services.CoverFromSourcesEnabled;
        var done = await writer.Database.ReadAsync(c =>
            HasRun(c, SinglesKey) && HasRun(c, SplitKey) && (!consent || HasRun(c, StartedKey)), token).ConfigureAwait(false);
        if (done)
            return;

        var updated = await writer.ExecuteAsync(c =>
        {
            var tracks = new List<long>();
            if (!HasRun(c, SinglesKey))
            {
                tracks = GroupStandaloneTracks(c);
                MarkRun(c, SinglesKey);
            }
            if (!HasRun(c, SplitKey))
            {
                tracks.AddRange(GatherSplitAlbums(c));
                MarkRun(c, SplitKey);
            }
            if (services.CoverFromSourcesEnabled && !HasRun(c, StartedKey))
            {
                MarkSharedCovers(c);
                MarkRun(c, StartedKey);
            }

            return tracks;
        }, token).ConfigureAwait(false);

        if (updated.Count > 0)
            events.Raise(new LibraryChange(updated, LibraryChangeKind.Updated));
    }

    private static bool HasRun(SqliteConnection c, string key) =>
        c.Scalar<string>("SELECT value FROM app_state WHERE key=@key", ("@key", key)) == "1";

    private static void MarkRun(SqliteConnection c, string key) =>
        c.Execute("INSERT INTO app_state (key,value) VALUES (@key,'1')", ("@key", key));

    private static void MarkSharedCovers(SqliteConnection c)
    {
        // A release-group cover may have been chosen with UseOtherEditionAsync.
        var shared = c.Query(
            """
            SELECT r.id, r.artwork_id, o.ref FROM release r JOIN cover_origin o ON o.release_id=r.id AND o.artwork_id=r.artwork_id
            WHERE o.app_managed=1 AND o.replaced_artwork_id IS NULL AND o.provider IN ('ytmusic','bandcamp','caa')
                AND EXISTS (SELECT 1 FROM release other WHERE other.artwork_id=r.artwork_id AND other.id<>r.id)
            """, r => (Release: r.GetInt64(0), Artwork: r.GetInt64(1), Reference: r.GetStringOrNull(2)));
        foreach (var group in shared.GroupBy(r => r.Artwork))
        {
            var releases = group.Select(r => (r.Release, Identity: Read(c, r.Release, r.Reference, recheckShared: true)?.Identity))
                .Where(r => r.Identity is not null).ToList();
            if (releases.Select(r => r.Identity).Distinct().Take(2).Count() < 2)
                continue;
            foreach (var (release, _) in releases)
                c.Execute("UPDATE release SET download_cover_repair=@art WHERE id=@release", ("@art", group.Key), ("@release", release));
        }
    }

    private static IReadOnlyList<long> GatherSplitAlbums(SqliteConnection c)
    {
        var albums = ArtistAlbums.GatherSongs(c);
        if (albums.Count == 0)
            return [];
        var (list, parameters) = Sql.InList(albums);
        var tracks = c.Query($"SELECT id FROM track WHERE release_id IN {list} AND state='active'", r => r.GetInt64(0), parameters);
        SearchIndexWriter.RefreshTracks(c, tracks);
        SearchIndexWriter.RefreshReleases(c, albums);
        return tracks;
    }

    private static List<long> GroupStandaloneTracks(SqliteConnection c)
    {
        var tracks = c.Query(
            """
            SELECT t.id, coalesce(t.title_override, rec.title), a.name, t.added_at, j.source, j.source_id,
                   j.artwork_json, j.album, j.link_json, j.parent_id
            FROM track t JOIN recording rec ON rec.id=t.recording_id
            JOIN download_job j ON j.track_id=t.id AND j.state='imported' AND j.superseded=0 AND j.reason IS NULL
            LEFT JOIN artist a ON a.id=(SELECT ra.artist_id FROM recording_credit ra WHERE ra.recording_id=rec.id ORDER BY ra.position LIMIT 1)
            WHERE t.release_id IS NULL AND t.state='active' AND j.source IS NOT NULL AND j.source_id IS NOT NULL
            ORDER BY j.id
            """, r => (Id: r.GetInt64(0), Title: r.GetString(1), Artist: r.GetStringOrNull(2), Added: r.GetInt64(3),
                Source: r.GetString(4), SourceId: r.GetString(5), Artwork: DownloadJobStore.ReadArtwork(r.GetStringOrNull(6)),
                Album: r.GetStringOrNull(7), Link: DownloadJobStore.ReadLink(r.GetStringOrNull(8)), Parent: r.GetInt64OrNull(9)))
            .Where(s => s.Album is null && DownloadArtwork.IsSingle(s.Artwork, s.Link, s.Parent))
            .DistinctBy(s => s.Id).ToList();
        var releases = new List<long>();
        foreach (var track in tracks)
        {
            var artist = track.Artist is { } name ? new ArtistRef(name, ArtistKind.Normal) :
                new ArtistRef(TrackDescriptor.UnknownArtistName, ArtistKind.Unknown);
            var descriptor = new TrackDescriptor { Title = track.Title, Album = track.Title, Artists = [artist], AlbumArtist = artist };
            var key = track.Artwork?.ReleaseKey ?? "track:" + track.Source + ":" + track.SourceId;
            var release = LibraryIndexer.FindOrCreateRelease(c, descriptor, TagSnapshot.Empty, track.Added, key)!.Value;
            c.Execute("UPDATE track SET release_id=@release WHERE id=@track", ("@release", release), ("@track", track.Id));
            LibraryIndexer.RecomputeReleaseArtwork(c, release);
            releases.Add(release);
        }
        var changed = tracks.Select(t => t.Id).ToList();
        if (changed.Count > 0)
        {
            SearchIndexWriter.RefreshTracks(c, changed);
            SearchIndexWriter.RefreshReleases(c, releases);
        }
        return changed;
    }

    internal async Task<bool> TryRefreshAsync(CoverAlbum album, OutboundIntent? grant, OutboundIntent? archiveIntent, CancellationToken token,
        bool afterSourceSearch = false)
    {
        if (grant is null || grant.OwnerCancellation.IsCancellationRequested)
            return false;

        var preview = album is { Managed: true, Small: true, Provider: "download-release", ReplacedArtworkId: null };
        var (input, recheck) = await writer.Database.ReadAsync(c =>
        {
            var recheck = (album.ArtworkId is null ||
                album is { Managed: true, ReplacedArtworkId: null } && album.Provider != "caa-group") &&
                c.Scalar<long>("SELECT coalesce(download_cover_repair=artwork_id,0) FROM release WHERE id=@id", ("@id", album.Id)) == 1;
            return (album.ArtworkId is null || recheck || preview ? Read(c, album.Id, album.Reference, recheck) : null, recheck);
        }, token).ConfigureAwait(false);
        if (input is null || afterSourceSearch != (!recheck && input.SearchFirst))
            return false;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, grant.OwnerCancellation);
        var attemptToken = linked.Token;
        var key = FormattableString.Invariant($"{album.Id}:{album.Mbid}:{album.ArtworkId}");
        if (await cache.IsDownloadRepairMissingAsync(key, attemptToken).ConfigureAwait(false))
            return recheck;

        var single = input.Single && album.Tracks.Select(t => t.Id).Distinct().Take(2).Count() == 1;
        var verifyAlbum = recheck && input.Artwork is { AlbumSource: "YouTube" or "YouTubeMusic", AlbumId: { } id } &&
            YouTubeCoverSource.IsAlbumId(id);
        var retryRequired = false;
        var source = await covers.PrepareAsync(input.Artwork, album.Mbid, input.Source, input.Id, single, grant, attemptToken, input.Pinned,
                verifyAlbum: verifyAlbum, retryRequired: () => retryRequired = true, archiveIntent: archiveIntent)
            .ConfigureAwait(false);
        if (source is null || preview && !recheck && source.Provider != "caa" && source.Image.Side <= album.Side)
        {
            if (!retryRequired)
                await cache.RememberMissingDownloadRepairAsync(key, attemptToken).ConfigureAwait(false);
            return recheck;
        }

        if (!await publisher.PublishManagedAsync(album.Id, source with { VerifiedReleaseId = album.Id }, album.Sha256, attemptToken,
                grant: grant, repairDownload: true).ConfigureAwait(false))
            return recheck;

        downloads.VerificationChanged();
        return true;
    }

    private sealed record Input(string? Source, string? Id, DownloadArtwork? Artwork, byte[]? Pinned = null, bool Single = false, bool SearchFirst = false)
    {
        internal string? Identity => Artwork?.ReleaseKey ?? (Source is not null && Id is not null ? Source + ":" + Id : null);
    }

    private static Input? Read(SqliteConnection c, long release, string? coverReference, bool recheckShared)
    {
        var releaseAlbum = c.Query(
            "SELECT source_edition, download_source_key FROM release WHERE id=@id",
            r => new[] { r.GetStringOrNull(0), r.GetStringOrNull(1), coverReference }
                .Select(AlbumIdFromKey).OfType<string>()
                .OrderByDescending(id => id.StartsWith("MPREb_", StringComparison.Ordinal)).FirstOrDefault(),
            ("@id", release)).SingleOrDefault();
        var jobs = c.Query(
            """
            SELECT j.source, j.source_id, j.url, j.artwork_json, parent.artwork_json, parent.url, parent.source_id, old.album_id, old.url,
                CASE WHEN json_extract(parent.link_json,'$.type')=@album OR parent.discography_json IS NOT NULL
                     THEN (SELECT count(*) FROM download_job child WHERE child.parent_id=parent.id AND child.superseded=0) END,
                CASE WHEN @shared=0 THEN old.bytes END, j.link_json, j.parent_id,
                coalesce(json_extract(j.discography_json,'$.edition.browseId'),json_extract(parent.discography_json,'$.edition.browseId'),
                         json_extract(j.discography_json,'$.edition.id'),json_extract(parent.discography_json,'$.edition.id')),
                coalesce(json_extract(j.discography_json,'$.edition.searchCoverUrl'),json_extract(parent.discography_json,'$.edition.searchCoverUrl')), j.album
            FROM track t JOIN download_job j ON j.track_id=t.id
            LEFT JOIN download_job parent ON parent.id=j.parent_id
            LEFT JOIN download_cover old ON old.job_id=coalesce(parent.id,j.id)
            WHERE t.release_id=@release AND t.state='active' AND j.state='imported' AND j.superseded=0 AND j.reason IS NULL
            ORDER BY (j.artwork_json IS NOT NULL OR parent.artwork_json IS NOT NULL) DESC, j.id DESC
            """, r => (Source: r.GetStringOrNull(0), Id: r.GetStringOrNull(1), Url: r.GetStringOrNull(2),
                Track: DownloadJobStore.ReadArtwork(r.GetStringOrNull(3)), Album: DownloadJobStore.ReadArtwork(r.GetStringOrNull(4)),
                ParentUrl: r.GetStringOrNull(5), ParentId: r.GetStringOrNull(6), Old: r.GetStringOrNull(7), OldUrl: r.GetStringOrNull(8), Count: r.GetInt32OrNull(9),
                Pinned: r.IsDBNull(10) ? null : (byte[])r.GetValue(10),
                Link: DownloadJobStore.ReadLink(r.GetStringOrNull(11)), Parent: r.GetInt64OrNull(12),
                BrowseId: r.GetStringOrNull(13), SearchCoverUrl: r.GetStringOrNull(14), AlbumTitle: r.GetStringOrNull(15)),
            ("@release", release), ("@album", (int)LinkType.Album), ("@shared", recheckShared));

        var inputs = jobs.Select(j =>
        {
            var browsable = new[] { j.BrowseId, j.Old, j.ParentId, AlbumIdOf(j.ParentUrl), AlbumIdOf(j.Url), releaseAlbum }
                .OfType<string>().FirstOrDefault(YouTubeCoverSource.IsAlbumId);
            var legacy = browsable is not null ? new DownloadArtwork("YouTubeMusic", browsable, !recheckShared && browsable == j.Old ? j.OldUrl : null, j.Count) :
                j.Count is not null ? new DownloadArtwork(TrackCount: j.Count) : null;
            var artwork = DownloadArtwork.Combine(DownloadArtwork.Combine(j.Album, j.Track), legacy);
            if (recheckShared && artwork is { AlbumSource: "YouTube" or "YouTubeMusic", AlbumId: { } albumId } &&
                YouTubeCoverSource.IsAlbumId(albumId))
                artwork = artwork with { AlbumUrl = j.SearchCoverUrl };
            var single = DownloadArtwork.IsSingle(artwork, j.Link, j.Parent);
            var searchFirst = single && j.Source is "YouTube" or "YouTubeMusic" && j.AlbumTitle is not null &&
                artwork is null;
            return new Input(j.Source, j.Id, artwork, artwork?.AlbumId == j.Old ? j.Pinned : null, single, searchFirst);
        }).ToList();
        if (inputs.Count > 0)
            return inputs.FirstOrDefault(input => input.Artwork?.ReleaseKey is not null) ?? inputs[0];

        // Source editions and file provenance can survive the download history.
        if (releaseAlbum is not null)
            return new("YouTubeMusic", null, new("YouTubeMusic", releaseAlbum));

        var provenance = c.Query(
            """
            SELECT p.source_id, p.url FROM track t JOIN track_file tf ON tf.track_id=t.id JOIN provenance p ON p.file_id=tf.file_id
            WHERE t.release_id=@release AND t.state='active' AND p.source='download' ORDER BY p.id DESC
            """, r => (Id: r.GetStringOrNull(0), Url: r.GetStringOrNull(1)), ("@release", release));
        foreach (var row in provenance)
        {
            var link = row.Url is null ? null : DownloadLinks.Parse(row.Url);
            var parts = row.Id?.Split(':', 2);
            var source = parts?.FirstOrDefault() ?? link?.Source;
            var id = parts is [_, var sourceId] ? sourceId : link is { Type: LinkType.Track } ? link.Id : null;
            var albumId = AlbumIdOf(row.Url);
            if (source is "YouTube" or "YouTubeMusic")
                return new(source, id, albumId is not null ? new("YouTubeMusic", albumId) : null, Single: albumId is null);
        }
        return null;
    }

    private static string? AlbumIdFromKey(string? key) =>
        key?.Split(':').LastOrDefault() is { } id && YouTubeCoverSource.IsAlbumId(id) ? id : null;

    private static string? AlbumIdOf(string? url) => url is not null && DownloadLinks.Parse(url) is { Type: LinkType.Album } album ? album.Id : null;
}
