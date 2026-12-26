using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// The songs that were downloaded from the page of a single while the library has the album they are on: the tracklist of the album at its source tells.
/// </summary>
public sealed partial class AlbumRegroups
{
    /// <summary>
    /// What a file moved by the tracklist of a source is marked with: the paired device is told of it.
    /// </summary>
    internal const string SourceEvidence = "source";

    private const string SinglesCohort = "singles:";
    private const string YouTubeMusic = "YouTubeMusic:";
    private const int TracksOfSingle = 3;
    private const int MaxPages = 60;

    // Two mixes of one song under one name differ by more than the rounding of a source.
    private const long SameLengthMs = 3000;

    // An album of the library with its page at the source.
    private sealed record PagedAlbum(long Id, string Page, string Title, string TitleNorm, string Artist, long ArtistId, string? Date, string? Mbid, string? GroupMbid,
        string? SourceEdition, int Discs, IReadOnlyList<PagedSong> Songs);

    private sealed record PagedSong(Row File, string TitleNorm, int? Number);

    private static string? PageOf(params string?[] keys) => keys.OfType<string>().Where(k => k.StartsWith(YouTubeMusic, StringComparison.Ordinal))
        .Select(k => k[YouTubeMusic.Length..]).FirstOrDefault(id => id.StartsWith("MPREb_", StringComparison.Ordinal) || id.StartsWith("OLAK5uy_", StringComparison.Ordinal));

    // The albums of the artists the library has more than one of: only there a single and its album can meet.
    private static IEnumerable<(string Key, IReadOnlyList<PagedAlbum> Albums)> Singles(SqliteConnection c, IReadOnlyList<Row> rows)
    {
        var files = rows.Where(r => r is { OwnAlbum: true, Primary: true, ReleaseId: not null }).ToLookup(r => r.ReleaseId!.Value);
        if (files.Count < 2)
        {
            return [];
        }

        var songs = c.Query("SELECT t.id, t.title_norm, t.track_no FROM track t JOIN release r ON r.id = t.release_id WHERE t.state = 'active' AND "
            + "(r.source_edition IS NOT NULL OR r.download_source_key IS NOT NULL)",
            r => (Id: r.GetInt64(0), Title: r.GetString(1), Number: r.GetInt32OrNull(2))).ToDictionary(t => t.Id);
        var albums = c.Query(
            """
            SELECT r.id, r.title, r.title_norm, a.name, a.id, r.date, r.mbid, g.mbid, r.source_edition, r.download_source_key, r.disc_count
            FROM release r JOIN artist a ON a.id = r.album_artist_id LEFT JOIN release_group g ON g.id = r.release_group_id
            WHERE r.hidden_at IS NULL AND a.kind = 'normal' AND (r.source_edition IS NOT NULL OR r.download_source_key IS NOT NULL)
            ORDER BY r.id
            """,
            r => PageOf(r.GetStringOrNull(9), r.GetStringOrNull(8)) is not { } page ? null : new PagedAlbum(r.GetInt64(0), page, r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetInt64(4), r.GetStringOrNull(5), r.GetStringOrNull(6), r.GetStringOrNull(7), r.GetStringOrNull(8), r.GetInt32(10),
                [.. files[r.GetInt64(0)].Where(f => songs.ContainsKey(f.TrackId)).Select(f => new PagedSong(f, songs[f.TrackId].Title, songs[f.TrackId].Number))]));
        return [.. albums.OfType<PagedAlbum>().Where(a => a.Songs.Count > 0).GroupBy(a => a.ArtistId)
            .Where(g => g.Count() > 1 && g.Any(a => a.Songs.Count <= TracksOfSingle))
            .Select(g => (SinglesCohort + g.Key.ToString(CultureInfo.InvariantCulture), (IReadOnlyList<PagedAlbum>)[.. g]))];
    }

    private string StampOf(IReadOnlyList<PagedAlbum> albums) => StampOf(albums, _services.IsEnabled(OutboundProvider.YouTubeMusic));

    private static string StampOf(IReadOnlyList<PagedAlbum> albums, bool youTube) => HashOf(string.Join('\n', albums.SelectMany(a => a.Songs.Select(s =>
        $"{a.Page}:{s.File.FileId}:{s.TitleNorm}:{s.File.Decided}")).Order(StringComparer.Ordinal)) + (youTube ? string.Empty : "\nwithout YouTube Music"));

