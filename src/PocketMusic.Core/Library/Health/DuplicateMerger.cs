using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// The outcome of «Готово» in a group of possible duplicates.
/// </summary>
/// <param name="MergeId">
/// The row of <c>duplicate_merge</c>; 0 when nothing was merged.
/// </param>
/// <param name="Trashed">
/// The tracks that went to the trash.
/// </param>
/// <param name="Undo">
/// «Перемещено в корзину: N · Отменить».
/// </param>
public sealed record DuplicateMergeResult(long MergeId, IReadOnlyList<long> Trashed, LibraryUndo Undo)
{
    /// <summary>
    /// Whether nothing was merged because a copy of the group changed since the sheet was opened (another primary file, other bytes, a
    /// track gone): the group is read again and the owner chooses again.
    /// </summary>
    public bool Changed { get; init; }
}

/// <summary>
/// Merges a group of possible duplicates into the copy the owner keeps: in one transaction of the database writer the
/// playlist rows, the plays and the ♥ move to the kept track and the other tracks go to the trash; the journal row keeps the previous
/// references for «Отменить». No file is touched until the trash expires, so a killed process leaves either the whole merge or none of it,
/// and never a track without a file.
/// </summary>
public sealed class DuplicateMerger(LibraryDbWriter writer, LibraryEvents events, HealthSignals signals, TimeProvider time, ICrashPoint? crash = null)
{
    /// <summary>
    /// The crash point after the references moved and before the copies go to the trash, inside the transaction.
    /// </summary>
    public const string CrashMoved = "health.merge.moved";

    /// <summary>
    /// Keeps one copy of a group and moves the rest to the trash, provided every copy is still the one the owner saw.
    /// </summary>
    /// <param name="kept">
    /// The copy the owner keeps.
    /// </param>
    /// <param name="others">
    /// The other copies of the group as the sheet showed them.
    /// </param>
    /// <returns>
    /// The merge, with its undo; <see cref="DuplicateMergeResult.Changed"/> when a copy changed meanwhile.
    /// </returns>
    public Task<DuplicateMergeResult> MergeAsync(DuplicateCopy kept, IReadOnlyList<DuplicateCopy> others) => MergeAsync(kept, others, automatic: false);

    /// <summary>
    /// Merges two copies the app is sure of; the merge is listed with what it did by itself.
    /// </summary>
    /// <param name="pair">
    /// The copies.
    /// </param>
    /// <returns>
    /// The merge.
    /// </returns>
    internal Task<DuplicateMergeResult> MergeAsync(SureCopy pair) => MergeAsync(pair.Kept, [pair.Dropped], automatic: true);

    private async Task<DuplicateMergeResult> MergeAsync(DuplicateCopy kept, IReadOnlyList<DuplicateCopy> others, bool automatic)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var copies = others.Where(copy => copy.TrackId != kept.TrackId).DistinctBy(copy => copy.TrackId).ToList();
        var (mergeId, trashed, pins, changed) = await writer.ExecuteAsync(c =>
        {
            // The primary file of every copy is still the version the sheet showed: otherwise another copy would go to the trash.
            if (!copies.Prepend(kept).All(copy => Current(c, copy)))
                return (0L, new List<long>(), new List<RemovedPin>(), true);
            var (id, gone, removed) = Merge(c, kept.TrackId, copies.Select(copy => copy.TrackId).ToList(), now);
            if (automatic && id != 0)
            {
                c.Execute("UPDATE duplicate_merge SET automatic = 1 WHERE id = @id", ("@id", id));
            }

            return (id, gone, removed, false);
        }).ConfigureAwait(false);
        if (mergeId == 0)
        {
            return new DuplicateMergeResult(0, [], new LibraryUndo(() => Task.CompletedTask)) { Changed = changed };
        }

