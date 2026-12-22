using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Recommendations.Control;

/// <summary>
/// The tracks the owner has answered with «Меньше такого» and has not taken it back since. The app neither offers such a track nor plays
/// it by itself in what it has offered already: only a press on its row does.
/// </summary>
internal static class Dislikes
{
    /// <summary>
    /// The version of the schema that has the reactions of the tracks outside the collection.
    /// </summary>
    internal const int Version = 53;

    /// <summary>
    /// The moment of «Сбросить профиль» in Unix milliseconds: earlier answers do not count.
    /// </summary>
    internal const string ResetAt = "coalesce((SELECT CAST(value AS INTEGER) FROM taste_state WHERE key = 'reset_at'), 0)";

    /// <summary>
    /// The disliked recordings and network tracks (<c>target</c>) with the time of the answer (<c>at</c>).
    /// </summary>
    /// <remarks>
    /// One answer counts, the latest one about any copy of the recording: a ♥ or «Больше такого» after it takes it back. The answers are
    /// read once and grouped: a join of the two kinds compares each with each.
    /// </remarks>
    internal const string Latest =
        $"""
        SELECT target, max(less) AS at FROM (
            SELECT CASE WHEN s.kind = 'less_like' THEN s.target_id WHEN s.context_track_id < 0 THEN s.context_track_id ELSE t.recording_id END AS target,
                iif(s.kind = 'less_like', s.created_at_utc, NULL) AS less, iif(s.kind = 'more_like', s.created_at_utc, NULL) AS more
            FROM taste_signal s LEFT JOIN track t ON t.id = s.context_track_id
            WHERE s.kind = 'more_like' OR s.kind = 'less_like' AND s.target_type IN ('recording', 'network_track') AND s.created_at_utc >= {ResetAt})
        GROUP BY target
        HAVING at >= max(coalesce(max(more), 0),
            coalesce((SELECT max(f.created_at_utc) FROM feedback f WHERE f.target_type = 'recording' AND f.kind = 'like' AND f.target_id = target), 0))
        """;

    /// <summary>
    /// The disliked recordings, and the numbers of the disliked tracks outside the collection.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <returns>
    /// The recordings, as the signals and the candidates name them.
    /// </returns>
    internal static HashSet<long> Recordings(SqliteConnection connection) => connection.Query(Latest, r => r.GetInt64(0)).ToHashSet();

    /// <summary>
    /// The disliked tracks as a queue and an edition name them: every copy of the recording, and the number the track had outside the
    /// collection before it was downloaded.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <returns>
    /// The tracks with the time of the answer, Unix milliseconds.
    /// </returns>
    internal static Dictionary<long, long> Tracks(SqliteConnection connection)
    {
        var result = new Dictionary<long, long>();
        foreach (var (track, at) in connection.Query(
            $"""
            WITH disliked AS ({Latest})
            SELECT target, at FROM disliked WHERE target < 0
            UNION ALL SELECT t.id, d.at FROM disliked d JOIN track t ON t.recording_id = d.target
            UNION ALL SELECT -n.num, d.at FROM disliked d JOIN track t ON t.recording_id = d.target JOIN network_track n ON n.owned_track_id = t.id
            """, r => (r.GetInt64(0), r.GetInt64(1))))
        {
            result[track] = Math.Max(at, result.GetValueOrDefault(track));
        }

        return result;
    }
}
