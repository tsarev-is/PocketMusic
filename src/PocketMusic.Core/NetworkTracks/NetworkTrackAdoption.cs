using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// Turns a network track into the track of the collection its download made: the listens, the ♥ and the other answers, the rows of the editions
/// and of the queue move to the library in the transaction that ends the download.
/// </summary>
internal static class NetworkTrackAdoption
{
    /// <summary>
    /// Moves everything that names a network track to a track of the library. Nothing happens for a copy the radio and the mixes do not know, or
    /// one that was moved before.
    /// </summary>
    /// <param name="connection">
    /// The write connection, inside the transaction that ends the download.
    /// </param>
    /// <param name="id">
    /// The copy that was downloaded, <c>Source:Id</c>.
    /// </param>
    /// <param name="trackId">
    /// The track of the library.
    /// </param>
    /// <param name="now">
    /// Unix milliseconds.
    /// </param>
    /// <returns>
    /// The negative number the track had, or <see langword="null"/> when nothing was moved.
    /// </returns>
    internal static long? Adopt(SqliteConnection connection, string? id, long trackId, long now)
    {
        var found = connection.Query(
            """
            SELECT n.num, n.artist_num, a.artist_id, t.recording_id FROM network_track n JOIN network_artist a ON a.num = n.artist_num JOIN track t ON t.id = @track
            WHERE n.id = @id AND n.owned_track_id IS NULL
            """,
            r => ((long Num, long Artist, long? Linked, long Recording)?)(r.GetInt64(0), r.GetInt64(1), r.GetInt64OrNull(2), r.GetInt64(3)), ("@id", id), ("@track", trackId)).FirstOrDefault();
        if (found is not { } row)
        {
            return null;
        }

        (string, object?)[] move = [("@id", id), ("@number", -row.Num), ("@track", trackId), ("@recording", row.Recording)];

        // First of all: a ♥ that leaves the row below must not bring it back into the pool.
        connection.Execute("UPDATE network_track SET owned_track_id = @track, pooled = 0 WHERE id = @id", move[0], move[2]);
        connection.Execute(
            """
            INSERT INTO listen_stats (track_id, play_count, last_played_at_utc)
            SELECT @track, count(*), max(coalesce(ended_at_utc, started_at_utc)) FROM play_event WHERE network_track_id = @id AND counted = 1 HAVING count(*) > 0
            ON CONFLICT (track_id) DO UPDATE SET play_count = play_count + excluded.play_count, last_played_at_utc = max(last_played_at_utc, excluded.last_played_at_utc)
            """, move[0], move[2]);
        connection.Execute("UPDATE play_event SET track_id = @track, network_track_id = NULL, recording_id = @recording WHERE network_track_id = @id", move[0], move[2], move[3]);
        connection.Execute("UPDATE play_event SET prev_track_id = @track WHERE prev_track_id = @number", move[1], move[2]);
        connection.Execute("UPDATE queue_entry SET track_id = @track, network_track_id = NULL WHERE network_track_id = @id", move[0], move[2]);
        connection.Execute("UPDATE exposure SET track_id = @track, recording_id = @recording WHERE track_id = @number", move[1], move[2], move[3]);

        // The queue plays an edition through its playlist, where a network track leaves its place free.
        connection.Execute(
            """
            INSERT INTO playlist_item (playlist_id, pos, track_id, added_at, reason_json, score_json)
            SELECT i.playlist_id, m.pos, @track, i.created_at, m.reason_json, m.score_json FROM generated_issue_item m JOIN generated_issue i ON i.id = m.issue_id
            JOIN playlist p ON p.id = i.playlist_id AND p.kind = 'generated' AND p.created_at = i.created_at WHERE m.network_track_id = @id
            ON CONFLICT (playlist_id, pos) DO NOTHING
            """, move[0], move[2]);
        connection.Execute("UPDATE generated_issue_item SET track_id = @track, recording_id = @recording, network_track_id = NULL WHERE network_track_id = @id",
            move[0], move[2], move[3]);

        connection.Execute(
            "UPDATE taste_signal SET target_type = 'recording', target_id = @recording, context_track_id = @track WHERE target_type = 'network_track' AND target_id = @number",
            move[1], move[2], move[3]);
        connection.Execute("UPDATE taste_signal SET context_track_id = @track WHERE context_track_id = @number", move[1], move[2]);
        NetworkTrackTable.MoveFeedback(connection, "recording", -row.Num, row.Recording, trackId);

        // The track may be of several artists, and of another one than the search said: only the same artist takes over what was said about it.
        var artist = connection.Query("SELECT name, mbid FROM network_artist WHERE num = @num", r => (Name: r.GetString(0), Mbid: r.GetStringOrNull(1)), ("@num", row.Artist)).Single();
        var credited = connection.Query(
            """
            SELECT a.id, a.mbid, n.name FROM recording_artist ra JOIN artist a ON a.id = ra.artist_id
            JOIN (SELECT id AS artist_id, name FROM artist UNION SELECT artist_id, name FROM artist_name) n ON n.artist_id = a.id
            WHERE ra.recording_id = @recording AND a.kind = 'normal' ORDER BY ra.position
            """, r => (Id: r.GetInt64(0), Mbid: r.GetStringOrNull(1), Name: r.GetString(2)), move[3]);
        var same = artist.Mbid is { } mbid && credited.Any(a => a.Mbid == mbid) ? credited.First(a => a.Mbid == mbid).Id
            : NetworkTrackTable.Only(credited.Where(a => SameName(a.Name, artist.Name)).Select(a => (a.Id, a.Mbid)), artist.Mbid, null);
        if (row.Linked is null && same is { } own)
        {
            NetworkTrackTable.LinkArtist(connection, row.Artist, own);
        }

        Recommendations.Recaps.RecapStore.MergeTracks(connection, trackId, [-row.Num], now);
        connection.Execute("INSERT INTO affinity_dirty VALUES (@number), (@recording) ON CONFLICT DO NOTHING", move[1], move[3]);
        return -row.Num;
    }

    private static bool SameName(string a, string b) => TextNormalizer.Normalize(a) == TextNormalizer.Normalize(b)
        || TranslitKey.Compute(a) is { Length: > 0 } key && key == TranslitKey.Compute(b);
}
