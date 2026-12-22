using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// The single tracks of the check: a track without an album, or the only track of its album, is searched as a track.
/// </summary>
public sealed partial class AlbumQualityOffers
{
    // A visible track with a published file that is no part of an album of several tracks.
    private const string SingleTrackFrom = """
        track t JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
        JOIN file f ON f.id = tf.file_id AND f.publish_state = 'published'
        LEFT JOIN release rel ON rel.id = t.release_id
        """;

    private const string SingleTrackWhere = """
        t.state = 'active' AND t.hidden_at IS NULL AND (rel.id IS NULL OR rel.hidden_at IS NULL
            AND NOT EXISTS (SELECT 1 FROM track x WHERE x.release_id = rel.id AND +x.state = 'active' AND x.id <> t.id))
        """;

    internal const string SingleTracks = SingleTrackFrom + " WHERE " + SingleTrackWhere;

    // A copy of the track on its way or waiting for the owner in «Нужна проверка». A download that asks which file to take is not on its way:
    // its copy is out of reach.
    private const string TrackReplacing = """
        EXISTS (SELECT 1 FROM download_job d WHERE d.target_track_id = t.id AND d.target_kind = 'replacement' AND d.superseded = 0
            AND d.state NOT IN ('imported', 'failed', 'cancelled') AND NOT (d.state = 'waiting_for_user' AND d.reason = 'choice_required'))
        OR EXISTS (SELECT 1 FROM file_swap s WHERE s.track_id = t.id AND s.state IN ('review', 'pending'))
        """;

    // The last download «Заменить» queued for the offer «o» did not bring its copy: it failed, its peer went, or it asks for another file. A
    // refusal of the copy check ends the offer instead (replacement_rejection); a download of another copy says nothing of this one.
    private const string TrackLost = """
        EXISTS (SELECT 1 FROM download_job d WHERE d.id = o.job_id
            AND (d.state = 'failed' OR d.state = 'cancelled' AND d.reason = 'peer_unavailable'
                OR d.state = 'waiting_for_user' AND d.reason = 'choice_required'))
        """;

    /// <summary>
    /// Reads the offer of one track.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="token">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// The offer, or <see langword="null"/>.
    /// </returns>
    public async Task<TrackQualityOffer?> FindTrackAsync(long trackId, CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var goal = Goal;
        return await writer.Database.ReadAsync(c => ReadTracks(c, trackId, goal).SingleOrDefault(), token).ConfigureAwait(false);
    }

    /// <summary>
    /// «Не предлагать» of a track: the offer goes, and the track is offered only a copy that is better than this one.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// A task that completes when the answer is saved.
    /// </returns>
    public async Task RefuseTrackAsync(long trackId)
    {
        await writer.ExecuteAsync(c =>
        {
            c.Execute("""
                INSERT INTO track_quality_check (track_id, refused_codec, refused_kbps)
                SELECT track_id, codec, kbps FROM track_quality_offer WHERE track_id = @t
                ON CONFLICT (track_id) DO UPDATE SET refused_codec = excluded.refused_codec, refused_kbps = excluded.refused_kbps
                """, ("@t", trackId));
            c.Execute("DELETE FROM track_quality_offer WHERE track_id = @t", ("@t", trackId));
        }).ConfigureAwait(false);
        Changed?.Invoke();
    }

