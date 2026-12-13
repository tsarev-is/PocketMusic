using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Signals;

namespace PocketMusic.Core.Playback.Journal;

/// <summary>
/// Persistence over <c>play_event</c> through <see cref="LibraryDbWriter"/>, updating <c>listen_stats</c> atomically
/// whenever a counted event closes.
/// </summary>
public sealed class PlayEventRepository
{
    /// <summary>
    /// Raised after a committed change to the counted listening history.
    /// </summary>
    public event Action? PlaysChanged;

    /// <summary>
    /// Raised after a listen to a track outside the collection has counted as a play, with the stable ID of the track.
    /// </summary>
    public event Action<string>? NetworkPlayCounted;

    private const string SelectColumns =
        """
        SELECT id, coalesce(track_id, recording_id), recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc,
            duration_ms, played_ms, max_pos_ms, end_reason, surface_type, surface_id, initiated_by,
            route, route_name, prev_track_id, signal_ignore, pause_reason, paused_at_utc,
            last_checkpoint_at_utc, counted, exposure_id
        FROM play_event
        """;

    private readonly LibraryDbWriter _writer;

    /// <summary>
    /// Creates a repository backed by the single library database writer.
    /// </summary>
    /// <param name="writer">
    /// The database writer.
    /// </param>
    public PlayEventRepository(LibraryDbWriter writer)
    {
        _writer = writer;
    }

