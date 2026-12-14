using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Ranking;

namespace PocketMusic.Core.Recommendations.Evaluation;

/// <summary>
/// A count of plays as a source gave it.
/// </summary>
/// <param name="Source">
/// The source.
/// </param>
/// <param name="Count">
/// The count, or <see langword="null"/> when the source gives none: it is recorded as «нет данных» and never asked for.
/// </param>
public sealed record SourcePopularity(string Source, long? Count);

/// <summary>
/// One recommendation to record.
/// </summary>
/// <param name="CandidateSource">
/// Where the candidate came from.
/// </param>
/// <param name="Score">
/// Its score.
/// </param>
/// <param name="Parts">
/// What the score is made of.
/// </param>
/// <param name="Reason">
/// The reason the owner sees.
/// </param>
/// <param name="TrackId">
/// The track of the library.
/// </param>
/// <param name="ExternalItemId">
/// The item that can be downloaded.
/// </param>
/// <param name="Popularity">
/// The count of plays of an external candidate.
/// </param>
public sealed record ExposureEntry(string CandidateSource, double Score, ScoreParts? Parts, Explanation? Reason, long? TrackId = null, long? ExternalItemId = null,
    SourcePopularity? Popularity = null)
{
    /// <summary>
    /// Describes a ranked track.
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <returns>
    /// The entry.
    /// </returns>
    public static ExposureEntry Of(RankedTrack track) => new(track.Track.Source, track.Score, track.Parts, track.Reason, track.Track.TrackId);

    /// <summary>
    /// Writes the score for <c>playlist_item.score_json</c>, from which the row is recorded once it is seen.
    /// </summary>
    /// <returns>
    /// JSON.
    /// </returns>
    public string ScoreJson() => JsonSerializer.Serialize(new SavedScore(CandidateSource, Score, Parts), RecommendationJson.Default.SavedScore);
}

/// <summary>
/// The score of a track of a generated list, saved with the list.
/// </summary>
/// <param name="Source">
/// Where the candidate came from.
/// </param>
/// <param name="Score">
/// The score.
/// </param>
/// <param name="Parts">
/// What it is made of.
/// </param>
internal sealed record SavedScore(string Source, double Score, ScoreParts? Parts);

/// <summary>
/// The journal of shown recommendations. It never leaves the phone except in the encrypted part of a backup. What the owner did with a
/// recommendation is written into its row by triggers of the database, wherever the owner did it.
/// </summary>
public sealed class ExposureLog(LibraryDbWriter writer, TimeProvider clock, ExcludedSession session)
{
    // The rows of a playlist of the app: a network track of its edition stands beside the tracks of the library, under its own number.
    private const string Rows =
        """
        (SELECT playlist_id, pos, track_id, reason_json, score_json FROM playlist_item WHERE playlist_id = @id
        UNION ALL SELECT e.playlist_id, m.pos, -n.num, m.reason_json, m.score_json FROM generated_issue e JOIN playlist l ON l.id = e.playlist_id AND l.created_at = e.created_at
        JOIN generated_issue_item m ON m.issue_id = e.id JOIN network_track n ON n.id = m.network_track_id WHERE e.playlist_id = @id AND m.track_id IS NULL)
        """;

