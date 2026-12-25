using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.Enrichment;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// What the tidy pass decided about the names of a file (<c>tidy_name.state</c>).
/// </summary>
public enum TidyState
{
    /// <summary>
    /// Nothing yet.
    /// </summary>
    None,

    /// <summary>
    /// An answer of AcoustID is awaited.
    /// </summary>
    Waiting,

    /// <summary>
    /// Nothing sure was found: the owner decides.
    /// </summary>
    Offer,

    /// <summary>
    /// The names were changed.
    /// </summary>
    Fixed,

    /// <summary>
    /// «Вернуть как было».
    /// </summary>
    Undone,

    /// <summary>
    /// «Оставить как есть»: the file is not offered again.
    /// </summary>
    Kept,

    /// <summary>
    /// «Принять все»: the fix stays and its undo is forgotten.
    /// </summary>
    Accepted,
}

/// <summary>
/// The text form of <see cref="TidyState"/> in the database.
/// </summary>
internal static class TidyStates
{
    internal static string Name(TidyState state) => state switch
    {
        TidyState.Waiting => "waiting",
        TidyState.Offer => "offer",
        TidyState.Fixed => "fixed",
        TidyState.Undone => "undone",
        TidyState.Kept => "kept",
        TidyState.Accepted => "accepted",
        _ => "none",
    };

    internal static TidyState Parse(string? name) => name switch
    {
        "waiting" => TidyState.Waiting,
        "offer" => TidyState.Offer,
        "fixed" => TidyState.Fixed,
        "undone" => TidyState.Undone,
        "kept" => TidyState.Kept,
        "accepted" => TidyState.Accepted,
        _ => TidyState.None,
    };
}

/// <summary>
/// A track whose names are untidy, as the library has them.
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="FileId">
/// Its primary file.
/// </param>
/// <param name="ReleaseId">
/// Its album.
/// </param>
/// <param name="Title">
/// The title the library shows.
/// </param>
/// <param name="Artist">
/// The artist the library shows.
/// </param>
/// <param name="Proposal">
/// What the rules over the tags found.
/// </param>
public sealed record TidyCandidate(long TrackId, long FileId, long? ReleaseId, string Title, string Artist, TidyProposal Proposal)
{
    /// <summary>
    /// What the pass decided about the file so far.
    /// </summary>
    public TidyState State { get; init; }

    /// <summary>
    /// The names MusicBrainz has for the recording AcoustID recognized, when they disagree with the tags too much to be taken without the owner.
    /// </summary>
    public TagEdit? StoredFix { get; init; }

    /// <summary>
    /// The SHA-256 of the file <see cref="StoredFix"/> was found for.
    /// </summary>
    public string? StoredSource { get; init; }

    /// <summary>
    /// The SHA-256 of the file the candidate was read from, when it was read for a fix.
    /// </summary>
    public string? Source { get; init; }

    /// <summary>
    /// Whether the owner edited the tags of the file or kept them as they are: they are never changed by the pass.
    /// </summary>
    public bool OwnerKept { get; init; }

    /// <summary>
    /// Whether the enrichment still has to do with the file (it waits, it found the recording, it waits for the owner's choice): the pass leaves it.
    /// A service that does not answer holds nothing up: its names come later over the tidy ones.
    /// </summary>
    public bool EnrichmentBusy { get; init; }

    /// <summary>
    /// Whether MusicBrainz names the recognized track as it is named now: a number in such a title («7 Rings» as the seventh track) belongs to it.
    /// </summary>
    public bool Confirmed { get; init; }

    /// <summary>
    /// The title the fix gives, or <see langword="null"/> when it keeps the title.
    /// </summary>
    public string? NewTitle => StoredFix is { } fix ? fix.Title : Proposal.Full.Title;

    /// <summary>
    /// The artist the fix gives, or <see langword="null"/> when it keeps the artist.
    /// </summary>
    public string? NewArtist => StoredFix is { } fix ? fix.Artist : Proposal.Full.Artist;

    /// <summary>
    /// Whether the track is offered to the owner in «Неаккуратные названия».
    /// </summary>
    public bool Offered => !OwnerKept && !Confirmed && !EnrichmentBusy && State is not (TidyState.Kept or TidyState.Undone)
        && (Proposal.IsUntidy || State == TidyState.Offer && StoredFix is not null);

    /// <summary>
    /// Whether the pass still has to look at the track.
    /// </summary>
    public bool Due => Offered && (State is TidyState.None or TidyState.Waiting) && Proposal.IsUntidy;
}

