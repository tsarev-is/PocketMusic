using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library;

/// <summary>
/// Repairs database paths written with a different spelling from the collection's storage provider.
/// </summary>
public sealed class CollectionPathRepair(LibraryDbWriter writer, IStorageAccess storage, IPublishFileSystem files)
{
    internal const string Pending = "collection.path_case.pending";

    internal async Task RunAsync(CancellationToken token)
    {
        if (!await writer.Database.ReadAsync(c => c.Scalar<string>("SELECT value FROM app_state WHERE key=@key", ("@key", Pending)) == "1", token)
            .ConfigureAwait(false))
            return;

        var rows = await writer.Database.ReadAsync(c => c.Query(
            "SELECT id,path,size,mtime,sha256 FROM file WHERE publish_state IN ('published','missing') ORDER BY id",
            r => new IndexedFile(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetStringOrNull(4))), token)
            .ConfigureAwait(false);
        var resolver = new CasePath(files, CollectionPaths.Library(storage.CollectionRoot));
        using var pass = files.BeginReadPass();
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (resolver.ExistingFile(row.Path) is not { } actual || actual.Path == row.Path || row.Size != actual.Stamp.Size)
                continue;
            if (row.Hash is { } hash ? files.ComputeSha256(actual.Path) != hash : row.Modified != actual.Stamp.MtimeMs)
                continue;
            await writer.ExecuteAsync(c => Repair(c, row, actual), token).ConfigureAwait(false);
        }
        await writer.ExecuteAsync(c => c.Execute("DELETE FROM app_state WHERE key=@key", ("@key", Pending)), token).ConfigureAwait(false);
    }

    private sealed record IndexedFile(long Id, string Path, long Size, long Modified, string? Hash);

    private static void Repair(SqliteConnection c, IndexedFile row, StorageEntry actual)
    {
        if (c.Scalar<string>("SELECT path FROM file WHERE id=@id", ("@id", row.Id)) != row.Path)
            return;

        var duplicate = c.Query("SELECT id,sha256 FROM file WHERE path=@path",
            r => (Id: r.GetInt64(0), Hash: r.GetStringOrNull(1)), ("@path", actual.Path)).SingleOrDefault();
        if (duplicate.Id != 0)
        {
            // A scan can index the same bytes via the correctly spelled path before an upgrade.
            // Keep the published file ID and its metadata when the other row is only a scan of those bytes.
            if (row.Hash is null || duplicate.Hash != row.Hash || c.Scalar<long>(
                """
                SELECT EXISTS(SELECT 1 FROM provenance WHERE file_id=@id AND source<>'local_scan')
                    OR EXISTS(SELECT 1 FROM publish_job WHERE file_id=@id)
                    OR EXISTS(SELECT 1 FROM file_swap WHERE expected_file_id=@id OR new_file_id=@id)
                """, ("@id", duplicate.Id)) != 0)
                return;
            MergeScan(c, row.Id, duplicate.Id);
        }

        c.Execute("UPDATE file SET path=@path, mtime=@mtime, publish_state='published', missing_since=NULL WHERE id=@id",
            ("@path", actual.Path), ("@mtime", actual.Stamp.MtimeMs), ("@id", row.Id));
        c.Execute("UPDATE publish_job SET target_path=@path WHERE file_id=@id AND target_path=@old",
            ("@path", actual.Path), ("@id", row.Id), ("@old", row.Path));
        c.Execute("""
            UPDATE file_swap SET previous_path=@path,
                expected_mtime=CASE WHEN expected_mtime=@oldMtime THEN @mtime ELSE expected_mtime END
            WHERE expected_file_id=@id AND previous_path=@old;
            UPDATE file_swap SET target_path=@path WHERE new_file_id=@id AND target_path=@old;
            """, ("@path", actual.Path), ("@mtime", actual.Stamp.MtimeMs), ("@id", row.Id),
            ("@old", row.Path), ("@oldMtime", row.Modified));
        var oldFolder = Path.GetDirectoryName(row.Path) + Path.DirectorySeparatorChar;
        var folder = Path.GetDirectoryName(actual.Path) + Path.DirectorySeparatorChar;
        if (oldFolder != folder)
            c.Execute("""
                INSERT OR IGNORE INTO release_download_origin(folder,album_artist_id,title_norm,release_id)
                SELECT @folder,o.album_artist_id,o.title_norm,o.release_id FROM release_download_origin o
                WHERE o.folder=@old AND o.release_id IN (
                    SELECT t.release_id FROM track_file tf JOIN track t ON t.id=tf.track_id WHERE tf.file_id=@id)
                """, ("@folder", folder), ("@old", oldFolder), ("@id", row.Id));
        c.Execute("UPDATE artwork SET source_path=@path WHERE source_path=@old",
            ("@path", actual.Path), ("@old", row.Path));
    }

    private static void MergeScan(SqliteConnection c, long published, long scanned)
    {
        var tracks = c.Query(
            """
            SELECT t.id, t.release_id, tf.is_primary,
                t.state='active' AND t.hidden_at IS NULL AND (r.id IS NULL OR (a.kind='unknown' AND r.hidden_at IS NULL))
                AND NOT EXISTS (SELECT 1 FROM track_file f WHERE f.track_id=t.id AND f.file_id<>@scan)
                AND NOT EXISTS (SELECT 1 FROM cover_origin WHERE release_id=r.id AND provider='owner')
                AND NOT EXISTS (SELECT 1 FROM playlist_item WHERE track_id=t.id)
                AND NOT EXISTS (SELECT 1 FROM queue_entry WHERE track_id=t.id)
                AND NOT EXISTS (SELECT 1 FROM resume_point WHERE track_id=t.id)
                AND NOT EXISTS (SELECT 1 FROM feedback WHERE (target_type='track' AND target_id=t.id) OR context_track_id=t.id
                    OR (target_type='release_group' AND target_id=r.release_group_id))
                AND NOT EXISTS (SELECT 1 FROM play_event WHERE track_id=t.id OR prev_track_id=t.id)
                AND NOT EXISTS (SELECT 1 FROM listen_stats WHERE track_id=t.id)
                AND NOT EXISTS (SELECT 1 FROM history_listen WHERE track_id=t.id)
                AND NOT EXISTS (SELECT 1 FROM history_choice WHERE track_id=t.id)
                AND NOT EXISTS (SELECT 1 FROM download_job WHERE track_id=t.id)
                AND NOT EXISTS (SELECT 1 FROM import_item WHERE track_id=t.id)
            FROM track_file tf JOIN track t ON t.id=tf.track_id
            LEFT JOIN release r ON r.id=t.release_id LEFT JOIN artist a ON a.id=r.album_artist_id
            WHERE tf.file_id=@scan
            """, r => (Id: r.GetInt64(0), Release: r.GetInt64OrNull(1), Primary: r.GetBoolean(2), Discard: r.GetBoolean(3)),
            ("@scan", scanned));
        c.Execute("DELETE FROM track_file WHERE file_id=@scan", ("@scan", scanned));
        foreach (var track in tracks)
        {
            if (track.Discard)
            {
                c.Execute("DELETE FROM track WHERE id=@id", ("@id", track.Id));
                LibraryIndexer.Cleanup(c, track.Release);
            }
            else
            {
                c.Execute("INSERT OR IGNORE INTO track_file (track_id,file_id,is_primary) VALUES (@track,@file,@primary)",
                    ("@track", track.Id), ("@file", published), ("@primary", track.Primary));
            }
        }
        c.Execute("DELETE FROM file WHERE id=@scan", ("@scan", scanned));
    }
}