        events.Raise(new LibraryChange(trashed, LibraryChangeKind.Trashed));
        events.Raise(new LibraryChange([kept.TrackId], LibraryChangeKind.Updated));
        signals.Raise();
        return new DuplicateMergeResult(mergeId, trashed, new LibraryUndo(() => UndoAsync(mergeId, pins)));
    }

    private static bool Current(SqliteConnection c, DuplicateCopy copy) => c.Scalar<long>(
        """
        SELECT count(*) FROM v_track_visible t JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1 JOIN file f ON f.id = tf.file_id
        WHERE t.id = @t AND f.id = @f AND f.sha256 IS @sha AND f.publish_state = 'published'
        """, ("@t", copy.TrackId), ("@f", copy.FileId), ("@sha", copy.Sha256)) == 1;

    /// <summary>
    /// Undoes a merge: the copies come back from the trash and the playlists, plays and ♥ return to their tracks.
    /// </summary>
    /// <param name="mergeId">
    /// The merge.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when there was nothing to put back.
    /// </returns>
    public Task<bool> UndoAsync(long mergeId) => UndoAsync(mergeId, []);

    private async Task<bool> UndoAsync(long mergeId, IReadOnlyList<RemovedPin> pins)
    {
        var (kept, restored) = await writer.ExecuteAsync(c => Undo(c, mergeId, pins)).ConfigureAwait(false);
        if (kept == 0)
        {
            return false;
        }

        events.Raise(new LibraryChange(restored, LibraryChangeKind.Restored));
        events.Raise(new LibraryChange([kept], LibraryChangeKind.Updated));
        signals.Raise();
        return true;
    }

    private (long Id, List<long> Trashed, List<RemovedPin> Pins) Merge(SqliteConnection c, long kept, List<long> others, long now)
    {
        var keptRecording = c.Scalar<long?>("SELECT recording_id FROM track WHERE id = @id AND state = 'active'", ("@id", kept));
        var active = others.Where(id => c.Scalar<long>("SELECT count(*) FROM track WHERE id = @id AND state = 'active'", ("@id", id)) > 0).ToList();
        if (keptRecording is null || active.Count == 0)
        {
            return (0, [], []);
        }

        var merge = c.Insert("INSERT INTO duplicate_merge (kept_track_id, created_at) VALUES (@k, @now)", ("@k", kept), ("@now", now));
        // The kept track's own count before the merge (ref_b NULL: it had none), so that the undo takes back only what the merge added.
        Snapshot(c, merge, kept);

        // First: the recaps write their playlists anew, and the rows moved below are those of the other playlists.
        Recommendations.Recaps.RecapStore.MergeTracks(c, kept, active, now);
        foreach (var other in active)
        {
            var recording = c.Scalar<long>("SELECT recording_id FROM track WHERE id = @id", ("@id", other));
            c.Execute(
                """
                INSERT INTO duplicate_merge_move (merge_id, kind, ref_a, old_track)
                SELECT @m, 'playlist_item', entry_id, track_id FROM playlist_item WHERE track_id = @o;
                UPDATE playlist_item SET track_id = @k WHERE track_id = @o;
                INSERT INTO duplicate_merge_move (merge_id, kind, ref_a, old_track, old_recording)
                SELECT @m, 'play_event', id, track_id, recording_id FROM play_event WHERE track_id = @o;
                UPDATE play_event SET track_id = @k, recording_id = @kr WHERE track_id = @o;
                """,
                ("@m", merge), ("@o", other), ("@k", kept), ("@kr", keptRecording));
            Snapshot(c, merge, other);
            c.Execute(
                """
                INSERT INTO listen_stats (track_id, play_count, last_played_at_utc)
                SELECT @k, play_count, last_played_at_utc FROM listen_stats WHERE track_id = @o
                ON CONFLICT (track_id) DO UPDATE SET play_count = play_count + excluded.play_count,
                    last_played_at_utc = max(last_played_at_utc, excluded.last_played_at_utc);
                DELETE FROM listen_stats WHERE track_id = @o;
                """,
                ("@o", other), ("@k", kept));
            if (recording != keptRecording)
            {
                foreach (var like in c.Query(
                    "SELECT kind, surface FROM feedback WHERE target_type = 'recording' AND target_id = @r AND kind = 'like'",
                    r => (Kind: r.GetString(0), Surface: r.GetString(1)), ("@r", recording)))
                {
                    var added = c.Query(
                        """
                        INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface, context_track_id)
                        VALUES ('recording', @kr, @kind, @now, @surface, @k)
                        ON CONFLICT (target_type, target_id, kind) DO NOTHING RETURNING id
                        """,
                        r => r.GetInt64(0), ("@kr", keptRecording), ("@kind", like.Kind), ("@now", now), ("@surface", like.Surface), ("@k", kept));
                    foreach (var id in added)
                    {
                        c.Execute("INSERT INTO duplicate_merge_move (merge_id, kind, ref_a) VALUES (@m, 'feedback', @id)", ("@m", merge), ("@id", id));
                    }
                }
            }
        }

        crash?.Reach(CrashMoved);
        foreach (var other in active)
        {
            c.Execute("UPDATE track SET state = 'trashed', trashed_at = @now WHERE id = @o AND state = 'active'", ("@o", other), ("@now", now));
            c.Execute("INSERT INTO duplicate_merge_move (merge_id, kind, ref_a) VALUES (@m, 'trashed', @o)", ("@m", merge), ("@o", other));
        }

        return (merge, active, PinService.RemoveUnavailable(c));
    }

    private static void KeepApart(SqliteConnection c, long kept, long other, long now)
    {
        DuplicateCopy Copy(long track) => c.Query("SELECT f.id, f.sha256 FROM track_file tf JOIN file f ON f.id = tf.file_id WHERE tf.track_id = @t ORDER BY tf.is_primary DESC LIMIT 1",
            r => DuplicateCopy.OfFile(track, r.GetInt64(0), "", r.GetStringOrNull(1)), ("@t", track)).FirstOrDefault() ?? DuplicateCopy.OfFile(track, 0, "", null);
        var (a, b) = (Copy(kept), Copy(other));
        foreach (var key in new[] { DuplicateFinder.PairKey(a, b), DuplicateFinder.FilePairKey(a, b) })
        {
            c.Execute("INSERT OR IGNORE INTO health_dismissal (kind, subject_key, created_at) VALUES ('duplicate_pair', @k, @now)", ("@k", key), ("@now", now));
        }
    }

    private static void Snapshot(SqliteConnection c, long merge, long track)
    {
        var row = c.Query("SELECT play_count, last_played_at_utc FROM listen_stats WHERE track_id = @t",
            r => (Count: r.GetInt64(0), Last: r.GetInt64(1)), ("@t", track));
        c.Execute(
            "INSERT INTO duplicate_merge_move (merge_id, kind, ref_a, ref_b, extra) VALUES (@m, 'listen_stats', @t, @count, @last)",
            ("@m", merge), ("@t", track), ("@count", row.Count == 0 ? null : row[0].Count), ("@last", row.Count == 0 ? null : row[0].Last));
    }

    private (long Kept, List<long> Restored) Undo(SqliteConnection c, long merge, IReadOnlyList<RemovedPin> pins)
    {
        var kept = c.Scalar<long?>("SELECT kept_track_id FROM duplicate_merge WHERE id = @m AND undone_at IS NULL", ("@m", merge));
        if (kept is null)
        {
            return (0, []);
        }

        var restored = c.Query(
            """
            UPDATE track SET state = 'active', trashed_at = NULL
            WHERE state = 'trashed' AND id IN (SELECT ref_a FROM duplicate_merge_move WHERE merge_id = @m AND kind = 'trashed')
            RETURNING id
            """, r => r.GetInt64(0), ("@m", merge));
        var created = c.Scalar<long>("SELECT created_at FROM duplicate_merge WHERE id = @m", ("@m", merge));
        c.Execute(
            """
            UPDATE playlist_item SET track_id = (SELECT old_track FROM duplicate_merge_move m
                WHERE m.merge_id = @m AND m.kind = 'playlist_item' AND m.ref_a = playlist_item.entry_id)
            WHERE track_id = @k AND entry_id IN (SELECT ref_a FROM duplicate_merge_move WHERE merge_id = @m AND kind = 'playlist_item');
            UPDATE play_event SET
                track_id = (SELECT old_track FROM duplicate_merge_move m WHERE m.merge_id = @m AND m.kind = 'play_event' AND m.ref_a = play_event.id),
                recording_id = (SELECT old_recording FROM duplicate_merge_move m WHERE m.merge_id = @m AND m.kind = 'play_event' AND m.ref_a = play_event.id)
            WHERE id IN (SELECT ref_a FROM duplicate_merge_move WHERE merge_id = @m AND kind = 'play_event');
            DELETE FROM feedback WHERE id IN (SELECT ref_a FROM duplicate_merge_move WHERE merge_id = @m AND kind = 'feedback');
            """,
            ("@m", merge), ("@k", kept));

        Recommendations.Recaps.RecapStore.UndoMergeTracks(c, kept.Value, c.Query("SELECT ref_a FROM duplicate_merge_move WHERE merge_id = @m AND kind = 'trashed'",
            r => r.GetInt64(0), ("@m", merge)), time.GetUtcNow().ToUnixTimeMilliseconds());

        // The kept track gives back exactly what the merge added; its plays after the merge stay.
        var moved = c.Scalar<long>(
            "SELECT coalesce(sum(ref_b), 0) FROM duplicate_merge_move WHERE merge_id = @m AND kind = 'listen_stats' AND ref_a <> @k",
            ("@m", merge), ("@k", kept));
        var keptBefore = c.Query("SELECT ref_b, extra FROM duplicate_merge_move WHERE merge_id = @m AND kind = 'listen_stats' AND ref_a = @k",
            r => (Count: r.GetInt64OrNull(0), Last: r.GetInt64OrNull(1)), ("@m", merge), ("@k", kept)).FirstOrDefault();
        c.Execute(
            """
            UPDATE listen_stats SET play_count = max(0, play_count - @moved),
                last_played_at_utc = CASE WHEN last_played_at_utc > @created THEN last_played_at_utc ELSE coalesce(@last, last_played_at_utc) END
            WHERE track_id = @k;
            DELETE FROM listen_stats WHERE track_id = @k AND play_count = 0 AND @had IS NULL AND last_played_at_utc <= @created;
            INSERT OR REPLACE INTO listen_stats (track_id, play_count, last_played_at_utc)
            SELECT ref_a, ref_b, extra FROM duplicate_merge_move WHERE merge_id = @m AND kind = 'listen_stats' AND ref_a <> @k AND ref_b IS NOT NULL;
            UPDATE duplicate_merge SET undone_at = @now WHERE id = @m;
            """,
            ("@moved", moved), ("@created", created), ("@last", keptBefore.Last), ("@had", keptBefore.Count), ("@k", kept), ("@m", merge),
            ("@now", time.GetUtcNow().ToUnixTimeMilliseconds()));
        foreach (var pin in pins)
        {
            PinService.Restore(c, pin);
        }

        if (c.Scalar<long>("SELECT automatic FROM duplicate_merge WHERE id = @m", ("@m", merge)) == 1)
        {
            // The owner says these are two songs: the app does not merge them again.
            foreach (var other in restored)
            {
                KeepApart(c, kept.Value, other, time.GetUtcNow().ToUnixTimeMilliseconds());
            }
        }

        return (kept.Value, restored);
    }
}
