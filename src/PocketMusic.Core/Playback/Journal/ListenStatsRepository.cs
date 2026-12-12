using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Playback.Journal;

/// <summary>
/// Reads and updates denormalised counted play statistics in <c>listen_stats</c>.
/// </summary>
public sealed class ListenStatsRepository
{
    private readonly LibraryDbWriter _writer;

    /// <summary>
    /// Creates a repository backed by the single library database writer.
    /// </summary>
    /// <param name="writer">
    /// The database writer.
    /// </param>
    public ListenStatsRepository(LibraryDbWriter writer)
    {
        _writer = writer;
    }

    /// <summary>
    /// Increments the counted play count of <paramref name="trackId"/> inside an existing write transaction.
    /// </summary>
    /// <param name="connection">
    /// The active writing connection.
    /// </param>
    /// <param name="trackId">
    /// Track that completed a counted play.
    /// </param>
    /// <param name="playedAtUtc">
    /// Timestamp (Unix ms UTC) of the counted play.
    /// </param>
    internal static void RecordCountedPlay(SqliteConnection connection, long trackId, long playedAtUtc)
    {
        connection.Execute(
            """
            INSERT INTO listen_stats (track_id, play_count, last_played_at_utc)
            VALUES (@track, 1, @playedAt)
            ON CONFLICT (track_id) DO UPDATE SET
                play_count = listen_stats.play_count + 1,
                last_played_at_utc = max(listen_stats.last_played_at_utc, excluded.last_played_at_utc)
            """,
            ("@track", trackId),
            ("@playedAt", playedAtUtc));
    }

    /// <summary>
    /// Records one counted play for <paramref name="trackId"/>.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <param name="playedAtUtc">
    /// Timestamp (Unix ms UTC) of the counted play.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public async Task RecordCountedPlayAsync(long trackId, long playedAtUtc, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        await _writer.ExecuteAsync(connection => RecordCountedPlay(connection, trackId, playedAtUtc), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reads counted play statistics for one track, or <see langword="null"/> if the track has no counted plays.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels before the read starts.
    /// </param>
    /// <returns>
    /// The track's statistics, or <see langword="null"/>.
    /// </returns>
    public async Task<TrackListenStats?> GetAsync(long trackId, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(connection => connection.Query(
            "SELECT track_id, play_count, last_played_at_utc FROM listen_stats WHERE track_id = @track",
            ReadRecord,
            ("@track", trackId)).FirstOrDefault(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists tracks with counted plays ordered by most recently played first («Недавно игравшее»). A track outside the collection stands among them
    /// with its negative number until it is downloaded; then its plays are those of the track of the collection.
    /// </summary>
    /// <param name="limit">
    /// Maximum number of tracks to return.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels before the read starts.
    /// </param>
    /// <returns>
    /// Track statistics ordered by <c>last_played_at_utc DESC, track_id DESC</c>.
    /// </returns>
    public async Task<IReadOnlyList<TrackListenStats>> GetRecentlyPlayedAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync<IReadOnlyList<TrackListenStats>>(connection => connection.Query(
            """
            SELECT s.track_id, s.play_count, s.last_played_at_utc
            FROM listen_stats s
            WHERE NOT EXISTS (SELECT 1 FROM track t WHERE t.id = s.track_id AND t.state <> 'active')
              AND NOT EXISTS (
                  SELECT 1 FROM track t LEFT JOIN release r ON r.id = t.release_id
                  WHERE t.id = s.track_id AND (t.hidden_at IS NOT NULL OR r.hidden_at IS NOT NULL))
            UNION ALL
            SELECT -n.num, count(*), max(coalesce(e.ended_at_utc, e.started_at_utc)) FROM play_event e JOIN network_track n ON n.id = e.network_track_id
            WHERE e.counted = 1 GROUP BY n.num
            ORDER BY 3 DESC, 1 DESC
            LIMIT @limit
            """,
            ReadRecord,
            ("@limit", limit)), cancellationToken).ConfigureAwait(false);
    }

    private static TrackListenStats ReadRecord(SqliteDataReader r) => new(
        r.GetInt64(0),
        r.GetInt64(1),
        r.GetInt64(2));
}
