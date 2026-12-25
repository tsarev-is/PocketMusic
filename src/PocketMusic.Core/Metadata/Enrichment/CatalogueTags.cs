using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// The tags of a file as the library has them, for an owner edit made while the file cannot be read (the folder grant is gone): the edit
/// goes over these values in the catalogue, and the file is read again once its write is done.
/// </summary>
internal static class CatalogueTags
{
    /// <summary>
    /// Reads the catalogue values of one file.
    /// </summary>
    /// <param name="c">
    /// A connection.
    /// </param>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <returns>
    /// The facts of the file, its tags and its SHA-256; <see langword="null"/> for an unknown file or an unknown container.
    /// </returns>
    internal static (FileFacts Facts, TagSnapshot Tags, string? Sha)? Read(SqliteConnection c, long fileId)
    {
        var rows = c.Query(
            """
            SELECT f.path, f.size, f.mtime, f.sha256, f.container, f.codec, f.bitrate, f.sample_rate, f.bit_depth, f.channels, f.duration_ms,
                f.rg_track_gain, f.rg_track_peak, f.rg_album_gain, f.rg_album_peak,
                coalesce(t.title_override, rec.title), rec.mbid, rec.isrc, r.title, aa.name, aa.kind, aa.mbid, r.date, r.mbid, g.mbid,
                t.track_no, t.disc_no, r.disc_count, a.sha256, a.mime, a.width, a.height, t.id, rec.id, r.source_edition, aa.id, r.label, g.primary_type,
                fa.source_path, fa.sha256, fa.mime, fa.width, fa.height
            FROM file f
            JOIN track_file tf ON tf.file_id = f.id
            JOIN track t ON t.id = tf.track_id
            JOIN recording rec ON rec.id = t.recording_id
            LEFT JOIN release r ON r.id = t.release_id
            LEFT JOIN release_group g ON g.id = r.release_group_id
            LEFT JOIN artist aa ON aa.id = r.album_artist_id
            LEFT JOIN artwork a ON a.id = f.artwork_id
            LEFT JOIN artwork fa ON fa.id = f.folder_artwork_id
            WHERE f.id = @f
            ORDER BY tf.is_primary DESC, t.id
            LIMIT 1
            """,
            r => new
            {
                Path = r.GetString(0), Size = r.GetInt64(1), Mtime = r.GetInt64(2), Sha = r.GetStringOrNull(3), Container = r.GetString(4),
                Codec = r.GetString(5), Bitrate = r.GetInt32OrNull(6), Rate = r.GetInt32OrNull(7), Depth = r.GetInt32OrNull(8), Channels = r.GetInt32OrNull(9),
                Duration = r.GetInt64OrNull(10), TrackGain = r.GetDoubleOrNull(11), TrackPeak = r.GetDoubleOrNull(12), AlbumGain = r.GetDoubleOrNull(13),
                AlbumPeak = r.GetDoubleOrNull(14), Title = r.GetString(15), RecordingMbid = r.GetStringOrNull(16), Isrc = r.GetStringOrNull(17),
                Album = r.GetStringOrNull(18), AlbumArtist = r.GetStringOrNull(19), AlbumArtistKind = r.GetStringOrNull(20),
                AlbumArtistMbid = r.GetStringOrNull(21), Date = r.GetStringOrNull(22), ReleaseMbid = r.GetStringOrNull(23), GroupMbid = r.GetStringOrNull(24),
                TrackNo = r.GetInt32OrNull(25), DiscNo = r.GetInt32OrNull(26), DiscCount = r.GetInt32OrNull(27),
                Artwork = r.GetStringOrNull(28) is { } sha ? new ArtworkFacts(sha, r.GetString(29), r.GetInt32OrNull(30), r.GetInt32OrNull(31)) : null,
                TrackId = r.GetInt64(32), RecordingId = r.GetInt64(33), Edition = r.GetStringOrNull(34),
                AlbumArtistId = r.GetInt64OrNull(35), Label = r.GetStringOrNull(36), ReleaseType = r.GetStringOrNull(37),
                Folder = r.GetStringOrNull(38) is { } folder
                    ? new FolderArtwork(folder, new ArtworkFacts(r.GetString(39), r.GetString(40), r.GetInt32OrNull(41), r.GetInt32OrNull(42))) : null,
            },
            ("@f", fileId));
        if (rows.Count == 0)
        {
            return null;
        }

        var row = rows[0];
        var kind = row.Container switch
        {
            "mp3" => ContainerKind.Mp3,
            "mp4" => ContainerKind.Mp4,
            "flac" => ContainerKind.Flac,
            "ogg" => ContainerKind.Ogg,
            "webm" => ContainerKind.WebM,
            _ => (ContainerKind?)null,
        };
        if (kind is null)
        {
            return null;
        }

        var artists = c.Query(
            $"""
            SELECT a.name, a.kind, a.mbid, a.id FROM {JointCredits.WrittenCredits(c)} ra JOIN artist a ON a.id = ra.artist_id
            WHERE ra.recording_id = @r AND ra.role = 'primary' ORDER BY ra.position
            """, r => (Name: r.GetString(0), Kind: r.GetString(1), Mbid: r.GetStringOrNull(2), Id: r.GetInt64(3)), ("@r", row.RecordingId));
        var named = artists.Where(a => a.Kind != "unknown").ToList();
        IReadOnlyList<CreditedArtist> credited = named.Count == 1 ? CreditedIn(c, named[0].Id)
            : named.Count > 1 && named.All(a => a.Mbid is not null) ? named.ConvertAll(a => new CreditedArtist(a.Name, a.Mbid)) : [];
        var albumCredited = row.AlbumArtistKind is "normal" && row.AlbumArtistId is { } albumArtist ? CreditedIn(c, albumArtist) : [];
        var genres = c.Query("SELECT genre FROM track_genre WHERE track_id = @t ORDER BY genre", r => r.GetString(0), ("@t", row.TrackId));
        var year = row.Date is { Length: >= 4 } date && int.TryParse(date.AsSpan(0, 4), out var parsed) ? parsed : (int?)null;
        var compilation = row.AlbumArtistKind == "various";
        var tags = new TagSnapshot
        {
            Title = row.Title,
            Artists = named.Select(a => a.Name).ToList(),
            ArtistMbid = named.FirstOrDefault().Mbid ?? credited.FirstOrDefault()?.Mbid,
            CreditedArtists = credited,
            Album = row.Album,
            Label = row.Label,
            ReleaseType = row.ReleaseType,
            AlbumArtist = row.AlbumArtistKind is "normal" ? row.AlbumArtist : compilation ? TrackDescriptor.VariousArtistsName : null,
            AlbumArtistMbid = row.AlbumArtistKind is "normal" ? row.AlbumArtistMbid ?? albumCredited.FirstOrDefault()?.Mbid : null,
            CreditedAlbumArtists = albumCredited,
            IsCompilation = compilation,
            Date = row.Date,
            Year = year,
            TrackNumber = row.TrackNo,
            DiscNumber = row.DiscNo,
            DiscTotal = row.DiscCount,
            Genres = genres,
            RecordingMbid = row.RecordingMbid,
            ReleaseMbid = row.ReleaseMbid,
            ReleaseGroupMbid = row.GroupMbid,
            Isrc = row.Isrc,
            DurationMs = row.Duration,
            Bitrate = row.Bitrate,
            SampleRate = row.Rate,
            BitDepth = row.Depth,
            Channels = row.Channels,
            RgTrackGain = row.TrackGain,
            RgTrackPeak = row.TrackPeak,
            RgAlbumGain = row.AlbumGain,
            RgAlbumPeak = row.AlbumPeak,
            Artwork = row.Artwork,
            SourceEdition = row.Edition,
        };
        var sniff = SniffResult.Ok(kind.Value, row.Codec, row.Rate, row.Channels);
        return (new FileFacts(row.Path, row.Size, row.Mtime, sniff, row.Folder), tags, row.Sha);
    }

