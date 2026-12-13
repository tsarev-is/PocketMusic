using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Taste;

namespace PocketMusic.Core.Recommendations.Signals;

/// <summary>
/// What a finished listen says, recorded in <c>play_event.outcome</c>.
/// </summary>
public enum ListenOutcome
{
    /// <summary>
    /// None of the others: the track stopped in its middle.
    /// </summary>
    Partial,

    /// <summary>
    /// 90 % or more of the track sounded.
    /// </summary>
    Finished,

    /// <summary>
    /// 60 to 90 % sounded.
    /// </summary>
    LateSkip,

    /// <summary>
    /// The owner skipped before 30 seconds sounded.
    /// </summary>
    EarlySkip,

    /// <summary>
    /// Finished again in the same session, also by the repeat mode.
    /// </summary>
    Repeat,
}

/// <summary>
/// Classifies closed listens inside the transaction that closes them. The share is the one of the unique positions that sounded, so
/// a seek to the end does not finish a track. Imported listens carry their own weights (<see cref="ImportTaste"/>) and stay as they are.
/// </summary>
internal static class ListenOutcomes
{
    private const string Skipped = "end_reason IN ('skip_next', 'skip_prev')";

    // Both sides of a pair are asked the same: a skip that tells nothing makes no series of the one beside it.
    private static string Fast(string row) => FormattableString.Invariant(
        $"{row}.{Skipped} AND {row}.reaction_skip = 0 AND {TasteEvents.Counted(row)} AND {row}.played_ms < {TasteTuning.FastSkipMs}");

    private static readonly string Outcome = FormattableString.Invariant(
        $"""
        UPDATE play_event SET outcome = CASE
            WHEN duration_ms > 0 AND played_ms >= duration_ms * {TasteTuning.FinishedShare} THEN
                CASE WHEN EXISTS (SELECT 1 FROM play_event p WHERE p.session_id = play_event.session_id AND p.id < play_event.id
                    AND p.recording_id = play_event.recording_id AND p.counted = 1 AND {TasteEvents.Eligible("p")}) THEN 'repeat' ELSE 'finished' END
            WHEN duration_ms > 0 AND played_ms >= duration_ms * {TasteTuning.LateSkipShare} THEN 'late_skip'
            WHEN {Skipped} AND played_ms < {TasteTuning.EarlySkipMs} THEN 'early_skip'
            ELSE 'partial' END
        WHERE ended_at_utc IS NOT NULL AND outcome IS NULL AND import_weight IS NULL AND surface_type <> 'import'
        """);

    // A fast skip is one of a series when the listen before or after it in the session is a fast skip too.
    private static readonly string Factor = FormattableString.Invariant(
        $"""
        UPDATE play_event SET signal_factor = CASE WHEN outcome <> 'early_skip' THEN 1 ELSE
            (CASE WHEN coalesce(rec_surface, surface_type) = '{RecommendationSurfaces.WeeklyDiscoveries}' THEN {TasteTuning.DiscoverySkipFactor} ELSE 1 END)
            * (CASE WHEN {Fast("play_event")} AND (
                EXISTS (SELECT 1 FROM (SELECT * FROM play_event p WHERE p.session_id = play_event.session_id AND p.id < play_event.id
                    ORDER BY p.id DESC LIMIT 1) n WHERE {Fast("n")})
                OR EXISTS (SELECT 1 FROM (SELECT * FROM play_event p WHERE p.session_id = play_event.session_id AND p.id > play_event.id
                    ORDER BY p.id LIMIT 1) n WHERE {Fast("n")})) THEN {TasteTuning.FastSkipFactor} ELSE 1 END) END
        """);

    /// <summary>
    /// Records the outcome of one closed listen, and takes the listen before it into a series of fast skips when it starts one.
    /// </summary>
    /// <param name="connection">
    /// The write connection, inside the transaction that closed the listen.
    /// </param>
    /// <param name="eventId">
    /// The listen.
    /// </param>
    internal static void Record(SqliteConnection connection, long eventId)
    {
        connection.Execute(Outcome + " AND id = @id", ("@id", eventId));
        var row = connection.Query(
            $"SELECT e.session_id, e.recording_id, e.outcome, e.reaction_skip = 0 AND {TasteEvents.CountedListen}, coalesce(e.ended_at_utc, 0) FROM play_event e WHERE e.id = @id",
            r => (Session: r.GetString(0), Recording: r.GetInt64(1), Outcome: r.GetStringOrNull(2), Counts: r.GetBoolean(3), At: r.GetInt64(4)),
            ("@id", eventId)).FirstOrDefault();
        if (row.Outcome != ListenOutcomeCodes.EarlySkip)
        {
            return;
        }

        connection.Execute(
            Factor + " WHERE id = @id OR id = (SELECT max(id) FROM play_event WHERE session_id = @session AND id < @id AND outcome IS NOT NULL)",
            ("@id", eventId), ("@session", row.Session));
        if (row.Counts && AffinityStore.IsLoved(connection, row.Recording, row.At))
        {
            connection.Execute("UPDATE play_event SET loved_skip = 1 WHERE id = @id", ("@id", eventId));
        }
    }

    /// <summary>
    /// Classifies the listens from before the outcomes were recorded. A track that had a ♥ at the time counts as loved.
    /// </summary>
    /// <param name="connection">
    /// The write connection.
    /// </param>
    internal static void Backfill(SqliteConnection connection)
    {
        var oldest = connection.Scalar<long?>("SELECT min(id) FROM play_event WHERE outcome IS NULL AND ended_at_utc IS NOT NULL AND surface_type <> 'import'");
        if (oldest is null || connection.Execute(Outcome) == 0)
        {
            return;
        }

        connection.Execute(Factor + " WHERE id >= @oldest AND outcome = 'early_skip'", ("@oldest", oldest));
        connection.Execute(
            $"""
            UPDATE play_event SET loved_skip = 1 WHERE id >= @oldest AND outcome = 'early_skip' AND {TasteEvents.Counted("play_event")} AND EXISTS (
                SELECT 1 FROM feedback f WHERE f.target_type = 'recording' AND f.kind = 'like' AND f.target_id = play_event.recording_id
                    AND f.created_at_utc <= play_event.started_at_utc)
            """,
            ("@oldest", oldest));
    }
}

/// <summary>
/// The database names of <see cref="ListenOutcome"/>.
/// </summary>
public static class ListenOutcomeCodes
{
    internal const string EarlySkip = "early_skip";

    /// <summary>
    /// Reads a stored outcome.
    /// </summary>
    /// <param name="code">
    /// The stored value.
    /// </param>
    /// <returns>
    /// The outcome, or <see langword="null"/> for a listen that is not classified.
    /// </returns>
    public static ListenOutcome? Parse(string? code) => code switch
    {
        "finished" => ListenOutcome.Finished,
        "late_skip" => ListenOutcome.LateSkip,
        EarlySkip => ListenOutcome.EarlySkip,
        "repeat" => ListenOutcome.Repeat,
        "partial" => ListenOutcome.Partial,
        _ => null,
    };
}