    /// <summary>
    /// Inserts a newly opened listening event with <c>ended_at_utc = NULL</c>.
    /// </summary>
    /// <param name="entry">
    /// Initial event values.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// Primary key of the inserted <c>play_event</c> row.
    /// </returns>
    public async Task<long> InsertOpenAsync(NewPlayEvent entry, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.ExecuteAsync(connection =>
        {
            var network = NetworkTracks.NetworkTrackTable.Read(connection, [entry.TrackId]).FirstOrDefault();
            if (network?.OwnedTrackId is { } owned)
            {
                // Downloaded while the queue still held the number it had before.
                entry = entry with { TrackId = owned, RecordingId = 0 };
                network = null;
            }

            var recordingId = network is not null ? network.TrackId : entry.RecordingId > 0
                ? entry.RecordingId
                : connection.Scalar<long?>("SELECT recording_id FROM track WHERE id = @t", ("@t", entry.TrackId)) ?? entry.TrackId;
            var durationMs = entry.DurationMs > 0
                ? entry.DurationMs
                : network is not null ? network.DurationMs : connection.Scalar<long?>(
                    """
                    SELECT coalesce(
                        (SELECT f.duration_ms FROM v_track_playable_file p JOIN file f ON f.id = p.file_id WHERE p.track_id = t.id),
                        rec.duration_ms)
                    FROM track t JOIN recording rec ON rec.id = t.recording_id
                    WHERE t.id = @t
                    """,
                    ("@t", entry.TrackId)) ?? 0;

            var issue = entry.SurfaceType is PlaybackSurfaces.Playlist or PlaybackSurfaces.Continue
                ? EditionCatalog.ParseIssueId(entry.SurfaceId) : null;
            var (listId, listRow) = ListRowOf(connection, entry, issue);
            var exposure = entry.ExposureId ?? connection.Scalar<long?>(
                "SELECT id FROM exposure WHERE list_id = @list AND position = @row AND track_id = @track", ("@list", listId), ("@row", listRow), ("@track", entry.TrackId));
            return connection.Insert(
                """
                INSERT INTO play_event (
                    track_id, network_track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc,
                    duration_ms, played_ms, max_pos_ms, end_reason, surface_type, surface_id,
                    initiated_by, route, route_name, prev_track_id, signal_ignore,
                    pause_reason, paused_at_utc, last_checkpoint_at_utc, counted, exposure_id, excluded, list_id, list_row, rec_surface)
                VALUES (
                    @track, @network, @recording, @session, @started, @tz, NULL,
                    @duration, 0, @maxPos, NULL, @surfaceType, @surfaceId,
                    @initiatedBy, @route, @routeName, @prevTrack, NULL,
                    NULL, NULL, @started, 0, @exposure, @excluded, @list, @row, coalesce(
                        (SELECT surface FROM exposure WHERE id = @exposure),
                        (SELECT generator FROM generated_issue WHERE id = @issue),
                        (SELECT coalesce(source, kind) FROM playlist WHERE kind = 'generated' AND @surfaceType = 'playlist' AND CAST(id AS TEXT) = @surfaceId)))
                """,
                ("@track", network is null ? entry.TrackId : null),
                ("@network", network?.Id),
                ("@recording", recordingId),
                ("@session", entry.SessionId),
                ("@started", entry.StartedAtUtc),
                ("@tz", entry.TzOffsetMin),
                ("@duration", Math.Max(0, durationMs)),
                ("@maxPos", Math.Max(0, entry.InitialPositionMs)),
                ("@surfaceType", entry.SurfaceType),
                ("@surfaceId", entry.SurfaceId),
                ("@issue", issue),
                ("@initiatedBy", entry.InitiatedBy),
                ("@route", entry.Route.ToCode()),
                ("@routeName", entry.RouteName),
                ("@prevTrack", entry.PrevTrackId),
                ("@exposure", exposure),
                ("@list", listId),
                ("@row", listRow),
                ("@excluded", entry.Excluded));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Updates <c>played_ms</c>, <c>max_pos_ms</c>, and <c>last_checkpoint_at_utc</c> (and optional pause fields) on an open event.
    /// </summary>
    /// <param name="eventId">
    /// Primary key of the open event.
    /// </param>
    /// <param name="playedMs">
    /// Unique played duration so far in milliseconds.
    /// </param>
    /// <param name="maxPosMs">
    /// Furthest track position reached in milliseconds.
    /// </param>
    /// <param name="checkpointAtUtc">
    /// Checkpoint timestamp in Unix milliseconds (UTC).
    /// </param>
    /// <param name="pauseReason">
    /// Current pause reason when paused, or <see langword="null"/> while playing.
    /// </param>
    /// <param name="pausedAtUtc">
    /// Pause start timestamp in Unix milliseconds (UTC) when paused, or <see langword="null"/> while playing.
    /// </param>
    /// <param name="durationMs">
    /// Updated track duration if resolved after start, or <see langword="null"/> to keep the stored duration.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public async Task CheckpointAsync(
        long eventId,
        long playedMs,
        long maxPosMs,
        long checkpointAtUtc,
        PauseReason? pauseReason = null,
        long? pausedAtUtc = null,
        long? durationMs = null,
        CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        await _writer.SavePlaybackCheckpointAsync(connection =>
        {
            connection.Execute(
                """
                UPDATE play_event
                SET played_ms = @played,
                    max_pos_ms = max(max_pos_ms, @maxPos),
                    last_checkpoint_at_utc = @checkpoint,
                    pause_reason = @pauseReason,
                    paused_at_utc = @pausedAt,
                    duration_ms = CASE WHEN @duration > 0 THEN @duration ELSE duration_ms END
                WHERE id = @id AND ended_at_utc IS NULL
                """,
                ("@played", Math.Max(0, playedMs)),
                ("@maxPos", Math.Max(0, maxPosMs)),
                ("@checkpoint", checkpointAtUtc),
                ("@pauseReason", pauseReason.ToCode()),
                ("@pausedAt", pausedAtUtc),
                ("@duration", durationMs ?? 0),
                ("@id", eventId));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes at once that an open listen met «Не учитывать эту сессию»: the mode is kept only in memory, and the process may end
    /// before the listen does.
    /// </summary>
    /// <param name="eventId">
    /// Primary key of the open event.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    internal async Task ExcludeAsync(long eventId, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        await _writer.ExecuteAsync(
            connection => connection.Execute("UPDATE play_event SET excluded = 1 WHERE id = @id AND excluded = 0", ("@id", eventId)), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Closes an open listening event and, if it qualifies as a counted play, updates <c>listen_stats</c> in the same transaction.
    /// </summary>
    /// <param name="eventId">
    /// Primary key of the open event.
    /// </param>
    /// <param name="endedAtUtc">
    /// End timestamp in Unix milliseconds (UTC).
    /// </param>
    /// <param name="playedMs">
    /// Final unique played duration in milliseconds.
    /// </param>
    /// <param name="maxPosMs">
    /// Furthest track position reached in milliseconds.
    /// </param>
    /// <param name="endReason">
    /// Reason the event closed.
    /// </param>
    /// <param name="signalIgnore">
    /// Non-taste-signal annotation, if applicable.
    /// </param>
    /// <param name="durationMs">
    /// Known track duration in milliseconds, or <see langword="null"/> to use the stored duration.
    /// </param>
    /// <param name="pauseReason">
    /// Active pause reason if the event closed while paused, or <see langword="null"/> when closed while playing.
    /// </param>
    /// <param name="pausedAtUtc">
    /// Timestamp (Unix ms UTC) when sound actually paused if the event closed while paused; <see langword="null"/> when closed while playing.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <param name="excluded">
    /// The listen belongs to a session with «Не учитывать эту сессию»: it stays in the history and tells nothing about the taste.
    /// </param>
    /// <param name="reactionSkip">
    /// «Не сейчас» ended the listen: the reaction is written by itself, and the skip says nothing more about the taste.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if the closed event counted as a play; otherwise <see langword="false"/>.
    /// </returns>
    public async Task<bool> CloseAsync(
        long eventId,
        long endedAtUtc,
        long playedMs,
        long maxPosMs,
        PlayEndReason endReason,
        SignalIgnoreReason? signalIgnore = null,
        long? durationMs = null,
        PauseReason? pauseReason = null,
        long? pausedAtUtc = null,
        CancellationToken cancellationToken = default,
        bool excluded = false,
        bool reactionSkip = false)
    {
        string? stream = null;
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var result = await _writer.ExecuteAsync(connection =>
        {
            var open = connection.Query(
                "SELECT track_id, duration_ms, network_track_id FROM play_event WHERE id = @id AND ended_at_utc IS NULL",
                r => (TrackId: r.GetInt64OrNull(0), DurationMs: r.GetInt64(1), Stream: r.GetStringOrNull(2)),
                ("@id", eventId));
            if (open.Count == 0)
            {
                return false;
            }

            var row = open[0];

            var effectiveDuration = durationMs is > 0 ? durationMs.Value : row.DurationMs;
            var clampedPlayed = Math.Max(0, playedMs);
            var counted = JournalCodes.IsCountedPlay(clampedPlayed, effectiveDuration);

            connection.Execute(
                """
                UPDATE play_event
                SET ended_at_utc = @ended,
                    duration_ms = @duration,
                    played_ms = @played,
                    max_pos_ms = max(max_pos_ms, @maxPos),
                    end_reason = @reason,
                    signal_ignore = @ignore,
                    pause_reason = @pauseReason,
                    paused_at_utc = @pausedAt,
                    last_checkpoint_at_utc = @ended,
                    counted = @counted
                WHERE id = @id AND ended_at_utc IS NULL
                """,
                ("@ended", endedAtUtc),
                ("@duration", effectiveDuration),
                ("@played", clampedPlayed),
                ("@maxPos", Math.Max(0, maxPosMs)),
                ("@reason", endReason.ToCode()),
                ("@ignore", signalIgnore.ToCode()),
                ("@pauseReason", pauseReason.ToCode()),
                ("@pausedAt", pausedAtUtc),
                ("@counted", counted ? 1 : 0),
                ("@id", eventId));
            if (excluded)
            {
                connection.Execute("UPDATE play_event SET excluded = 1 WHERE id = @id", ("@id", eventId));
            }

            if (reactionSkip)
            {
                connection.Execute("UPDATE play_event SET reaction_skip = 1 WHERE id = @id", ("@id", eventId));
            }

            Recommendations.Signals.ListenOutcomes.Record(connection, eventId);

            // The counter belongs to the library; the listens of a network track are counted into it when the track is downloaded.
            if (counted && row.TrackId is { } track)
            {
                ListenStatsRepository.RecordCountedPlay(connection, track, endedAtUtc);
            }

            stream = counted ? row.Stream : null;
            return counted;
        }, cancellationToken).ConfigureAwait(false);
        if (result) PlaysChanged?.Invoke();
        if (stream is not null) NetworkPlayCounted?.Invoke(stream);
        return result;
    }

    /// <summary>
    /// Closes every dangling open event (<c>ended_at_utc IS NULL</c>) left by a previous process run with reason
    /// <see cref="PlayEndReason.Killed"/>, <c>ended_at_utc = COALESCE(paused_at_utc, last_checkpoint_at_utc)</c>,
    /// and <see cref="SignalIgnoreReason.ProcessKilled"/>, updating <c>listen_stats</c> for any counted event in the same transaction.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// Number of dangling events closed.
    /// </returns>
    public async Task<int> CloseDanglingAsKilledAsync(CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var result = await _writer.ExecuteAsync(connection =>
        {
            var open = connection.Query(
                """
                SELECT id, track_id, duration_ms, played_ms, coalesce(paused_at_utc, last_checkpoint_at_utc)
                FROM play_event
                WHERE ended_at_utc IS NULL
                ORDER BY id
                """,
                r => (Id: r.GetInt64(0), TrackId: r.GetInt64OrNull(1), DurationMs: r.GetInt64(2), PlayedMs: r.GetInt64(3), EndedAt: r.GetInt64(4)));

            foreach (var item in open)
            {
                var counted = JournalCodes.IsCountedPlay(item.PlayedMs, item.DurationMs);
                connection.Execute(
                    """
                    UPDATE play_event
                    SET ended_at_utc = @ended,
                        end_reason = 'killed',
                        signal_ignore = 'process_killed',
                        counted = @counted
                    WHERE id = @id
                    """,
                    ("@ended", item.EndedAt),
                    ("@counted", counted ? 1 : 0),
                    ("@id", item.Id));
                Recommendations.Signals.ListenOutcomes.Record(connection, item.Id);

                if (counted && item.TrackId is { } track)
                {
                    ListenStatsRepository.RecordCountedPlay(connection, track, item.EndedAt);
                }
            }

            return open.Count;
        }, cancellationToken).ConfigureAwait(false);
        if (result > 0) PlaysChanged?.Invoke();
        return result;
    }

    /// <summary>
    /// Reads one event by ID.
    /// </summary>
    /// <param name="eventId">
    /// Event ID.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels before the read starts.
    /// </param>
    /// <returns>
    /// The event, or <see langword="null"/>.
    /// </returns>
    public async Task<PlayEventRecord?> GetAsync(long eventId, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(
            connection => connection.Query(SelectColumns + " WHERE id = @id", ReadRecord, ("@id", eventId)).FirstOrDefault(),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the most recent event in the journal, if any.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels before the read starts.
    /// </param>
    /// <returns>
    /// The latest event, or <see langword="null"/>.
    /// </returns>
    public async Task<PlayEventRecord?> GetLatestAsync(CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(
            connection => connection.Query(SelectColumns + " ORDER BY id DESC LIMIT 1", ReadRecord).FirstOrDefault(),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the most recent events, newest first.
    /// </summary>
    /// <param name="limit">
    /// Maximum number of events to return.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels before the read starts.
    /// </param>
    /// <returns>
    /// Events ordered by <c>id DESC</c>.
    /// </returns>
    public async Task<IReadOnlyList<PlayEventRecord>> GetRecentAsync(int limit = 20, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync<IReadOnlyList<PlayEventRecord>>(
            connection => connection.Query(SelectColumns + " ORDER BY id DESC LIMIT @limit", ReadRecord, ("@limit", limit)),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads all events in insertion order.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels before the read starts.
    /// </param>
    /// <returns>
    /// Events ordered by <c>id ASC</c>.
    /// </returns>
    public async Task<IReadOnlyList<PlayEventRecord>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync<IReadOnlyList<PlayEventRecord>>(
            connection => connection.Query(SelectColumns + " ORDER BY id ASC", ReadRecord),
            cancellationToken).ConfigureAwait(false);
    }

    // The queue may have been started from an edition that was replaced since: then only what the queue itself knows is used.
    private static (string? List, int? Row) ListRowOf(SqliteConnection connection, NewPlayEvent entry, long? issue)
    {
        if (entry.ListRow is not null || (entry.SurfaceType != PlaybackSurfaces.Playlist && issue is null) || entry.SurfaceId is null)
        {
            return (entry.ListId, entry.ListRow);
        }

        return connection.Query(
            """
            SELECT 'playlist:' || p.id || ':' || p.modified_at, i.pos FROM playlist p JOIN playlist_item i ON i.playlist_id = p.id
            LEFT JOIN generated_issue g ON g.id = @issue
            WHERE p.kind = 'generated' AND i.track_id = @track
                AND p.id = coalesce(g.playlist_id, @id) AND (@issue IS NULL OR g.created_at = p.created_at)
                AND (@list IS NULL OR 'playlist:' || p.id || ':' || p.modified_at = @list) ORDER BY i.pos LIMIT 1
            """,
            r => ((string?)r.GetString(0), (int?)r.GetInt32(1)), ("@id", entry.SurfaceId), ("@issue", issue), ("@track", entry.TrackId), ("@list", entry.ListId))
            .DefaultIfEmpty((entry.ListId, null)).First();
    }

    private static PlayEventRecord ReadRecord(SqliteDataReader r) => new(
        r.GetInt64(0),
        r.GetInt64(1),
        r.GetInt64(2),
        r.GetString(3),
        r.GetInt64(4),
        r.GetInt32(5),
        r.GetInt64OrNull(6),
        r.GetInt64(7),
        r.GetInt64(8),
        r.GetInt64(9),
        JournalCodes.ParseEndReason(r.GetStringOrNull(10)),
        r.GetString(11),
        r.GetStringOrNull(12),
        r.GetString(13),
        JournalCodes.ParseRoute(r.GetString(14)),
        r.GetStringOrNull(15),
        r.GetInt64OrNull(16),
        SignalIgnoreReasonNames.Parse(r.GetStringOrNull(17)),
        JournalCodes.ParsePauseReason(r.GetStringOrNull(18)),
        r.GetInt64OrNull(19),
        r.GetInt64(20),
        r.GetInt64(21) != 0,
        r.GetInt64OrNull(22));
}
