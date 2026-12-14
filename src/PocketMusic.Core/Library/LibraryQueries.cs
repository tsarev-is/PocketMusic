using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library;

/// <summary>
/// A track as lists show it.
/// </summary>
/// <param name="Id">
/// Stable track ID.
/// </param>
/// <param name="RecordingId">
/// ID of the recording.
/// </param>
/// <param name="Title">
/// Title.
/// </param>
/// <param name="Artists">
/// Track artists in order.
/// </param>
/// <param name="ReleaseId">
/// Album, or <see langword="null"/>.
/// </param>
/// <param name="Album">
/// Album title.
/// </param>
/// <param name="DiscNo">
/// Disc number.
/// </param>
/// <param name="TrackNo">
/// Track number.
/// </param>
/// <param name="AddedAt">
/// When the track was added, Unix milliseconds.
/// </param>
/// <param name="State">
/// <c>active</c>, <c>trashed</c> or <c>deleted</c>.
/// </param>
/// <param name="TrashedAt">
/// When the track went to the trash.
/// </param>
/// <param name="Status">
/// <c>visible</c>, <c>hidden</c>, <c>trashed</c>, <c>missing</c> or <c>deleted</c> (<c>v_track_status</c>).
/// </param>
/// <param name="PlayablePath">
/// The available file: the primary copy if available, otherwise the first available copy. Raw availability for
/// commands and details, whatever the track's state; playback takes <see cref="LibraryQueries.GetPlaybackPathAsync"/>
/// or <see cref="LibraryQueries.GetReleasePlayQueueAsync"/>, which never return hidden or trashed tracks.
/// </param>
/// <param name="FileCount">
/// Number of copies.
/// </param>
public sealed record TrackRow(
    long Id,
    long RecordingId,
    string Title,
    IReadOnlyList<string> Artists,
    long? ReleaseId,
    string? Album,
    int? DiscNo,
    int? TrackNo,
    long AddedAt,
    string State,
    long? TrashedAt,
    string Status,
    string? PlayablePath,
    int FileCount);

/// <summary>
/// An album as lists show it.
/// </summary>
/// <param name="Id">
/// Album ID.
/// </param>
/// <param name="Title">
/// Title.
/// </param>
/// <param name="AlbumArtist">
/// Album artist.
/// </param>
/// <param name="AlbumArtistKind">
/// <c>normal</c>, <c>unknown</c> or <c>various</c>.
/// </param>
/// <param name="Mbid">
/// MusicBrainz release MBID.
/// </param>
/// <param name="ReleaseGroupMbid">
/// MusicBrainz release group MBID.
/// </param>
/// <param name="Date">
/// Release date.
/// </param>
/// <param name="DiscCount">
/// Number of discs.
/// </param>
/// <param name="ArtworkId">
/// Cover, or <see langword="null"/> for the placeholder.
/// </param>
/// <param name="Hidden">
/// Whether the album is hidden.
/// </param>
public sealed record ReleaseRow(
    long Id,
    string Title,
    string AlbumArtist,
    string AlbumArtistKind,
    string? Mbid,
    string? ReleaseGroupMbid,
    string? Date,
    int DiscCount,
    long? ArtworkId,
    bool Hidden);

/// <summary>
/// An artist.
/// </summary>
/// <param name="Id">
/// Artist ID.
/// </param>
/// <param name="Name">
/// Display name.
/// </param>
/// <param name="NameNorm">
/// Normalised name.
/// </param>
/// <param name="SortName">
/// Sort key.
/// </param>
/// <param name="Kind">
/// <c>normal</c>, <c>unknown</c> or <c>various</c>.
/// </param>
/// <param name="Mbid">
/// MusicBrainz artist MBID.
/// </param>
public sealed record ArtistRow(long Id, string Name, string NameNorm, string SortName, string Kind, string? Mbid);

