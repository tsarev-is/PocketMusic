using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Publishing;

public sealed partial class FileSwapService
{
    internal IReadOnlyList<TrashedFileCopy> ReadTrash(SqliteConnection c)
    {
        var items = c.Query("""
            SELECT s.id,s.parent_id,s.track_id,coalesce(t.title_override,r.title),
                coalesce((SELECT a.name FROM recording_credit ra JOIN artist a ON a.id=ra.artist_id
                    WHERE ra.recording_id=r.id AND ra.role='primary' ORDER BY ra.position LIMIT 1),''),
                f.size,s.retired_at,s.kind='repair'
            FROM file_swap s JOIN file f ON f.id=s.expected_file_id AND f.path=s.trash_path
            JOIN track t ON t.id=s.track_id JOIN recording r ON r.id=t.recording_id
            WHERE s.previous_removed=0 AND s.retired_at IS NOT NULL AND s.state IN ('retired','done')
            ORDER BY s.retired_at DESC,s.id
            """, r => new TrashedFileCopy(r.GetInt64(0), r.GetInt64OrNull(1) ?? r.GetInt64(0), r.GetInt64(2),
                r.GetString(3), r.GetString(4), r.GetInt64(5), Time(r.GetInt64(6)), r.GetBoolean(7),
                !r.IsDBNull(1), null, null));
        var albums = new Dictionary<long, FileSwapResult>();
        foreach (var item in items.Where(item => item.Album && !item.Damaged).DistinctBy(item => item.GroupId))
            albums[item.GroupId] = CheckUndo(c, item.GroupId, inspectFiles: false);
        return items.Select(item => item.Damaged ? item : item with
        {
            AlbumUndo = albums.GetValueOrDefault(item.GroupId),
            TrackUndo = CheckUndo(c, item.Id, inspectFiles: false),
        }).ToArray();
    }

    internal const string TrashBytes = """
        SELECT coalesce(sum(f.size),0) FROM file f WHERE EXISTS (
            SELECT 1 FROM file_swap s WHERE s.expected_file_id=f.id AND f.path=s.trash_path AND s.previous_removed=0)
        AND NOT EXISTS (SELECT 1 FROM track_file tf WHERE tf.file_id=f.id)
        """;