    /// <summary>
    /// The names of a received file whose container has no tags (WebM), a download or a copy from another device: the library alone knows them, so an
    /// edit of one of them has to carry the others.
    /// </summary>
    /// <param name="c">
    /// A connection.
    /// </param>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <returns>
    /// The names as an edit, or <see langword="null"/> for a file that tells its names by itself.
    /// </returns>
    internal static TagEdit? OnlyHere(SqliteConnection c, long fileId)
    {
        if (c.Scalar<long>("""
                SELECT EXISTS (SELECT 1 FROM file f JOIN provenance p ON p.file_id = f.id
                    WHERE f.id = @f AND f.container = 'webm' AND p.source <> 'local_scan')
                """, ("@f", fileId)) == 0 || Read(c, fileId) is not { Tags: var tags })
        {
            return null;
        }

        // The library gives an album without an artist of its own that of the track: a new artist of the track is the one of the album too.
        if (tags.Artists.Count > 0 && tags.AlbumArtist == tags.Artists[0])
        {
            tags = tags with { AlbumArtist = null, AlbumArtistMbid = null, CreditedAlbumArtists = [] };
        }

        return new TagEdit
        {
            Title = tags.Title, Artists = tags.Artists.Count > 0 ? tags.Artists : null, ArtistMbid = tags.ArtistMbid,
            CreditedArtists = tags.CreditedArtists.Count > 0 ? tags.CreditedArtists : null,
            Album = tags.Album, AlbumArtist = tags.AlbumArtist, AlbumArtistMbid = tags.AlbumArtistMbid,
            CreditedAlbumArtists = tags.CreditedAlbumArtists.Count > 0 ? tags.CreditedAlbumArtists : null,
            Compilation = tags.IsCompilation ? true : null, Date = tags.Date, TrackNumber = tags.TrackNumber, DiscNumber = tags.DiscNumber,
            DiscTotal = tags.DiscTotal, Genres = tags.Genres.Count > 0 ? tags.Genres : null, RecordingMbid = tags.RecordingMbid,
            ReleaseMbid = tags.ReleaseMbid, ReleaseGroupMbid = tags.ReleaseGroupMbid, ReleaseType = tags.ReleaseType,
        };
    }

    // The artists a source named behind a joint credit, with their identifiers: without them the credit would be one unknown artist again.
    private static List<CreditedArtist> CreditedIn(SqliteConnection c, long credit) => !JointCredits.Available(c) ? [] : c.Query(
        """
        SELECT coalesce((SELECT n.name FROM artist_name n WHERE n.name_norm = p.name_norm AND n.artist_id = p.artist_id), a.name), a.mbid
        FROM credit_part p JOIN artist a ON a.id = p.artist_id WHERE p.credit_id = @id AND p.basis = 'structured' ORDER BY p.position
        """, r => new CreditedArtist(r.GetString(0), r.GetStringOrNull(1)), ("@id", credit));
}