/// <summary>
/// A track in the trash.
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="Title">
/// Title.
/// </param>
/// <param name="TrashedAt">
/// When it went to the trash, Unix milliseconds.
/// </param>
public sealed record TrashRow(long TrackId, string Title, long TrashedAt)
{
    /// <summary>
    /// Whole days left before the final deletion («осталось 1 день»).
    /// </summary>
    /// <param name="now">
    /// Current time.
    /// </param>
    /// <returns>
    /// Days left, at least 0.
    /// </returns>
    public int DaysLeft(DateTimeOffset now)
    {
        var left = DateTimeOffset.FromUnixTimeMilliseconds(TrashedAt) + TrashPurger.RetentionPeriod - now;
        return Math.Max(0, (int)Math.Ceiling(left.TotalDays));
    }
}

/// <summary>
/// Read queries over the library for the interface and the playback service.
/// </summary>
public sealed class LibraryQueries
{
    private const string TrackSelect =
        """
        SELECT t.id, t.recording_id, coalesce(t.title_override, rec.title), t.release_id, rel.title, t.disc_no, t.track_no,
            t.added_at, t.state, t.trashed_at, s.status,
            (SELECT path FROM v_track_playable_file p WHERE p.track_id = t.id),
            (SELECT count(*) FROM track_file tf WHERE tf.track_id = t.id),
            (SELECT group_concat(name, char(31)) FROM (
                SELECT a.name FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id
                WHERE ra.recording_id = t.recording_id ORDER BY ra.position))
        FROM track t
        JOIN recording rec ON rec.id = t.recording_id
        LEFT JOIN release rel ON rel.id = t.release_id
        JOIN v_track_status s ON s.track_id = t.id
        """;

    private readonly LibraryDatabase _database;

    public LibraryQueries(LibraryDatabase database)
    {
        _database = database;
    }

    /// <summary>
    /// Whether the library holds any track at all, trashed ones included.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when at least one track exists.
    /// </returns>
    public Task<bool> HasAnyTrackAsync()
    {
        return _database.ReadAsync(connection => connection.Scalar<long>("SELECT EXISTS (SELECT 1 FROM track)") != 0);
    }

    /// <summary>
    /// One track.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// The track, or <see langword="null"/>.
    /// </returns>
    public Task<TrackRow?> GetTrackAsync(long trackId)
    {
        return _database.ReadAsync(c => c.Query(TrackSelect + " WHERE t.id = @t", ReadTrack, ("@t", trackId)).FirstOrDefault());
    }

    /// <summary>
    /// Every track, tombstones included, by ID.
    /// </summary>
    /// <returns>
    /// The tracks.
    /// </returns>
    public Task<IReadOnlyList<TrackRow>> GetAllTracksAsync()
    {
        return _database.ReadAsync<IReadOnlyList<TrackRow>>(c => c.Query(TrackSelect + " ORDER BY t.id", ReadTrack));
    }

    /// <summary>
    /// Tracks shown in lists, search and mixes (<c>v_track_visible</c>), by ID.
    /// </summary>
    /// <returns>
    /// The tracks.
    /// </returns>
    public Task<IReadOnlyList<TrackRow>> GetVisibleTracksAsync()
    {
        return _database.ReadAsync<IReadOnlyList<TrackRow>>(
            c => c.Query(TrackSelect + " WHERE t.id IN (SELECT id FROM v_track_visible) ORDER BY t.id", ReadTrack));
    }

    /// <summary>
    /// The album's track list in play order (by disc, then by number; tracks without numbers by file name): visible
    /// tracks and tracks whose file is missing (shown greyed); hidden and trashed tracks are left out.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <returns>
    /// The tracks.
    /// </returns>
    public Task<IReadOnlyList<TrackRow>> GetReleaseTracksAsync(long releaseId)
    {
        return GetReleaseTracksAsync(releaseId, "s.status IN ('visible', 'missing')");
    }

    /// <summary>
    /// What «Играть» on an album plays: its visible tracks with an available file, in play order.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <returns>
    /// The tracks; <see cref="TrackRow.PlayablePath"/> is set on each.
    /// </returns>
    public Task<IReadOnlyList<TrackRow>> GetReleasePlayQueueAsync(long releaseId)
    {
        return GetReleaseTracksAsync(releaseId, "s.status = 'visible'");
    }

    /// <summary>
    /// The file playback opens for a track: only for a visible track (not hidden, trashed, deleted or missing).
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// The path, or <see langword="null"/> when the track must not play.
    /// </returns>
    public Task<string?> GetPlaybackPathAsync(long trackId)
    {
        return _database.ReadAsync(c => c.Scalar<string>(
            """
            SELECT p.path FROM v_track_playable_file p JOIN v_track_status s ON s.track_id = p.track_id
            WHERE p.track_id = @t AND s.status = 'visible'
            """,
            ("@t", trackId)));
    }