/// <summary>
/// Reads the untidy names of the library: the rules over the tags run on what the library keeps of them, so that no file is opened and a fix shows
/// as soon as it is committed.
/// </summary>
internal static class TidyNames
{
    private sealed record Row(long TrackId, long FileId, long? ReleaseId, long RecordingId, string Title, string Path, bool? HasTitle, int? TrackNo,
        int? DiscNo, string? Album, string? WrittenArtist, bool Watermark, string? AlbumArtist, string Artist, bool UnknownArtist, string? Outcome,
        string? State, bool OwnerEdited, bool Owned, string? Fix, string? FixSource, string? ConfirmedTitle, string? Account, string? ShownAlbum);

    /// <summary>
    /// Reads the tracks with untidy names.
    /// </summary>
    /// <param name="c">
    /// A connection.
    /// </param>
    /// <param name="fileId">
    /// Only this file (its album is read for the numbering of the titles), or <see langword="null"/> for the whole library.
    /// </param>
    /// <param name="comment">
    /// The comment of that file, read from the file: the library keeps only whether it carries a site.
    /// </param>
    /// <returns>
    /// The tracks in the order of their files.
    /// </returns>
    internal static List<TidyCandidate> Read(SqliteConnection c, long? fileId = null, CommentRead? comment = null)
    {
        var where = fileId is null ? string.Empty : """
            AND t.id IN (
                SELECT t3.id FROM track t3
                WHERE t3.release_id = (SELECT t2.release_id FROM track_file tf2 JOIN track t2 ON t2.id = tf2.track_id WHERE tf2.file_id = @file LIMIT 1)
                UNION ALL SELECT tf3.track_id FROM track_file tf3 WHERE tf3.file_id = @file AND tf3.is_primary = 1)
            """;
        var rows = c.Query(
            $"""
            SELECT t.id, f.id, t.release_id, rec.id, coalesce(t.title_override, rec.title), f.path, f.fact_title, coalesce(f.fact_track, t.track_no),
                coalesce(f.fact_disc, t.disc_no), f.fact_album, f.fact_artist, f.fact_watermark, CASE WHEN aa.kind = 'normal' THEN aa.name END,
                coalesce(ar.name, ''), coalesce(ar.kind, 'unknown') = 'unknown', e.outcome, x.state,
                EXISTS (SELECT 1 FROM owner_edit o WHERE o.file_id = f.id), coalesce(x.owns_item, 0), x.fix_tags, x.fix_source,
                CASE WHEN x.state IN ('fixed', 'accepted') AND x.source = 'fingerprint' THEN x.after_title END,
                CASE WHEN json_valid(p.verification_json) AND NOT EXISTS (SELECT 1 FROM credit_part cp WHERE cp.credit_id = ar.id AND cp.basis = 'structured')
                    THEN json_extract(p.verification_json, '$.account') END, r.title
            FROM v_track_visible t
            JOIN recording rec ON rec.id = t.recording_id
            JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
            JOIN file f ON f.id = tf.file_id AND f.publish_state = 'published'
            LEFT JOIN release r ON r.id = t.release_id
            LEFT JOIN artist aa ON aa.id = r.album_artist_id
            LEFT JOIN artist ar ON ar.id = (SELECT ra.artist_id FROM recording_credit ra WHERE ra.recording_id = rec.id AND ra.role = 'primary'
                ORDER BY ra.position LIMIT 1)
            LEFT JOIN enrichment_item e ON e.file_id = f.id
            LEFT JOIN tidy_name x ON x.file_id = f.id
            LEFT JOIN provenance p ON p.id = (SELECT max(p2.id) FROM provenance p2 WHERE p2.file_id = f.id AND p2.source = 'download'
                AND p2.source_id LIKE 'SoundCloud:%')
            WHERE 1 = 1 {where}
            ORDER BY f.id
            """,
            r => new Row(r.GetInt64(0), r.GetInt64(1), r.GetInt64OrNull(2), r.GetInt64(3), r.GetString(4), r.GetString(5),
                r.IsDBNull(6) ? null : r.GetBoolean(6), r.GetInt32OrNull(7), r.GetInt32OrNull(8), r.GetStringOrNull(9), r.GetStringOrNull(10),
                r.GetBoolean(11), r.GetStringOrNull(12), r.GetString(13), r.GetBoolean(14), r.GetStringOrNull(15), r.GetStringOrNull(16),
                r.GetBoolean(17), r.GetBoolean(18), r.GetStringOrNull(19), r.GetStringOrNull(20), r.GetStringOrNull(21), r.GetStringOrNull(22),
                r.GetStringOrNull(23)),
            ("@file", fileId));
        if (rows.Count == 0)
        {
            return [];
        }

        var credits = Credits(c, fileId is null ? null : rows.Select(row => row.RecordingId).Distinct().ToList());
        var albums = rows.Where(row => row.ReleaseId is not null).GroupBy(row => row.ReleaseId!.Value)
            .ToDictionary(group => group.Key, group => Album(group.ToList()));
        var found = new List<TidyCandidate>();
        foreach (var row in rows)
        {
            if (fileId is { } only && row.FileId != only)
            {
                continue;
            }

            var album = row.ReleaseId is { } release ? albums[release] : default;
            var written = row.WrittenArtist is { Length: > 0 } artist ? artist : row.UnknownArtist ? null : row.Artist;
            var names = new List<string>();
            if (written is not null)
            {
                names.Add(written);
            }

            var input = new TidyInput
            {
                Title = row.Title,
                Artists = names,
                Credits = credits.TryGetValue(row.RecordingId, out var credited) ? credited : [],
                Album = row.Album,
                AlbumArtist = row.AlbumArtist,
                TrackNumber = row.TrackNo,
                DiscNumber = row.DiscNo,
                FileName = Path.GetFileName(row.Path),
                Position = album.Positions?.GetValueOrDefault(row.FileId),
                AlbumNumbered = album.Numbered,
                AlbumVinyl = album.Vinyl,
                Comment = comment?.Comment,
                CommentWatermark = row.Watermark && comment is null,
                UploadAccount = row.Account,
                ShownAlbum = row.ShownAlbum,
            };
            var proposal = TagNoise.Propose(input);
            var state = TidyStates.Parse(row.State);
            TagEdit? stored = null;
            if (state == TidyState.Offer && row.Fix is { } json)
            {
                try
                {
                    stored = JsonSerializer.Deserialize(json, TagEditJson.Default.TagEdit);
                }
                catch (JsonException)
                {
                    stored = null;
                }
            }

            if (!proposal.IsUntidy && stored is null && fileId is null)
            {
                continue;
            }

            found.Add(new TidyCandidate(row.TrackId, row.FileId, row.ReleaseId, row.Title, row.UnknownArtist ? string.Empty : row.Artist, proposal)
            {
                State = state,
                StoredFix = stored,
                StoredSource = stored is null ? null : row.FixSource,
                Confirmed = row.ConfirmedTitle is { } confirmed && confirmed == row.Title,
                OwnerKept = row.OwnerEdited || row.Outcome == "kept" && !row.Owned,
                EnrichmentBusy = row.Outcome is "pending" or "found" or "needs_review",
            });
        }

        return found;
    }

