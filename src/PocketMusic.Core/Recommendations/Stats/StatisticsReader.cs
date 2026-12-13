using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Recommendations.Stats;

/// <summary>
/// Reads a consistent snapshot off the playback writer. Cache entries are bounded to one per period.
/// </summary>
public sealed class StatisticsReader(LibraryDbWriter writer, TimeProvider clock) : IStatistics
{
    private readonly Dictionary<ListeningPeriod, (long Revision, DateTime Day, ListeningReport Result)> _cache = [];

    /// <inheritdoc />
    public async Task<ListeningReport> ListeningAsync(ListeningPeriod period, CancellationToken token)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var day = clock.GetLocalNow().Date;
        var revision = writer.ListeningRevision;
        lock (_cache)
        {
            if (_cache.TryGetValue(period, out var cached) && cached.Revision == revision && cached.Day == day)
                return cached.Result;
        }

        var report = await ReadAsync(db => Listening(db, day, period), token).ConfigureAwait(false);
        lock (_cache)
        {
            if (writer.ListeningRevision == revision) _cache[period] = (revision, day, report);
        }
        return report;
    }

    /// <inheritdoc />
    public async Task<RecommendationReport> RecommendationsAsync(RecommendationPeriod period, CancellationToken token)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await ReadAsync(db => RecommendationQueries.Read(db, clock, period), token).ConfigureAwait(false);
    }

    private Task<T> ReadAsync<T>(Func<SqliteConnection, T> query, CancellationToken token) =>
        writer.Database.ReadAsync(db =>
        {
            // Interrupt only this reader, and release the callback before returning it to the pool.
            using var registration = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
            token.ThrowIfCancellationRequested();
            try
            {
                return query(db);
            }
            catch (SqliteException) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
        }, token);

    internal const string Audible = "played_ms > 0 AND history_import_id IS NULL AND surface_type NOT IN ('import', 'preview')";

    private static ListeningReport Listening(SqliteConnection db, DateTime day, ListeningPeriod period)
    {
        // Compare wall-clock dates as milliseconds. Widen the index range for travel, then apply each event's own offset.
        var end = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero).ToUnixTimeMilliseconds();
        var start = end - (long)period * TimeSpan.MillisecondsPerDay;
        var window = period == ListeningPeriod.All ? "" : """
            AND started_at_utc >= @first AND started_at_utc < @last
            AND started_at_utc + tz_offset_min * 60000 >= @start
            AND started_at_utc + tz_offset_min * 60000 < @end
            """;
        const long margin = 14 * TimeSpan.MillisecondsPerHour;

        // Group before joining credits so collaborations never multiply listening time or album plays.
        var rows = db.Query($"""
            WITH plays AS MATERIALIZED (
                SELECT coalesce(track_id, recording_id) track_id, recording_id, sum(played_ms) ms, sum(counted) n
                FROM play_event WHERE {Audible} {window} GROUP BY coalesce(track_id, recording_id), recording_id
            ), visible AS MATERIALIZED (
                SELECT t.id, t.recording_id, t.release_id, coalesce(t.title_override, r.title) name, t.sort_key, sum(p.n) n
                FROM plays p JOIN v_track_visible t ON t.id = p.track_id JOIN recording r ON r.id = t.recording_id
                WHERE p.n > 0 GROUP BY t.id
                UNION ALL SELECT -n.num, -n.num, NULL, n.title, pm_norm(n.title), sum(p.n) FROM plays p JOIN network_track n ON n.num = -p.recording_id
                WHERE p.n > 0 AND p.recording_id < 0 GROUP BY n.num
            ), credits AS (
                SELECT v.id, ra.artist_id, v.n FROM visible v JOIN recording_artist ra ON ra.recording_id = v.recording_id GROUP BY v.id, ra.artist_id
                UNION ALL SELECT v.id, {NetworkTracks.NetworkTrackTable.ArtistNumber}, v.n FROM visible v JOIN network_track n ON n.num = -v.id {NetworkTracks.NetworkTrackTable.ArtistJoin} WHERE v.id < 0
            ), artists AS (
                SELECT c.artist_id id, coalesce(a.name, o.name) name, coalesce(a.sort_name, o.name) sort_name, sum(c.n) n FROM credits c
                LEFT JOIN artist a ON a.id = c.artist_id LEFT JOIN network_artist o ON o.num = -c.artist_id
                WHERE coalesce(a.id, o.num) IS NOT NULL GROUP BY c.artist_id ORDER BY n DESC, 3, 1 LIMIT 10
            ), albums AS (
                SELECT r.id, r.title, r.sort_key, sum(v.n) n FROM visible v JOIN release r ON r.id = v.release_id
                GROUP BY r.id ORDER BY n DESC, r.sort_key, r.id LIMIT 10
            ), tracks AS (
                SELECT id, name, sort_key, n FROM visible ORDER BY n DESC, sort_key, id LIMIT 10
            )
            SELECT 0 kind, 0 id, '' name, coalesce(sum(n), 0) n, coalesce(sum(ms), 0) played_ms,
                (SELECT count(DISTINCT artist_id) FROM (SELECT ra.artist_id FROM plays p JOIN recording_artist ra ON ra.recording_id = p.recording_id WHERE p.n > 0
                    UNION ALL SELECT artist_id FROM credits WHERE id < 0)) artists, '' sort_key FROM plays
            UNION ALL SELECT 1, id, name, n, 0, 0, sort_name FROM artists
            UNION ALL SELECT 2, id, title, n, 0, 0, sort_key FROM albums
            UNION ALL SELECT 3, id, name, n, 0, 0, sort_key FROM tracks
            ORDER BY kind, n DESC, sort_key, id
            """, r => (Kind: r.GetInt32(0), Id: r.GetInt64(1), Name: r.GetString(2), Plays: r.GetInt64(3),
                PlayedMs: r.GetInt64(4), Artists: r.GetInt64(5)),
            ("@first", start - margin), ("@last", end + margin), ("@start", start), ("@end", end));

        TopEntry[] Top(int kind) => rows.Where(row => row.Kind == kind)
            .Select(row => new TopEntry(row.Id, row.Name, row.Plays)).ToArray();
        var total = rows[0];
        var any = total.PlayedMs > 0 || (period != ListeningPeriod.All &&
            db.Scalar<bool>($"SELECT EXISTS(SELECT 1 FROM play_event WHERE {Audible})"));
        return new(total.PlayedMs, total.Plays, total.Artists, any, Top(1), Top(2), Top(3));
    }
}