    /// <summary>
    /// The single tracks whose turn came: never asked about first, then the ones asked about longest ago. A track with another file since its
    /// check, or checked under a lower «Достаточное качество», is due at once.
    /// </summary>
    internal Task<IReadOnlyList<DueTrack>> DueTracksAsync(DateTimeOffset checkedBefore, QualityGoal goal, CancellationToken token) =>
        writer.Database.ReadAsync<IReadOnlyList<DueTrack>>(c => c.Query(
            $"""
            SELECT t.id, tf.file_id, q.refused_codec, q.refused_kbps, f.size || ':' || f.mtime FROM {SingleTrackFrom}
            LEFT JOIN track_quality_check q ON q.track_id = t.id
            WHERE {SingleTrackWhere} AND NOT ({TrackReplacing})
                AND (q.checked_at IS NULL OR q.checked_at <= @before OR q.file_id IS NOT tf.file_id OR coalesce(q.goal, 0) < @goal)
            ORDER BY coalesce(q.asked_at, q.checked_at, 0), t.id
            """,
            r => new DueTrack(r.GetInt64(0), r.GetInt64(1), r.IsDBNull(2) ? null : new QualityFacts(r.GetString(2), r.GetDoubleOrNull(3))
                { Evidence = QualityEvidence.Declared }) { Version = r.GetStringOrNull(4) },
            ("@before", checkedBefore.ToUnixTimeMilliseconds()), ("@goal", (int)goal)), token);

    /// <summary>
    /// The number of single tracks the sources were asked about since a moment.
    /// </summary>
    internal Task<long> TracksAskedSinceAsync(DateTimeOffset since, CancellationToken token) => writer.Database.ReadAsync(
        c => c.Scalar<long>("SELECT count(*) FROM track_quality_check WHERE asked_at > @since", ("@since", since.ToUnixTimeMilliseconds())), token);

    /// <summary>
    /// The sources did not answer about a track: it keeps its turn of the month, behind the others.
    /// </summary>
    internal Task SaveTrackFailureAsync(long trackId) => writer.ExecuteAsync(c => c.Execute("""
        INSERT INTO track_quality_check (track_id, asked_at) SELECT id, @now FROM track WHERE id = @t
        ON CONFLICT (track_id) DO UPDATE SET asked_at = excluded.asked_at
        """, ("@t", trackId), ("@now", Now)));

    /// <summary>
    /// Keeps the tracks that need no request (they reach «Достаточное качество»), all in one go: none of them has an offer any more.
    /// </summary>
    internal async Task SaveSkippedAsync(IReadOnlyList<DueTrack> tracks, QualityGoal goal)
    {
        if (tracks.Count == 0)
            return;
        var gone = await writer.ExecuteAsync(c =>
        {
            var removed = 0;
            foreach (var track in tracks)
            {
                Check(c, track, asked: false, goal);
                removed += c.Execute("DELETE FROM track_quality_offer WHERE track_id = @t", ("@t", track.TrackId));
            }

            return removed > 0;
        }).ConfigureAwait(false);
        if (gone)
            Changed?.Invoke();
    }

    /// <summary>
    /// Keeps what a look at a track found: the offer with the copy it found, or none.
    /// </summary>
    internal async Task SaveTrackAsync(DueTrack track, bool asked, QualityFacts current, CopyCandidate? better, QualityGoal goal, StoredTrackCopy? copy)
    {
        var changed = await writer.ExecuteAsync(c =>
        {
            // The track may have gone while the sources were asked.
            if (!Check(c, track, asked, goal))
                return false;
            var gone = c.Execute("DELETE FROM track_quality_offer WHERE track_id = @t", ("@t", track.TrackId)) > 0;
            if (better is null)
                return gone;
            c.Execute("""
                INSERT INTO track_quality_offer (track_id, file_id, version, candidate_key, source, codec, kbps, quality, current_quality, copy_json, found_at)
                VALUES (@t, @file, @version, @key, @source, @codec, @kbps, @quality, @current, @copy, @now)
                """, ("@t", track.TrackId), ("@file", track.FileId), ("@version", track.Version), ("@key", better.Ref.Key), ("@source", better.Source),
                ("@codec", better.Quality.Codec), ("@kbps", better.Quality.Kbps), ("@quality", better.Quality.Caption), ("@current", current.Caption),
                ("@copy", copy is null ? null : StoredCopies.Write(copy)), ("@now", Now));
            return true;
        }).ConfigureAwait(false);
        if (changed)
            Changed?.Invoke();
    }

