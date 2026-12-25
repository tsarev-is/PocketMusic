using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Recommendations.Taste;

/// <summary>
/// One signal about a recording.
/// </summary>
/// <param name="RecordingId">
/// The recording.
/// </param>
/// <param name="Kind">
/// What happened.
/// </param>
/// <param name="AtUtc">
/// When, Unix milliseconds.
/// </param>
/// <param name="Factor">
/// The share of the weight that counts.
/// </param>
public readonly record struct TasteEvent(long RecordingId, TasteSignalKind Kind, long AtUtc, double Factor = 1);

/// <summary>
/// Reads the signals about recordings from the facts of the library: nothing is copied, so a ♥ that is taken back, a track that
/// returns from the trash or an identification that changes the recording need no bookkeeping.
/// </summary>
internal static class TasteEvents
{
    // Listens that tell nothing: marked by an earlier version of the app, which could leave a session uncounted, or started from a playlist
    // with «Не учитывать в рекомендациях».
    internal static readonly string CountedListen = Counted("e");

    /// <summary>
    /// The condition of a listen the owner lets the recommendations know of.
    /// </summary>
    internal static readonly string EligibleListen = Eligible("e");

    // More than half of the track or more than four minutes. The journal of the phone has decided it already; an imported listen counts only
    // when both its share and the length of the track are known, whatever the export calls «completed».
    internal const string HeardListen =
        "(e.counted = 1 OR e.surface_type = 'import' AND (e.played_ms > 240000 OR e.duration_ms > 0 AND e.played_ms * 2 > e.duration_ms))";

    internal static string Counted(string row) => $"{row}.signal_ignore IS NULL AND {Eligible(row)}";

    internal static string Eligible(string row) =>
        $"""
        {row}.excluded = 0
            AND NOT ({row}.surface_type = 'playlist' AND coalesce({row}.surface_id, '') IN (SELECT CAST(id AS TEXT) FROM playlist WHERE exclude_from_recs = 1))
        """;

    private const string ImportedSkip = "e.end_reason IN ('skip_next', 'skip_prev')";

    // Older exports can lack a saved weight. The importer gives a listen with no duration half weight.
    private const string ImportedWeight =
        "coalesce(e.import_weight, CASE WHEN e.duration_ms > 0 AND e.played_ms > 0 THEN min(1.0, 1.0 * e.played_ms / e.duration_ms) ELSE 0.5 END)";

    internal static double CompletedListens(SqliteConnection connection, long now) => connection.Scalar<double>(
        $"""
        SELECT total(CASE WHEN e.surface_type <> 'import' THEN 1 WHEN {ImportedSkip} THEN 0 ELSE {ImportedWeight} END)
        FROM play_event e WHERE (e.counted = 1 OR e.surface_type = 'import') AND e.started_at_utc <= @now
        """, ("@now", now));

    private static string Signals(Func<string, string> among) =>
        $"""
        SELECT e.recording_id, CASE
                WHEN e.outcome = 'finished' THEN 'Finished'
                WHEN e.outcome = 'repeat' THEN 'Repeat'
                WHEN e.outcome = 'late_skip' THEN 'LateSkip'
                WHEN e.loved_skip = 1 THEN 'LovedSkip'
                WHEN e.initiated_by = 'auto' THEN 'EarlySkipAutomatic'
                ELSE 'EarlySkipManual' END,
            coalesce(e.ended_at_utc, e.started_at_utc), e.signal_factor
        FROM play_event e WHERE e.outcome IN ('finished', 'repeat', 'late_skip', 'early_skip') AND {CountedListen}
            AND NOT (e.reaction_skip = 1 AND e.outcome IN ('late_skip', 'early_skip')) AND {among("e.recording_id")}
        UNION ALL
        SELECT e.recording_id, CASE WHEN {ImportedSkip} THEN 'EarlySkipManual' ELSE 'Finished' END,
            e.started_at_utc, {ImportedWeight}
        FROM play_event e WHERE e.surface_type = 'import' AND {among("e.recording_id")}
        UNION ALL
        SELECT f.target_id, 'Like', f.created_at_utc, 1 FROM feedback f
        WHERE f.target_type = 'recording' AND f.kind = 'like' AND {among("f.target_id")}
        UNION ALL
        SELECT s.target_id, CASE s.kind WHEN 'less_like' THEN 'LessLike' WHEN 'more_like' THEN 'MoreLike' WHEN 'not_now' THEN 'NotNow' ELSE 'Download' END,
            s.created_at_utc, 1
        FROM taste_signal s WHERE s.target_type IN {NetworkTracks.NetworkTrackTable.TrackSignals} AND {among("s.target_id")}
        UNION ALL
        SELECT t.recording_id, 'PlaylistAdd', max(i.added_at), 1
        FROM playlist_item i JOIN playlist p ON p.id = i.playlist_id JOIN track t ON t.id = i.track_id
        WHERE p.kind IN ('manual', 'imported') AND p.exclude_from_recs = 0 AND i.added_at IS NOT NULL AND {among("t.recording_id")}
        GROUP BY t.recording_id
        UNION ALL
        SELECT t.recording_id, 'Removed', max(t.trashed_at), 1 FROM track t
        WHERE t.state <> 'active' AND t.trashed_at IS NOT NULL AND {among("t.recording_id")}
            AND NOT EXISTS (SELECT 1 FROM track o WHERE o.recording_id = t.recording_id AND o.state = 'active')
            AND t.id NOT IN (SELECT ref_a FROM duplicate_merge_move WHERE kind = 'trashed')
        GROUP BY t.recording_id
        """;

    /// <summary>
    /// Reads the signals.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <param name="resetAtUtc">
    /// When the owner reset the profile, or 0: earlier signals do not count, except ♥.
    /// </param>
    /// <param name="recordings">
    /// SQL that lists the recordings to read, or <see langword="null"/> for all.
    /// </param>
    /// <param name="since">
    /// The oldest moment to read, Unix milliseconds.
    /// </param>
    /// <returns>
    /// The signals, oldest first.
    /// </returns>
    internal static List<TasteEvent> Read(SqliteConnection connection, long resetAtUtc, string? recordings = null, long since = 0)
    {
        var signals = Signals(column => recordings is null ? "1" : $"{column} IN ({recordings})");
        return connection.Query(
            $"""
            WITH signals (recording, kind, at, factor) AS ({signals})
            SELECT recording, kind, at, factor FROM signals WHERE at >= @since AND (at >= @reset OR kind = 'Like') ORDER BY at, recording, kind
            """,
            reader => new TasteEvent(reader.GetInt64(0), Enum.Parse<TasteSignalKind>(reader.GetString(1)), reader.GetInt64(2), reader.GetDouble(3)),
            ("@since", since), ("@reset", resetAtUtc));
    }
}