    private static bool HasChangedSingles(SqliteConnection c, IReadOnlyList<Row> rows, IReadOnlyDictionary<string, string?> known) => Singles(c, rows).Any(g =>
        known.GetValueOrDefault(g.Key) is not { } stamp || stamp != StampOf(g.Albums, true) && stamp != StampOf(g.Albums, false));

    private IEnumerable<(string Key, string Stamp)> DueSingles(SqliteConnection c, IReadOnlyList<Row> rows, IReadOnlyDictionary<string, string?> known) =>
        _tracklists is null ? [] : Singles(c, rows).Where(g => !g.Albums.SelectMany(a => a.Songs).Any(s => s.File.IsWritten || s.File.InChange))
            .Select(g => (g.Key, Stamp: StampOf(g.Albums))).Where(g => known.GetValueOrDefault(g.Key) != g.Stamp);

    // The songs of one artist: each single whose songs are on an album the library has goes to that album.
    private async Task<int> LookAtSinglesAsync(long cohortId, string key, OutboundIntent intent, Func<bool>? mayGoOn, CancellationToken token)
    {
        var albums = await _writer.Database.ReadAsync(c => Singles(c, ReadRows(c)).FirstOrDefault(g => g.Key == key).Albums, token).ConfigureAwait(false);
        if (albums is null)
        {
            return 0;
        }

        var stamp = StampOf(albums);
        var gathered = 0;
        var complete = true;
        if (_tracklists is not null && _services.IsEnabled(OutboundProvider.YouTubeMusic))
        {
            try
            {
                (gathered, complete) = await JoinSinglesAsync(key, albums, intent, mayGoOn, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is PlaybackDeferredException or OutboundWifiRequiredException or UnauthorizedAccessException
                || DiscographyDownloads.IsSourceFailure(exception))
            {
                // The artist keeps the turn for the next pass.
                _logger.LogInformation($"The singles of cohort {cohortId} were not looked up ({exception.GetType().Name}).");
                return gathered;
            }
        }

        if (complete)
        {
            await SetStampAsync(cohortId, stamp, token).ConfigureAwait(false);
        }

        if (gathered > 0)
        {
            _signals?.Raise();
        }

        return gathered;
    }

    private async Task<(int Gathered, bool Complete)> JoinSinglesAsync(string key, IReadOnlyList<PagedAlbum> albums, OutboundIntent intent, Func<bool>? mayGoOn,
        CancellationToken token)
    {
        var pages = new Dictionary<string, IReadOnlyList<AlbumCopyTrack>>(StringComparer.Ordinal);
        foreach (var page in albums.Select(a => a.Page).Distinct(StringComparer.Ordinal).Take(MaxPages))
        {
            token.ThrowIfCancellationRequested();
            if (mayGoOn?.Invoke() == false)
            {
                return (0, false);
            }

            pages[page] = await _tracklists!.ReadAsync(page, intent, token).ConfigureAwait(false);
        }

        var gathered = 0;
        var complete = true;
        foreach (var single in albums.Where(a => a.Songs.Count <= TracksOfSingle && !a.Songs.Any(s => s.File.Decided)
            && pages.GetValueOrDefault(a.Page) is { Count: > 0 and <= TracksOfSingle }))
        {
            if (AlbumOf(single, albums, pages) is not var (album, places))
            {
                continue;
            }

            if (mayGoOn?.Invoke() == false)
            {
                return (gathered, false);
            }

            if (await PlanSingleAsync(key, single, album, places, pages[album.Page].Max(t => t.Index), token).ConfigureAwait(false) is not { } plan)
            {
                complete = false;
                continue;
            }

            var change = await _writer.ExecuteAsync(c => plan.Save(c, Now), token).ConfigureAwait(false);
            if (await RunAsync(change, mayGoOn, token).ConfigureAwait(false) == AlbumRun.Done)
            {
                gathered++;
            }
        }

        return (gathered, complete);
    }

    // The one album that has all songs of the single, each at a free place. Two albums that fit equally well leave the single as it is.
    private static (PagedAlbum Album, IReadOnlyList<AlbumCopyTrack> Places)? AlbumOf(PagedAlbum single, IReadOnlyList<PagedAlbum> albums,
        IReadOnlyDictionary<string, IReadOnlyList<AlbumCopyTrack>> pages)
    {
        var fitting = new List<(PagedAlbum Album, IReadOnlyList<AlbumCopyTrack> Places)>();
        foreach (var album in albums.Where(a => a.Id != single.Id && a.Page != single.Page && a.Discs <= 1 && pages.GetValueOrDefault(a.Page) is { Count: > TracksOfSingle }))
        {
            var places = single.Songs.Select(song => PlaceOf(song, album, pages[album.Page])).OfType<AlbumCopyTrack>().DistinctBy(t => t.Index).ToList();
            // Two albums of one name and artist: the index could not tell them apart.
            if (places.Count == single.Songs.Count && !albums.Any(a => a.Id != album.Id && a.TitleNorm == album.TitleNorm))
            {
                fitting.Add((album, places));
            }
        }

        var best = fitting.OrderByDescending(f => f.Album.Songs.Count).ThenByDescending(f => YearOf(f.Album) == YearOf(single)).ToList();
        return best.Count == 0 || best.Count > 1 && best[0].Album.Songs.Count == best[1].Album.Songs.Count
            && (YearOf(best[0].Album) == YearOf(single)) == (YearOf(best[1].Album) == YearOf(single)) ? null : best[0];

        static string? YearOf(PagedAlbum album) => album.Date is { Length: >= 4 } date ? date[..4] : null;
    }

    private static AlbumCopyTrack? PlaceOf(PagedSong song, PagedAlbum album, IReadOnlyList<AlbumCopyTrack> page)
    {
        var places = page.Where(t => NameNormalizer.Normalize(t.Title) == song.TitleNorm && t.DurationMs is { } length && song.File.DurationMs is { } own
            && Math.Abs(length - own) <= SameLengthMs).ToList();
        return places is [var place] && !album.Songs.Any(s => s.Number == place.Index || s.TitleNorm == song.TitleNorm) ? place : null;
    }

    private async Task<AlbumChangePlan?> PlanSingleAsync(string key, PagedAlbum single, PagedAlbum album, IReadOnlyList<AlbumCopyTrack> places, int total, CancellationToken token)
    {
        var picture = await PictureOfAsync(album.Songs.Select(s => s.File), token).ConfigureAwait(false);
        var changes = new List<(PagedSong Song, AlbumCopyTrack Place, RegroupTrack Track, TagEdit Edit)>();
        foreach (var (song, place) in single.Songs.Zip(places))
        {
            if (await TrackOfAsync(song.File, true, token).ConfigureAwait(false) is not { } track)
            {
                // The library has not read yet what is on the disk now.
                return null;
            }

            var edit = new TagEdit
            {
                Album = album.Title, AlbumArtist = album.Artist, Date = album.Date, TrackNumber = place.Index, TrackTotal = total,
                ReleaseMbid = album.Mbid, ReleaseGroupMbid = album.GroupMbid, SourceEdition = album.SourceEdition,
                Clear = album.Mbid is null ? [TagEdit.ReleaseIdentity] : null,
            };
            if (picture is { } cover && track.Tags.Artwork?.Sha256 != cover.Sha256 && IsWritable(track.Path))
            {
                edit = edit with { CoverPath = cover.Path, CoverSha256 = cover.Sha256 };
            }

            // The names of a file that takes no tags are in the library only.
            var names = await _writer.Database.ReadAsync(c => CatalogueTags.OnlyHere(c, song.File.FileId), token).ConfigureAwait(false);
            changes.Add((song, place, track, names is null ? edit : TagEdit.Merge(names, edit)));
        }

        var targets = _rewriter.AlbumTargets([.. changes.Select(m => (m.Track.FileId, m.Track.Path, m.Edit.ApplyTo(m.Track.Tags)))]);
        return new AlbumChangePlan(AlbumChangePlan.Regroup, [.. changes.Select(m => new AlbumChangeFile(m.Track.FileId, m.Track.Path, targets[m.Track.FileId], m.Edit)
        {
            Source = m.Track.Source, Position = m.Place.Index, Evidence = SourceEvidence,
        })])
        {
            Cohort = key, ReleaseId = album.Id, ReleaseMbid = album.Mbid, GroupMbid = album.GroupMbid, Title = album.Title, Artist = album.Artist,
            Matched = album.Songs.Count + changes.Count, Total = Math.Max(total, album.Songs.Count + changes.Count),
        };
    }

    // The picture the songs of the album have in their files, for the ones that come to them.
    private async Task<(string Path, string Sha256)?> PictureOfAsync(IEnumerable<Row> songs, CancellationToken token)
    {
        foreach (var song in songs.Where(s => _rewriter.Exists(s.Path) && IsWritable(s.Path)))
        {
            if (await TrackOfAsync(song, true, token).ConfigureAwait(false) is { Tags.Artwork: { } artwork } track)
            {
                return _reader.ReadPicture(track.Path, artwork.Sha256) is { } bytes ? _rewriter.KeepPicture(bytes) : null;
            }
        }

        return null;
    }
}