    /// <summary>
    /// Reads the copy an offer of a track keeps, while the offer is the one that was shown.
    /// </summary>
    /// <param name="offer">
    /// The offer as it was shown.
    /// </param>
    /// <returns>
    /// Whether the offer still holds, and its copy: <see langword="null"/> for an offer of an earlier version, which keeps none.
    /// </returns>
    internal Task<(bool Holds, StoredTrackCopy? Copy)> TrackCopyOfAsync(TrackQualityOffer offer) => writer.Database.ReadAsync(c =>
        Same(offer, ReadTracks(c, offer.TrackId, Goal).SingleOrDefault())
            ? (true, StoredCopies.ReadTrack(c.Scalar<string?>("SELECT copy_json FROM track_quality_offer WHERE track_id = @t", ("@t", offer.TrackId))))
            : (false, null));

    private bool Check(SqliteConnection c, DueTrack track, bool asked, QualityGoal goal) => c.Execute("""
        INSERT INTO track_quality_check (track_id, asked_at, checked_at, file_id, goal) SELECT id, @asked, @now, @file, @goal FROM track WHERE id = @t
        ON CONFLICT (track_id) DO UPDATE SET asked_at = coalesce(excluded.asked_at, asked_at), checked_at = excluded.checked_at,
            file_id = excluded.file_id, goal = excluded.goal
        """, ("@t", track.TrackId), ("@asked", asked ? Now : null), ("@now", Now), ("@file", track.FileId), ("@goal", (int)goal)) > 0;

    private static List<TrackQualityOffer> ReadTracks(SqliteConnection c, long? trackId, QualityGoal goal) => c.Query(
        $"""
        SELECT t.id, t.release_id, coalesce(t.title_override, rec.title), coalesce(ar.name, ''), coalesce(ra.sha256, fa.sha256),
            o.source, o.quality, o.current_quality, o.found_at, o.copy_json IS NOT NULL, o.unavailable_at IS NOT NULL OR {TrackLost}, o.file_id
        FROM track_quality_offer o JOIN track t ON t.id = o.track_id
        JOIN recording rec ON rec.id = t.recording_id
        JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1 AND tf.file_id = o.file_id
        JOIN file f ON f.id = tf.file_id
        LEFT JOIN release rel ON rel.id = t.release_id
        LEFT JOIN artwork ra ON ra.id = rel.artwork_id
        LEFT JOIN artwork fa ON fa.id = f.artwork_id
        LEFT JOIN artist ar ON ar.id = (SELECT rc.artist_id FROM recording_credit rc
            WHERE rc.recording_id = rec.id AND rc.role = 'primary' ORDER BY rc.position LIMIT 1)
        WHERE (@t IS NULL OR t.id = @t) AND t.state = 'active' AND t.hidden_at IS NULL AND (rel.id IS NULL OR rel.hidden_at IS NULL)
            AND NOT ({TrackReplacing})
            AND NOT EXISTS (SELECT 1 FROM replacement_rejection x WHERE x.track_id = t.id AND x.candidate_key = o.candidate_key
                AND x.created_at >= o.found_at)
        ORDER BY o.found_at DESC, t.id
        """,
        r => new TrackQualityOffer(r.GetInt64(0), r.GetInt64OrNull(1), r.GetString(2), r.GetString(3), r.GetStringOrNull(4), r.GetString(5),
            r.GetString(6), r.GetString(7), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8)))
        {
            HasCopy = r.GetBoolean(9), Unavailable = r.GetBoolean(10), FileId = r.GetInt64(11),
        },
        ("@t", trackId))
        // An offer the owner no longer needs: the track reaches «Достаточное качество» now.
        .Where(offer => BetterCopySearch.ReadTrack(c, offer.TrackId) is { } track && AlbumQualityCheck.CanSoundBetter(track.Quality, goal))
        .ToList();
}
