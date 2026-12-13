using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Recommendations.Signals;

/// <summary>
/// One imported listen as a taste signal. Listening statistics do not read these rows.
/// </summary>
/// <param name="TrackId">
/// The collection track.
/// </param>
/// <param name="AtUtc">
/// When the listen started, Unix milliseconds.
/// </param>
/// <param name="Completion">
/// Weight of a finished listen. A Takeout listen, which has no fraction, is half of a finished listen.
/// </param>
/// <param name="Skip">
/// Weight of an early skip. Zero when the listen was finished.
/// </param>
public sealed record ImportTasteSignal(long TrackId, long AtUtc, double Completion, double Skip);

/// <summary>
/// Reads imported <c>play_event</c> rows as taste and cold-start signals.
/// </summary>
public static class ImportTaste
{
    /// <summary>
    /// How much finished-listen weight a cold start treats as enough history to stop being cold.
    /// </summary>
    public const double ColdStartThreshold = 50;

    /// <summary>
    /// Reads every imported listen. <c>counted</c> stays out of <c>listen_stats</c>.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <returns>
    /// One signal per imported event, oldest first.
    /// </returns>
    public static IReadOnlyList<ImportTasteSignal> Read(SqliteConnection connection)
    {
        return connection.Query(
            """
            SELECT track_id, started_at_utc, end_reason, COALESCE(import_weight, 0)
            FROM play_event
            WHERE surface_type = 'import'
            ORDER BY started_at_utc, id
            """,
            reader =>
            {
                var weight = reader.GetDouble(3);
                var skip = reader.GetString(2) is "skip_next" or "skip_prev";
                return new ImportTasteSignal(reader.GetInt64(0), reader.GetInt64(1), skip ? 0 : weight, skip ? weight : 0);
            });
    }

    /// <summary>
    /// The finished-listen weight a cold start can use.
    /// </summary>
    /// <param name="signals">
    /// The signals from <see cref="Read"/>.
    /// </param>
    /// <returns>
    /// The sum of completion weights.
    /// </returns>
    public static double ColdStartProgress(IReadOnlyList<ImportTasteSignal> signals)
    {
        var total = 0.0;
        foreach (var signal in signals)
        {
            total += signal.Completion;
        }

        return total;
    }
}