    /// <summary>
    /// Remembers that MusicBrainz names a recognized track exactly so: the rules over the tags leave its title alone.
    /// </summary>
    /// <param name="c">
    /// A writing connection of the library.
    /// </param>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <param name="now">
    /// The time, in Unix milliseconds.
    /// </param>
    internal static void Confirm(SqliteConnection c, long fileId, string title, long now) => c.Execute(
        """
        INSERT INTO tidy_name (file_id, state, source, after_title, created_at, updated_at) VALUES (@f, 'accepted', 'fingerprint', @t, @now, @now)
        ON CONFLICT (file_id) DO UPDATE SET state = 'accepted', source = 'fingerprint', fix_tags = NULL, after_title = excluded.after_title,
            updated_at = excluded.updated_at
        WHERE tidy_name.state IN ('waiting', 'offer')
        """,
        ("@f", fileId), ("@t", title), ("@now", now));

    // The names of the primary artists of the recordings: the left side of «Artist - Song» may be any of them.
    private static Dictionary<long, IReadOnlyList<string>> Credits(SqliteConnection c, IReadOnlyList<long>? recordings)
    {
        var map = new Dictionary<long, List<string>>();
        var filter = recordings is null ? string.Empty : $"AND ra.recording_id IN ({string.Join(',', recordings)})";
        foreach (var (recording, name) in c.Query(
            $"""
            SELECT ra.recording_id, a.name FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id
            WHERE ra.role = 'primary' AND a.kind <> 'unknown' {filter}
            ORDER BY ra.recording_id, ra.position
            """, r => (r.GetInt64(0), r.GetString(1))))
        {
            if (!map.TryGetValue(recording, out var list))
            {
                map[recording] = list = [];
            }

            list.Add(name);
        }

        return map.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value);
    }

    private readonly record struct AlbumOrder(Dictionary<long, int>? Positions, bool Numbered, bool Vinyl);

    // The order of the files of an album by their names, and whether its titles carry the numbers of the tracks.
    private static AlbumOrder Album(List<Row> tracks)
    {
        var ordered = tracks.OrderBy(t => t.Path, StringComparer.Ordinal).ToList();
        var positions = new Dictionary<long, int>();
        for (var i = 0; i < ordered.Count; i++)
        {
            positions[ordered[i].FileId] = i + 1;
        }

        var numbered = ordered.Count(t => TagNoise.NumberAtStart(t.Title) is { } number && (number == t.TrackNo || number == positions[t.FileId]));
        var vinyl = ordered.Count(t => TagNoise.HasSidePrefix(t.Title));
        return new AlbumOrder(positions, numbered >= 3 && numbered * 2 >= ordered.Count, vinyl >= 2);
    }
}
