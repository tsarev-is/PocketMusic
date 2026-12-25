using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Playback;

/// <summary>
/// Stores playback checkpoints in SQLite through the single library writer.
/// </summary>
public sealed class PlaybackSnapshotStore(LibraryDbWriter writer, TimeProvider clock,
    ILogger<PlaybackSnapshotStore> logger, Platform.IStorageAccess? storage = null) : IPlaybackSnapshotStore
{
    /// <inheritdoc />
    public async Task<PlaybackSnapshot> ReadAsync()
    {
        if (storage?.AwaitingUpgradeGrant == true)
            return await Task.Run(() => UpgradeDatabasePreview.Read(writer.Database, connection =>
            {
                var version = MigrationRunner.GetVersion(connection);
                return version < 2 ? PlaybackSnapshot.Empty : ReadSnapshot(connection, version);
            })).ConfigureAwait(false);

        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(connection => ReadSnapshot(connection, int.MaxValue)).ConfigureAwait(false);
    }

    private static PlaybackSnapshot ReadSnapshot(SqliteConnection connection, int version)
    {
        // An older database is read before its migration (the folder still waits for the owner's grant).
        var beforeListeningJournal = version < 5;
        var selected = beforeListeningJournal ? "NULL" : "user_selected_entry_id";
        var origin = beforeListeningJournal ? "'tracks', NULL, 'auto'" : "origin_surface_type, origin_surface_id, origin_initiated_by";
        var recommendation = version < 38 ? "NULL, NULL, NULL" : "origin_exposure_id, origin_list_id, origin_list_row";
        var autoplay = version < 39 ? "0" : "autoplay";
        var state = connection.Query(
            $"SELECT current_entry_id, position_ms, shuffle, shuffle_seed, repeat_mode, source_type, source_id, source_title, ended, stop_after_current, {selected}, {autoplay} FROM playback_state WHERE id = 1",
            r => (Current: r.GetInt64OrNull(0), Position: r.GetInt64(1), Shuffle: r.GetBoolean(2), Seed: r.GetInt32(3),
                Repeat: (RepeatMode)r.GetInt32(4),
                Source: r.IsDBNull(5) ? null : new QueueSource(r.GetString(5), r.GetStringOrNull(6), r.GetStringOrNull(7)),
                Ended: r.GetBoolean(8), Stop: r.GetBoolean(9), UserSelected: r.GetInt64OrNull(10), Autoplay: r.GetBoolean(11)));

        if (state.Count == 0)
            return PlaybackSnapshot.Empty;

        var row = state[0];
        // A network track that was downloaded while the queue was saved is the track of the library.
        var (track, network) = version < 53 ? ("q.track_id", "")
            : ("coalesce(q.track_id, n.owned_track_id, -n.num)", "LEFT JOIN network_track n ON n.id = q.network_track_id WHERE q.track_id IS NOT NULL OR n.num IS NOT NULL");
        var entries = connection.Query(
            $"SELECT q.entry_id, {track}, q.part, q.source_index, {origin}, {recommendation} FROM queue_entry q {network} ORDER BY q.seq",
            r => new QueueEntry(
                r.GetInt64(0),
                r.GetInt64(1),
                r.GetString(2) switch { "manual" => QueuePart.Manual, "autoplay" => QueuePart.Autoplay, _ => QueuePart.Source },
                r.GetInt32(3),
                new QueueOrigin(r.GetString(4), r.GetStringOrNull(5), PlaybackInitiatorCodes.Parse(r.GetString(6)), r.GetInt64OrNull(7),
                    r.GetStringOrNull(8), r.GetInt32OrNull(9)))).ToImmutableArray();

        var index = row.Current is { } current ? entries.FindIndex(current) : -1;
        var resolvedIndex = entries.IsEmpty ? -1 : Math.Max(0, index);
        var userSelected = index >= 0 && row.UserSelected == entries[index].EntryId ? row.UserSelected : null;
        return new(new PlaybackQueue
        {
            Entries = entries,
            CurrentIndex = resolvedIndex,
            LastEntryId = entries.Select(entry => entry.EntryId).DefaultIfEmpty().Max(),
            Shuffle = row.Shuffle,
            ShuffleSeed = row.Seed,
            Repeat = row.Repeat,
            Source = row.Source,
            StopAfterCurrent = row.Stop,
            Autoplay = row.Autoplay,
            UserSelectedEntryId = userSelected
        }, index >= 0 ? row.Position : 0, index >= 0 && row.Ended);
    }

    /// <inheritdoc />
    public async Task SaveAsync(PlaybackSnapshot snapshot, bool writeQueue)
    {
        await writer.Ready.ConfigureAwait(false);
        // The time is the one of the last use: a queue that is only saved again after a start was not used, and one of a paired device may be newer.
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        await writer.SavePlaybackCheckpointAsync(connection =>
        {
            var start = clock.GetTimestamp();
            var queue = snapshot.Queue;
            var refreshQueue = writeQueue || (queue.Current is { } current &&
                connection.Scalar<long>("SELECT EXISTS(SELECT 1 FROM queue_entry WHERE entry_id = @id)", ("@id", current.EntryId)) == 0);
            var isEdited = refreshQueue && IsEdited(connection, queue.Entries);
            if (refreshQueue)
                WriteQueue(connection, queue.Entries);

            var rawCurrentId = queue.CurrentIndex >= 0 ? (long?)queue.Entries[queue.CurrentIndex].EntryId : null;
            var userSelectedId = rawCurrentId.HasValue && queue.UserSelectedEntryId == rawCurrentId.Value
                ? queue.UserSelectedEntryId
                : null;
            connection.Execute("""
                INSERT INTO playback_state(id, current_entry_id, position_ms, shuffle, shuffle_seed, repeat_mode,
                    source_type, source_id, source_title, updated_at, ended, stop_after_current, user_selected_entry_id, autoplay)
                VALUES (1, @current, @position, @shuffle, @seed, @repeat, @type, @source, @title, @now, @ended, @stop, @userSelected, @autoplay)
                ON CONFLICT(id) DO UPDATE SET current_entry_id = excluded.current_entry_id, position_ms = excluded.position_ms,
                    shuffle = excluded.shuffle, shuffle_seed = excluded.shuffle_seed, repeat_mode = excluded.repeat_mode,
                    source_type = excluded.source_type, source_id = excluded.source_id, source_title = excluded.source_title,
                    updated_at = CASE WHEN current_entry_id IS excluded.current_entry_id AND position_ms = excluded.position_ms
                        AND shuffle = excluded.shuffle AND repeat_mode = excluded.repeat_mode AND source_type IS excluded.source_type AND source_id IS excluded.source_id
                        AND NOT @edited THEN updated_at ELSE excluded.updated_at END, ended = excluded.ended, stop_after_current = excluded.stop_after_current,
                    user_selected_entry_id = excluded.user_selected_entry_id, autoplay = excluded.autoplay
                """, ("@current", rawCurrentId), ("@position", Math.Max(0, snapshot.PositionMs)),
                ("@shuffle", queue.Shuffle), ("@seed", queue.ShuffleSeed), ("@repeat", (int)queue.Repeat),
                ("@type", queue.Source?.Type), ("@source", queue.Source?.Id), ("@title", queue.Source?.Title),
                ("@now", now), ("@ended", snapshot.Ended), ("@stop", queue.StopAfterCurrent),
                ("@userSelected", userSelectedId), ("@autoplay", queue.Autoplay), ("@edited", isEdited));

            if (refreshQueue)
                logger.LogDebug("PM_PERF queue_write {Count} {Milliseconds:F1} ms", queue.Entries.Length, clock.GetElapsedTime(start).TotalMilliseconds);
        });
    }

    // Whether the owner has changed what is played next. What the app does to a queue nobody uses is no use of it: the tracks it adds after the end,
    // the ones that have left the library, and a track from the network whose file has come.
    private static bool IsEdited(SqliteConnection connection, ImmutableArray<QueueEntry> entries)
    {
        var former = connection.Query(
            """
            SELECT coalesce(q.track_id, -n.num) FROM queue_entry q LEFT JOIN track t ON t.id = q.track_id LEFT JOIN network_track n ON n.id = q.network_track_id
            WHERE q.part <> 'autoplay' AND (n.num IS NOT NULL OR t.state = 'active') ORDER BY q.seq
            """, r => r.GetInt64(0));
        var next = entries.Where(entry => entry.Part != QueuePart.Autoplay).Select(entry => entry.TrackId).ToList();
        return former.Count != next.Count || former.Zip(next).Any(pair => pair.First != pair.Second && !(pair.First < 0 && pair.Second > 0));
    }

    private static void WriteQueue(SqliteConnection connection, ImmutableArray<QueueEntry> entries)
    {
        connection.Execute("DELETE FROM queue_entry");
        using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO queue_entry(entry_id, seq, track_id, network_track_id, part, source_index, origin_surface_type, origin_surface_id, origin_initiated_by,
                origin_exposure_id, origin_list_id, origin_list_row)
            SELECT $id, $seq, $track, $network, $part, $source, $originType, $originId, $originInitiator, $originExposure, $originList, $originRow
            """;
        var id = insert.Parameters.Add("$id", SqliteType.Integer);
        var sequence = insert.Parameters.Add("$seq", SqliteType.Integer);
        var track = insert.Parameters.Add("$track", SqliteType.Integer);
        var network = insert.Parameters.Add("$network", SqliteType.Text);
        var part = insert.Parameters.Add("$part", SqliteType.Text);
        var source = insert.Parameters.Add("$source", SqliteType.Integer);
        var originType = insert.Parameters.Add("$originType", SqliteType.Text);
        var originId = insert.Parameters.Add("$originId", SqliteType.Text);
        var originInitiator = insert.Parameters.Add("$originInitiator", SqliteType.Text);
        var originExposure = insert.Parameters.Add("$originExposure", SqliteType.Integer);
        var originList = insert.Parameters.Add("$originList", SqliteType.Text);
        var originRow = insert.Parameters.Add("$originRow", SqliteType.Integer);
        insert.Prepare();
        var networkIds = NetworkTracks.NetworkTrackTable.Read(connection, entries.Select(entry => entry.TrackId)).ToDictionary(found => found.TrackId, found => found.Id);

        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            string? networkId = null;
            if (entry.IsNetwork && !networkIds.TryGetValue(entry.TrackId, out networkId))
                continue;
            var origin = entry.EffectiveOrigin;
            id.Value = entry.EntryId;
            sequence.Value = index;
            track.Value = entry.IsNetwork ? DBNull.Value : entry.TrackId;
            network.Value = (object?)networkId ?? DBNull.Value;
            part.Value = entry.Part switch { QueuePart.Manual => "manual", QueuePart.Autoplay => "autoplay", _ => "source" };
            source.Value = entry.SourceIndex;
            originType.Value = origin.SurfaceType;
            originId.Value = (object?)origin.SurfaceId ?? DBNull.Value;
            originInitiator.Value = origin.InitiatedBy.ToCode();
            originExposure.Value = (object?)origin.ExposureId ?? DBNull.Value;
            originList.Value = (object?)origin.ListId ?? DBNull.Value;
            originRow.Value = (object?)origin.ListRow ?? DBNull.Value;
            insert.ExecuteNonQuery();
        }
    }
}