    /// <summary>
    /// How long a row of a list must stand on the screen to count as shown.
    /// </summary>
    public static readonly TimeSpan VisibleFor = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Records the tracks the app put into the queue.
    /// </summary>
    /// <param name="listId">
    /// The radio or the queue they belong to; positions are unique inside it.
    /// </param>
    /// <param name="surface">
    /// A code of <see cref="RecommendationSurfaces"/>.
    /// </param>
    /// <param name="firstPosition">
    /// The position of the first track.
    /// </param>
    /// <param name="entries">
    /// The tracks in their order.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// The IDs for <see cref="PocketMusic.Core.Playback.QueueContext.ExposureIds"/>, in the same order.
    /// </returns>
    public async Task<IReadOnlyList<long>> QueuedAsync(string listId, string surface, int firstPosition, IReadOnlyList<ExposureEntry> entries,
        CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var (now, excluded) = (Now, session.IsActive);
        return await writer.ExecuteAsync<IReadOnlyList<long>>(
            c => entries.Select((entry, i) => Write(c, listId, surface, firstPosition + i, entry, excluded, now)).ToArray(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Records rows of a generated list that stood on the screen for a second. A row counts once for an edition of the list.
    /// </summary>
    /// <param name="playlistId">
    /// The list.
    /// </param>
    /// <param name="trackIds">
    /// The tracks of the rows.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// A task that completes with the rows recorded.
    /// </returns>
    public async Task ShownAsync(long playlistId, IReadOnlyCollection<long> trackIds, CancellationToken cancellationToken = default)
    {
        if (trackIds.Count == 0)
        {
            return;
        }

        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var (now, excluded) = (Now, session.IsActive);
        var (tracks, parameters) = Sql.InList(trackIds.ToArray());
        await writer.ExecuteAsync(c =>
        {
            foreach (var row in c.Query(
                $"""
                SELECT p.id || ':' || p.modified_at, coalesce(p.source, p.kind), i.pos, i.track_id, i.reason_json, i.score_json
                FROM {Rows} i JOIN playlist p ON p.id = i.playlist_id WHERE p.kind = 'generated' AND i.track_id IN {tracks}
                    AND coalesce(p.source, '') NOT LIKE '{Recaps.RecapNames.SourcePrefix}%'
                """,
                r => (List: r.GetString(0), Surface: r.GetString(1), Position: r.GetInt32(2), Track: r.GetInt64(3), Reason: r.GetStringOrNull(4), Score: r.GetStringOrNull(5)),
                [("@id", playlistId), .. parameters]))
            {
                var score = row.Score is null ? null : JsonSerializer.Deserialize(row.Score, RecommendationJson.Default.SavedScore);
                var list = "playlist:" + row.List;
                var exposure = Write(c, list, row.Surface, row.Position,
                    new ExposureEntry(score?.Source ?? "library", score?.Score ?? 0, score?.Parts, Explanation.FromJson(row.Reason), row.Track), excluded, now);

                // The owner may have started the row before it had stood for a second.
                c.Execute("UPDATE play_event SET exposure_id = @id WHERE list_id = @list AND list_row = @row AND coalesce(track_id, recording_id) = @track AND exposure_id IS NULL",
                    ("@id", exposure), ("@list", list), ("@row", row.Position), ("@track", row.Track));
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Why a track stands in the queue: the reason saved when the app chose it.
    /// </summary>
    /// <param name="exposureId">
    /// The recorded recommendation, if the queue knows it.
    /// </param>
    /// <param name="playlistId">
    /// The list the track plays from.
    /// </param>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="issueId">
    /// The edition of a list of the app the track plays from: its reasons stay when the next edition takes its place.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The reason and its surface, or <see langword="null"/> when the owner chose the track.
    /// </returns>
    public async Task<(Explanation Reason, string Surface)?> WhyAsync(long? exposureId, long? playlistId, long trackId, long? issueId = null,
        CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c =>
        {
            var found = exposureId is { } id
                ? c.Query("SELECT reason_json, surface FROM exposure WHERE id = @id", r => (Json: r.GetStringOrNull(0), Surface: r.GetString(1)), ("@id", id))
                : issueId is { } issue ? c.Query(
                    """
                    SELECT i.reason_json, g.generator FROM generated_issue_item i JOIN generated_issue g ON g.id = i.issue_id
                    LEFT JOIN network_track n ON n.id = i.network_track_id WHERE i.issue_id = @id AND @track IN (i.track_id, -n.num)
                    """,
                    r => (Json: r.GetStringOrNull(0), Surface: r.GetString(1)), ("@id", issue), ("@track", trackId))
                : playlistId is { } playlist ? c.Query(
                    $"""
                    SELECT i.reason_json, coalesce(p.source, p.kind) FROM {Rows} i JOIN playlist p ON p.id = i.playlist_id
                    WHERE p.kind = 'generated' AND i.track_id = @track
                    """,
                    r => (Json: r.GetStringOrNull(0), Surface: r.GetString(1)), ("@id", playlist), ("@track", trackId)) : [];
            return found.Select(f => Explanation.FromJson(f.Json) is { } reason ? ((Explanation, string)?)(reason, f.Surface) : null).FirstOrDefault();
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The reasons saved with a generated list, for the ⓘ of its rows.
    /// </summary>
    /// <param name="playlistId">
    /// The list.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The surface of the list and its reasons by track; empty for a playlist of the owner.
    /// </returns>
    public async Task<(string Surface, IReadOnlyDictionary<long, Explanation> Reasons)> ReasonsAsync(long playlistId, CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c =>
        {
            var rows = c.Query(
                """
                SELECT i.track_id, i.reason_json, coalesce(p.source, p.kind) FROM playlist_item i JOIN playlist p ON p.id = i.playlist_id
                WHERE p.id = @id AND p.kind = 'generated' AND i.track_id IS NOT NULL AND i.reason_json IS NOT NULL
                """,
                r => (Track: r.GetInt64(0), Reason: Explanation.FromJson(r.GetString(1)), Surface: r.GetString(2)), ("@id", playlistId));
            return (rows.FirstOrDefault().Surface ?? string.Empty, (IReadOnlyDictionary<long, Explanation>)rows.Where(r => r.Reason is not null)
                .DistinctBy(r => r.Track).ToDictionary(r => r.Track, r => r.Reason!));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Links a recommended track that was downloaded with the recommendation: the exposure keeps its place, score and percentile and gets
    /// the track and the save, and the download counts for the taste once, however often the job is run.
    /// </summary>
    /// <param name="connection">
    /// The write connection, inside the transaction that ends the download.
    /// </param>
    /// <param name="jobId">
    /// The download (<c>download_job.id</c>); nothing happens when it did not come from a recommendation.
    /// </param>
    /// <param name="trackId">
    /// The published track.
    /// </param>
    /// <param name="now">
    /// Unix milliseconds.
    /// </param>
    internal static void Downloaded(SqliteConnection connection, long jobId, long trackId, long now)
    {
        // A recommended release is an album with its tracks: the first of them to arrive stands for it.
        var found = connection.Query(
            """
            WITH RECURSIVE up (id, parent, exposure, level) AS (
                SELECT id, parent_id, exposure_id, 0 FROM download_job WHERE id = @job
                UNION ALL SELECT p.id, p.parent_id, p.exposure_id, up.level + 1 FROM up JOIN download_job p ON p.id = up.parent WHERE up.exposure IS NULL)
            SELECT x.id, x.surface, x.popularity_pct IS NULL, j.source, j.source_count, t.recording_id FROM download_job j
            JOIN up ON up.exposure IS NOT NULL JOIN exposure x ON x.id = up.exposure JOIN track t ON t.id = @track
            WHERE j.id = @job AND (up.level = 0 OR x.track_id IS NULL)
            """,
            r => (Exposure: r.GetInt64(0), Surface: r.GetString(1), NoData: r.GetBoolean(2), Source: r.GetStringOrNull(3), Count: r.GetInt64OrNull(4), Recording: r.GetInt64(5)),
            ("@track", trackId), ("@job", jobId)).Select(r => ((long Exposure, string Surface, bool NoData, string? Source, long? Count, long Recording)?)r).FirstOrDefault();
        if (found is not { } row)
        {
            return;
        }

        connection.Execute("UPDATE exposure SET track_id = @track, recording_id = @recording, saved_at = coalesce(saved_at, @now) WHERE id = @id",
            ("@track", trackId), ("@recording", row.Recording), ("@now", now), ("@id", row.Exposure));
        if (row is { NoData: true, Source: { } source, Count: { } count })
        {
            connection.Execute("UPDATE exposure SET popularity_source = @source, popularity_pct = @place WHERE id = @id",
                ("@source", source), ("@place", PopularityScale.Place(connection, source, count)), ("@id", row.Exposure));
        }

        connection.Execute(
            """
            INSERT INTO taste_signal (action_id, kind, target_type, target_id, created_at_utc, surface, context_track_id)
            SELECT @action, 'download', 'recording', @recording, @now, @surface, @track WHERE NOT EXISTS (SELECT 1 FROM taste_signal WHERE action_id = @action)
            """,
            ("@action", FormattableString.Invariant($"download:{row.Exposure}")), ("@recording", row.Recording), ("@now", now), ("@surface", row.Surface), ("@track", trackId));
    }

    /// <summary>
    /// The edition of a generated list and the rows of the tracks that are started from it, for the queue.
    /// </summary>
    /// <param name="playlistId">
    /// The list.
    /// </param>
    /// <param name="trackIds">
    /// The tracks in the order of the list.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The edition and a row for every track, or <see langword="null"/> for a list of the owner.
    /// </returns>
    public async Task<(string ListId, IReadOnlyList<int> Rows)?> EditionAsync(long playlistId, IReadOnlyList<long> trackIds, CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c =>
        {
            var rows = c.Query(
                $"""
                SELECT 'playlist:' || p.id || ':' || p.modified_at, i.track_id, i.pos FROM {Rows} i JOIN playlist p ON p.id = i.playlist_id
                WHERE p.kind = 'generated' AND i.track_id IS NOT NULL ORDER BY i.pos
                """,
                r => (List: r.GetString(0), Track: r.GetInt64(1), Row: r.GetInt32(2)), ("@id", playlistId));
            if (rows.Count == 0)
            {
                return null;
            }

            // A track that stands in the list twice takes its rows in turn.
            var places = rows.GroupBy(r => r.Track).ToDictionary(g => g.Key, g => new Queue<int>(g.Select(r => r.Row)));
            return ((string, IReadOnlyList<int>)?)(rows[0].List,
                trackIds.Select(id => places.TryGetValue(id, out var left) ? left.Count > 1 ? left.Dequeue() : left.Peek() : -1).ToArray());
        }, cancellationToken).ConfigureAwait(false);
    }

    private long Now => clock.GetUtcNow().ToUnixTimeMilliseconds();

    private static long Write(SqliteConnection connection, string listId, string surface, int position, ExposureEntry entry, bool excluded, long now)
    {
        var known = connection.Scalar<long?>("SELECT id FROM exposure WHERE list_id = @list AND position = @position", ("@list", listId), ("@position", position));
        if (known is { } id)
        {
            return id;
        }

        double? percentile = entry.Popularity is { Count: { } count } popularity ? PopularityScale.Place(connection, popularity.Source, count) : null;
        return connection.Insert(
            """
            INSERT INTO exposure (list_id, surface, position, track_id, recording_id, external_item_id, candidate_source, score, components_json, reason_json,
                popularity_source, popularity_pct, excluded, shown_at)
            VALUES (@list, @surface, @position, @track, CASE WHEN @track < 0 THEN @track ELSE (SELECT recording_id FROM track WHERE id = @track) END, @external, @source, @score, @parts, @reason,
                @popularitySource, @percentile, @excluded, @now)
            """,
            ("@list", listId), ("@surface", surface), ("@position", position), ("@track", entry.TrackId), ("@external", entry.ExternalItemId),
            ("@source", entry.CandidateSource), ("@score", entry.Score), ("@parts", entry.Parts?.ToJson()), ("@reason", entry.Reason?.ToJson()),
            ("@popularitySource", entry.Popularity?.Source), ("@percentile", percentile), ("@excluded", excluded), ("@now", now));
    }
}
