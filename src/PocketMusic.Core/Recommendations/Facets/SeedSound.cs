using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Taste;

namespace PocketMusic.Core.Recommendations.Facets;

/// <summary>
/// The sound a radio looks for: the middle of its seed, moved to what the owner accepted in this session and away from what was skipped. It is
/// computed anew from the seed every time, so a radio never loses it.
/// </summary>
internal static class SeedSound
{
    /// <summary>
    /// Finds the sound.
    /// </summary>
    /// <param name="space">
    /// The sounds of the library.
    /// </param>
    /// <param name="seed">
    /// The recordings of the seed.
    /// </param>
    /// <param name="accepted">
    /// The recordings that were finished or got a ♥, in their order.
    /// </param>
    /// <param name="skipped">
    /// The recordings that were skipped early.
    /// </param>
    /// <returns>
    /// A vector of length 1, or <see langword="null"/> when the seed was not analysed.
    /// </returns>
    internal static float[]? Find(SoundSpace space, IEnumerable<long> seed, IEnumerable<long> accepted, IEnumerable<long> skipped)
    {
        if (SoundSpace.Middle(Known(space, seed)) is not { } start)
        {
            return null;
        }

        float[]? session = null;
        foreach (var vector in Known(space, accepted))
        {
            if (session is null)
            {
                session = (float[])vector.Clone();
                continue;
            }

            for (var i = 0; i < session.Length; i++)
            {
                session[i] = (float)((1 - FacetTuning.SessionShare) * session[i] + FacetTuning.SessionShare * vector[i]);
            }
        }

        var moved = new float[start.Length];
        SoundSpace.Add(moved, start, FacetTuning.SeedShare);
        if (session is not null && SoundSpace.Normalize(session))
        {
            SoundSpace.Add(moved, session, FacetTuning.AcceptedShare);
        }

        if (SoundSpace.Middle(Known(space, skipped)) is { } away)
        {
            SoundSpace.Add(moved, away, -FacetTuning.SkippedShare);
        }

        return SoundSpace.Normalize(moved) ? moved : start;
    }

    /// <summary>
    /// What the owner did with the tracks of a radio in the session of now. The same track played from an album, or by this radio before a
    /// break, says nothing about where the radio should go; what still waits in the queue has not sounded at all.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <param name="lists">
    /// The lists the radio was recorded under.
    /// </param>
    /// <param name="now">
    /// The moment.
    /// </param>
    /// <returns>
    /// The recordings that were finished or got a ♥, in the order they played, and the ones that were skipped early.
    /// </returns>
    internal static (List<long> Accepted, List<long> Skipped) ReadSession(SqliteConnection connection, IReadOnlyCollection<string> lists, long now)
    {
        var latest = connection.Query(
            """
            SELECT session_id, coalesce(paused_at_utc, ended_at_utc, last_checkpoint_at_utc) FROM play_event
            WHERE surface_type <> 'import' AND started_at_utc <= @now ORDER BY started_at_utc DESC, id DESC LIMIT 1
            """,
            r => (Session: r.GetString(0), At: r.GetInt64(1)), ("@now", now)).FirstOrDefault();
        if (latest.Session is null || now - latest.At > (long)JournalTuning.DefaultInactivityThreshold.TotalMilliseconds)
        {
            return ([], []);
        }

        var listens = connection.Query(
            $"""
            SELECT coalesce(e.track_id, e.recording_id), e.recording_id, e.outcome, EXISTS (SELECT 1 FROM feedback f WHERE f.target_type = 'recording' AND f.kind = 'like' AND f.target_id = e.recording_id
                AND f.created_at_utc >= e.started_at_utc)
            FROM play_event e WHERE e.session_id = @session AND e.list_id IN (SELECT value FROM json_each(@lists)) AND e.started_at_utc <= @now AND {TasteEvents.CountedListen}
            ORDER BY e.started_at_utc, e.id
            """,
            r => (Track: r.GetInt64(0), Recording: r.GetInt64(1), Outcome: r.GetStringOrNull(2), Liked: r.GetBoolean(3)),
            ("@session", latest.Session), ("@lists", JsonSerializer.Serialize(lists.ToArray(), RecommendationJson.Default.StringArray)), ("@now", now));
        var last = listens.GroupBy(l => l.Track).Select(g => g.Last()).ToArray();
        return (last.Where(l => l.Liked || l.Outcome is "finished" or "repeat").Select(l => l.Recording).ToList(),
            last.Where(l => !l.Liked && l.Outcome == "early_skip").Select(l => l.Recording).ToList());
    }

    private static IEnumerable<float[]> Known(SoundSpace space, IEnumerable<long> recordings) =>
        recordings.Where(space.Tracks.ContainsKey).Select(id => space.Tracks[id].Vector);
}