    /// <summary>
    /// What the previous copies hold and are about to take: the retired copies, and the files of replacements that switched (or wait for their
    /// switch) and are not retired yet.
    /// </summary>
    /// <param name="c">
    /// The connection.
    /// </param>
    /// <param name="except">
    /// The tracks whose files the caller counts itself: a waiting replacement of theirs is not counted twice.
    /// </param>
    /// <returns>
    /// The bytes.
    /// </returns>
    internal static long PreviousBytes(SqliteConnection c, IReadOnlyCollection<long> except) => c.Scalar<long>(TrashBytes)
        + c.Scalar<long>("SELECT coalesce(sum(f.size),0) FROM displaced_file d JOIN file f ON f.id=d.file_id") + c.Scalar<long>("""
        SELECT coalesce(sum(f.size),0) FROM file f WHERE f.id IN (
            SELECT s.expected_file_id FROM file_swap s JOIN file x ON x.id=s.expected_file_id
            WHERE s.track_id IS NOT NULL AND s.undo_of IS NULL AND s.previous_removed=0 AND s.discard_previous=0 AND x.path IS NOT s.trash_path
                AND (s.state='switched' OR s.state='pending' AND s.track_id NOT IN (SELECT value FROM json_each(@except))))
        """, ("@except", "[" + string.Join(',', except.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture))) + "]"));

    /// <summary>
    /// Measures the retired copies that count against the space reserved for quality upgrades.
    /// </summary>
    public async Task<long> GetUpgradeTrashBytesAsync(CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Scalar<long>("""
            SELECT coalesce(sum(f.size),0) FROM file f WHERE EXISTS (
                SELECT 1 FROM file_swap s WHERE s.expected_file_id=f.id AND f.path=s.trash_path
                    AND s.kind='upgrade' AND s.previous_removed=0)
            AND NOT EXISTS (SELECT 1 FROM track_file tf WHERE tf.file_id=f.id)
            """), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Permanently removes a previous copy from the trash if its bytes are unreferenced.
    /// </summary>
    public Task<PurgeResult> PurgePreviousAsync(long id, CancellationToken token = default) =>
        PurgeCopiesAsync(id, null, token);

    internal Task<PurgeResult> PurgeCopiesAsync(long? id, long? limit, CancellationToken token) => RunAsync(async () =>
    {
        var items = await _writer.Database.ReadAsync(c => Read(c, """
            previous_removed=0 AND retired_at IS NOT NULL AND (@id IS NULL OR id=@id)
            AND (@limit IS NULL OR retired_at<=@limit) AND EXISTS (
                SELECT 1 FROM file f WHERE f.id=expected_file_id AND f.path=trash_path)
            """, ("@id", id), ("@limit", limit)), token).ConfigureAwait(false);
        if (!HasAccess) return new(0, 0, items.Count, items.Count > 0);
        var deleted = 0;
        var failed = 0;
        foreach (var row in items.DistinctBy(row => row.Expected!.FileId))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // The owner may delete a copy at any time. Time alone deletes an original only when the file that took its place was read and is
                // whole: otherwise it may be the last copy with that sound.
                var active = limit is not null ? await InspectActiveAsync(row, token).ConfigureAwait(false) : null;
                if (active is { Kept: true })
                {
                    _log.LogInformation($"The original {row.Id} stays: the file that took its place is missing or is another one.");
                    continue;
                }

                var intact = await InspectTrashCopyAsync(row, token).ConfigureAwait(false);
                var purged = await _writer.ExecuteAsync(c =>
                {
                    if (active?.File is { } file && (_files.GetStamp(file.Path) != active.Stamp || ActiveOf(c, row).File != file)) return false;
                    return PurgeCopy(c, row, intact);
                }).ConfigureAwait(false);
                if (purged) deleted++;
                if (!purged) failed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
                _log.LogWarning(ex, "Previous copy {Swap} could not be deleted.", row.Id);
            }
        }
        if (deleted > 0)
            _events.Raise(new LibraryChange(items.Select(row => row.TrackId!.Value).Distinct().ToArray(), LibraryChangeKind.Updated));
        return new PurgeResult(0, deleted, failed, !HasAccess && failed > 0);
    }, token);

    // The digest is computed before the writer transaction and outside the playback lease lock; the transaction rechecks the
    // references, and under the lock only the stamp is compared before the delete.
    private async Task<FileStamp?> InspectTrashCopyAsync(Swap row, CancellationToken token)
    {
        EnsureAccess();
        var file = await _writer.Database.ReadAsync(c => FileOf(c, row.Expected!.FileId), token).ConfigureAwait(false);
        if (file is null || file.Path != row.TrashPath || _files.GetStamp(file.Path) is not { } stamp) return null;
        return Valid(file.Path, row.Expected!.Sha256) && _files.GetStamp(file.Path) == stamp ? stamp : null;
    }

    // What the track of an original plays now, and the hash the app recorded for it: of the file that took the place of the original, or of the one that
    // replaced that file. No file: the track is gone for good.
    private static (FileRow? File, string? Sha, bool Deleted) ActiveOf(SqliteConnection c, Swap row)
    {
        if (c.Scalar<string>("SELECT state FROM track WHERE id=@track", ("@track", row.TrackId)) is null or "deleted") return (null, null, true);
        var file = c.Query("""
            SELECT f.id,f.path,f.sha256,f.size,f.mtime FROM track_file tf JOIN file f ON f.id=tf.file_id
            WHERE tf.track_id=@track AND tf.is_primary=1 AND f.publish_state='published'
            """, MapFile, ("@track", row.TrackId)).SingleOrDefault();
        var sha = file is null ? null : file.Id == row.NewFile ? row.NewSha : c.Scalar<string>("""
            SELECT new_sha256 FROM file_swap WHERE track_id=@track AND new_file_id=@file AND state IN ('switched','retired','done') ORDER BY id DESC LIMIT 1
            """, ("@track", row.TrackId), ("@file", file.Id));
        // A better copy may have got other tags since: it is whole when it is what the library knows. The original of a file that only got other
        // tags is held to what the app wrote then.
        if (!row.Displaced) sha = file?.Sha ?? sha;
        return (file, sha, false);
    }

    private async Task<Active> InspectActiveAsync(Swap row, CancellationToken token)
    {
        var (file, sha, gone) = await _writer.Database.ReadAsync(c => ActiveOf(c, row), token).ConfigureAwait(false);
        if (gone) return new(false, null, null);
        if (file is null || sha is null || _files.GetStamp(file.Path) is not { } stamp || !Valid(file.Path, sha) || _files.GetStamp(file.Path) != stamp)
            return new(true, null, null);
        return new(false, file, stamp);
    }

    // Whether the file that took the place of an original is missing or is another one. inspectFiles: it is read, not only looked up.
    private bool IsActiveLost(SqliteConnection c, Swap row, bool inspectFiles)
    {
        var (file, sha, gone) = ActiveOf(c, row);
        return !gone && (file is null || sha is null || (file.Sha ?? sha) != sha || inspectFiles && !Valid(file.Path, sha));
    }

    // Kept: the file could not be verified, so the original is not deleted.
    private sealed record Active(bool Kept, FileRow? File, FileStamp? Stamp);

    private bool PurgeCopy(SqliteConnection c, Swap row, FileStamp? intact)
    {
        EnsureAccess();
        var version = row.Expected!;
        var file = FileOf(c, version.FileId);
        if (file is null) return true;
        if (file.Path != row.TrashPath || file.Path != TrashPath(file.Id, row.PreviousPath!)
            || c.Scalar<long>("SELECT count(*) FROM track_file WHERE file_id=@id", ("@id", file.Id)) != 0)
            return false;
        return _leases.TryRunUnleased(file.Path, () =>
        {
            // Bytes that did not match the saved digest are left in place, as before; verified bytes must be unchanged.
            if (intact is not null)
            {
                if (_files.GetStamp(file.Path) is { } stamp && stamp != intact)
                    throw new IOException("The previous copy changed after it was checked.");
                _files.Delete(file.Path);
            }
            _crash.Reach("file-swap-trash-deleted");
            EnsureAccess();
            c.Execute("DELETE FROM file WHERE id=@id", ("@id", file.Id));
            c.Execute("UPDATE file_swap SET previous_removed=1 WHERE expected_file_id=@id AND expected_sha256=@sha AND state IN ('switched','retired','done')",
                ("@id", file.Id), ("@sha", version.Sha256));
        });
    }
}