    private Task<IReadOnlyList<TrackRow>> GetReleaseTracksAsync(long releaseId, string statusFilter)
    {
        return _database.ReadAsync<IReadOnlyList<TrackRow>>(c =>
        {
            var tracks = c.Query(TrackSelect + $" WHERE t.release_id = @r AND {statusFilter}", ReadTrack, ("@r", releaseId));
            var names = c.Query(
                """
                SELECT tf.track_id, f.path FROM track_file tf JOIN file f ON f.id = tf.file_id
                JOIN track t ON t.id = tf.track_id WHERE t.release_id = @r ORDER BY tf.is_primary DESC, f.id
                """,
                r => (Track: r.GetInt64(0), Path: r.GetString(1)),
                ("@r", releaseId))
                .GroupBy(x => x.Track)
                .ToDictionary(g => g.Key, g => Path.GetFileName(g.First().Path));
            return tracks
                .OrderBy(t => t.DiscNo ?? 1)
                .ThenBy(t => t.TrackNo ?? int.MaxValue)
                .ThenBy(t => names.GetValueOrDefault(t.Id), NaturalComparer.Instance)
                .ThenBy(t => t.Id)
                .ToList();
        });
    }

    /// <summary>
    /// Every album by ID.
    /// </summary>
    /// <returns>
    /// The albums.
    /// </returns>
    public Task<IReadOnlyList<ReleaseRow>> GetReleasesAsync()
    {
        return _database.ReadAsync<IReadOnlyList<ReleaseRow>>(c => c.Query(
            """
            SELECT r.id, r.title, a.name, a.kind, r.mbid, g.mbid, r.date, r.disc_count, r.artwork_id, r.hidden_at IS NOT NULL
            FROM release r JOIN artist a ON a.id = r.album_artist_id LEFT JOIN release_group g ON g.id = r.release_group_id
            ORDER BY r.id
            """,
            r => new ReleaseRow(
                r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetStringOrNull(4), r.GetStringOrNull(5),
                r.GetStringOrNull(6), r.GetInt32(7), r.GetInt64OrNull(8), r.GetBoolean(9))));
    }

    /// <summary>
    /// Every artist in sort order (Cyrillic, Latin, then the rest; then by ID for a stable order).
    /// </summary>
    /// <returns>
    /// The artists.
    /// </returns>
    public Task<IReadOnlyList<ArtistRow>> GetArtistsAsync()
    {
        return _database.ReadAsync<IReadOnlyList<ArtistRow>>(c => c.Query(
            "SELECT id, name, name_norm, sort_name, kind, mbid FROM artist ORDER BY sort_name, id",
            r => new ArtistRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetStringOrNull(5))));
    }

    /// <summary>
    /// Tracks in the trash, latest first.
    /// </summary>
    /// <returns>
    /// The trash.
    /// </returns>
    public Task<IReadOnlyList<TrashRow>> GetTrashAsync()
    {
        return _database.ReadAsync<IReadOnlyList<TrashRow>>(c => c.Query(
            """
            SELECT t.id, coalesce(t.title_override, rec.title), t.trashed_at FROM track t JOIN recording rec ON rec.id = t.recording_id
            WHERE t.state = 'trashed' ORDER BY t.trashed_at DESC, t.id
            """,
            r => new TrashRow(r.GetInt64(0), r.GetString(1), r.GetInt64(2))));
    }

    private static TrackRow ReadTrack(SqliteDataReader r)
    {
        var artists = r.GetStringOrNull(13)?.Split('\u001f') ?? [];
        return new TrackRow(
            r.GetInt64(0), r.GetInt64(1), r.GetString(2), artists, r.GetInt64OrNull(3), r.GetStringOrNull(4),
            r.GetInt32OrNull(5), r.GetInt32OrNull(6), r.GetInt64(7), r.GetString(8), r.GetInt64OrNull(9), r.GetString(10),
            r.GetStringOrNull(11), r.GetInt32(12));
    }
}
