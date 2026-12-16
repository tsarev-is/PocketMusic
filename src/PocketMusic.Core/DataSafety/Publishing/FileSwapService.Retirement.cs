using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Publishing;

public sealed partial class FileSwapService
{
    /// <summary>
    /// Checks availability of an album or individual track undo and gives the position of a blocking track.
    /// </summary>
    public async Task<FileSwapResult> CheckUndoAsync(long id, CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => CheckUndo(c, id, inspectFiles: true), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Restores an album or a single previous copy through the same commit protocol.
    /// </summary>
    public Task<FileSwapResult> UndoAsync(long id, CancellationToken token = default) => RunAsync(async () =>
    {
        if (!HasAccess) return new(id, "unavailable", Access);
        var inverse = await _writer.ExecuteAsync(c =>
        {
            var original = Read(c, "id=@id", ("@id", id)).SingleOrDefault();
            var active = Read(c, "parent_id IS NULL AND undo_of=@id AND state='pending'", ("@id", id)).FirstOrDefault();
            if (active is not null) return Result(active);
            var check = CheckUndo(c, id, inspectFiles: true);
            if (check.State != "available" || original is null) return check;

            var now = Now();
            long? parent = original.TrackId is null
                ? Insert(c, null, null, null, "manual", "pending", now, undo: id)
                : null;
            long child = 0;
            foreach (var member in Members(c, original))
            {
                child = Insert(c, parent, member.TrackId, member.Position, "manual", "pending", now,
                    new(member.NewFile!.Value, member.NewSha!), hash: member.Expected!.Sha256,
                    undo: member.Id, newFile: member.Expected.FileId, discard: member.Retired is null);
            }
            return new FileSwapResult(parent ?? child, "pending");
        }, token).ConfigureAwait(false);
        if (inverse.State != "pending") return inverse;
        _crash.Reach("file-swap-recorded");
        return await ContinueAsync(inverse.Id, token).ConfigureAwait(false);
    }, token);

    /// <summary>
    /// Whether «Отменить» can still bring back every file of a group, as far as the journal knows without reading the files: no previous copy is
    /// gone, and no track has another file since. Without the collection folder this is not known, and the group counts as restorable.
    /// </summary>
    /// <param name="c">
    /// The connection.
    /// </param>
    /// <param name="id">
    /// The group.
    /// </param>
    /// <returns>
    /// <see langword="false"/> once a file of the group cannot come back.
    /// </returns>
    internal bool Restorable(SqliteConnection c, long id) => CheckUndo(c, id, inspectFiles: false) is not { State: "unavailable", Reason: Removed or Changed };

    private FileSwapResult CheckUndo(SqliteConnection c, long id, bool inspectFiles)
    {
        var original = Read(c, "id=@id", ("@id", id)).SingleOrDefault();
        if (original is null || original.Kind == "repair" || !Result(original).Switched)
            return new(id, "unavailable", Removed);
        if (!HasAccess) return new(id, "unavailable", Access);

        foreach (var row in Members(c, original))
        {
            var position = original.TrackId is null ? row.Position : null;
            var old = FileOf(c, row.Expected!.FileId);
            if (row.Removed || row.Discard || old is null || old.Sha != row.Expected.Sha256)
                return new(id, "unavailable", Removed, position);
            var current = Primary(c, row.TrackId!.Value);
            if (current is null || current.Id != row.NewFile || current.Sha != row.NewSha
                || inspectFiles && !Valid(current.Path, row.NewSha!))
                return new(id, "unavailable", Changed, position);
            if (inspectFiles && !Valid(old.Path, row.Expected.Sha256)
                && (row.TrashPath is not { } trash || !Valid(trash, row.Expected.Sha256)))
                return new(id, "unavailable", Removed, position);
        }
        return new(id, "available");
    }

    private async Task FinishSwitchAsync(Swap root, CancellationToken token)
    {
        var rows = await _writer.Database.ReadAsync(c => Members(c, root), token).ConfigureAwait(false);
        if (!root.Notified)
        {
            EnsureAccess();
            var tracks = rows.Select(row => row.TrackId!.Value).ToArray();
            _events.Raise(new LibraryChange(tracks, LibraryChangeKind.Updated)
            {
                PrimaryFilesChanged = true,
                RepairedPath = root.Kind == "repair" ? rows[0].PreviousPath : null,
            });
            await _playlists.RefreshManagedAsync(_storage.CollectionRoot, tracks).ConfigureAwait(false);
            await _writer.ExecuteAsync(c => c.Execute("UPDATE file_swap SET notified=1 WHERE id=@id", ("@id", root.Id)), token)
                .ConfigureAwait(false);
        }
        var scanned = root.MediaScanned;
        if (scanned < 1 && await ScanMediaAsync(root, 1, rows.SelectMany(row => new[] { row.PreviousPath!, row.Target! }), token)
                .ConfigureAwait(false))
            scanned = 1;

        foreach (var row in rows.Where(row => row.State == "switched"))
        {
            token.ThrowIfCancellationRequested();
            await RetireAsync(row, token).ConfigureAwait(false);
        }

        var retired = await _writer.ExecuteAsync(c =>
        {
            if (Members(c, Root(c, root.Id)).Any(row => row.State == "switched")) return false;
            SetGroup(c, root.Id, "retired");
            return true;
        }, token).ConfigureAwait(false);
        if (!retired) return;

        _crash.Reach("file-swap-retired");
        EnsureAccess();
        // The journal finishes only after the system confirmed both scans; an unconfirmed one is repeated by the next reconciliation.
        if (scanned < 1 || !await ScanMediaAsync(root, 2, rows.Select(row => row.PreviousPath!), token).ConfigureAwait(false))
            return;
        foreach (var row in rows.Where(row => row.UndoOf is not null))
            await CleanRestoredArchiveAsync(row, token).ConfigureAwait(false);
        await CleanStagingAsync(root, token).ConfigureAwait(false);
        await _writer.ExecuteAsync(c => SetGroup(c, root.Id, "done"), token).ConfigureAwait(false);
        _crash.Reach("file-swap-done");
        _events.Raise(new LibraryChange(rows.Select(row => row.TrackId!.Value).ToArray(), LibraryChangeKind.Updated));
    }

    private async Task<bool> ScanMediaAsync(Swap root, int stage, IEnumerable<string> paths, CancellationToken token)
    {
        if (root.MediaScanned >= stage) return true;
        EnsureAccess();
        var list = paths.Distinct(StringComparer.Ordinal).ToArray();
        bool confirmed;
        try
        {
            confirmed = _media is IAcknowledgedMediaIndexNotifier acknowledged
                ? await acknowledged.NotifyChangedAsync(list).ConfigureAwait(false)
                : Notify(list);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.LogWarning(ex, "The media index could not be told about swap {Swap}.", root.Id);
            return false;
        }
        if (!confirmed) return false;
        await _writer.ExecuteAsync(c => c.Execute("UPDATE file_swap SET media_scanned=max(media_scanned,@stage) WHERE id=@id",
            ("@stage", stage), ("@id", root.Id)), token).ConfigureAwait(false);
        return true;
    }

    private bool Notify(IReadOnlyList<string> paths)
    {
        _media.NotifyChanged(paths);
        return true;
    }

    private async Task RetireAsync(Swap row, CancellationToken token)
    {
        var archive = await PrepareArchiveAsync(row, token).ConfigureAwait(false);
        await _scan.RunAsync(() => _writer.ExecuteAsync(c => Retire(c, row, archive)), token).ConfigureAwait(false);
    }

    // The copy into the trash and the hashing run outside the writer: on a document provider they take as long as the file is
    // big. The transaction then only compares the stamps taken here.
    private async Task<ArchivePlan?> PrepareArchiveAsync(Swap row, CancellationToken token)
    {
        EnsureAccess();
        var old = row.Expected!;
        var file = await _writer.Database.ReadAsync(c =>
        {
            var found = FileOf(c, old.FileId);
            return found is null || found.Sha != old.Sha256 || IsShared(c, row, found) ? null : found;
        }, token).ConfigureAwait(false);
        if (file is null || row.Removed || file.Path == row.TrashPath || file.Path != row.PreviousPath || !IsLibrary(file.Path)
            || _leases.IsHeld(file.Path))
            return null;
        var original = _files.GetStamp(file.Path);
        var intact = original is not null && Valid(file.Path, old.Sha256) && _files.GetStamp(file.Path) == original;
        var preserved = !row.Discard && InstallCopy(file.Path, row.TrashPath!, old.Sha256);
        return new(intact ? original : null, preserved ? _files.GetStamp(row.TrashPath!) : null);
    }

    private static bool IsShared(SqliteConnection c, Swap row, FileRow file) => c.Scalar<long>("""
        SELECT EXISTS(SELECT 1 FROM track_file WHERE file_id=@file AND (track_id<>@track OR is_primary=1))
        """, ("@file", file.Id), ("@track", row.TrackId)) != 0;

    private bool Retire(SqliteConnection c, Swap row, ArchivePlan? plan)
    {
        EnsureAccess();
        var old = row.Expected!;
        var file = FileOf(c, old.FileId);
        if (file is null || file.Sha != old.Sha256)
        {
            MarkRetired(c, row.Id, removed: true);
            return true;
        }

        if (IsShared(c, row, file) || row.Removed)
        {
            // A successful inverse may already own this link. Only the superseded secondary link is detached.
            DetachPrevious(c, row);
            MarkRetired(c, row.Id, removed: row.Removed || row.Discard);
            return true;
        }

        if (file.Path == row.TrashPath)
        {
            DetachPrevious(c, row);
            MarkRetired(c, row.Id);
            return true;
        }

        if (file.Path != row.PreviousPath || !IsLibrary(file.Path))
        {
            DetachPrevious(c, row);
            MarkRetired(c, row.Id, removed: true);
            return true;
        }

        // Not prepared (the player held the file, or it became shared since): the next reconciliation retries.
        if (_leases.IsHeld(file.Path) || plan is null) return false;
        var archive = row.TrashPath!;
        var preserved = !row.Discard && plan.Archive is { } copied && _files.GetStamp(archive) == copied;
        _crash.Reach("file-swap-before-retire-delete");
        var stampBeforeDelete = _files.GetStamp(file.Path);
        var intactOriginal = stampBeforeDelete is not null && stampBeforeDelete == plan.Original;
        if (!row.Discard && !preserved && intactOriginal)
            throw new IOException("The previous copy could not be stored in the trash.");
        var delete = (preserved || row.Discard) && intactOriginal;

        // Only the destructive step holds the lease lock. Copying and hashing can take a while on a document provider.
        if (!_leases.TryRunUnleased(file.Path, () =>
        {
            EnsureAccess();
            if (!delete) return;
            if (_files.GetStamp(file.Path) != stampBeforeDelete)
                throw new IOException("The superseded file changed during retirement.");
            _files.Delete(file.Path);
        })) return false;

        _crash.Reach("file-swap-retire-deleted");
        EnsureAccess();
        DetachPrevious(c, row);
        if (preserved)
        {
            var stamp = _files.GetStamp(archive) ?? throw new IOException("The trash copy disappeared.");
            c.Execute("""
                UPDATE file SET path=@path,mtime=@mtime,publish_state='publishing' WHERE id=@id;
                UPDATE file_swap SET retired_at=@now WHERE expected_file_id=@id AND expected_sha256=@sha
                    AND previous_removed=0 AND state IN ('switched','retired','done');
                """, ("@path", archive), ("@mtime", stamp.MtimeMs), ("@id", file.Id), ("@sha", old.Sha256), ("@now", Now()));
        }
        else
        {
            c.Execute("DELETE FROM file WHERE id=@id", ("@id", file.Id));
            c.Execute("UPDATE file_swap SET previous_removed=1 WHERE expected_file_id=@id AND expected_sha256=@sha AND state IN ('switched','retired','done')",
                ("@id", file.Id), ("@sha", old.Sha256));
        }
        MarkRetired(c, row.Id, removed: !preserved);
        return true;
    }

    private static void DetachPrevious(SqliteConnection c, Swap row) =>
        c.Execute("DELETE FROM track_file WHERE track_id=@track AND file_id=@file AND is_primary=0",
            ("@track", row.TrackId), ("@file", row.Expected!.FileId));

    private void MarkRetired(SqliteConnection c, long id, bool removed = false) => c.Execute("""
        UPDATE file_swap SET state=CASE WHEN state='switched' THEN 'retired' ELSE state END,
            retired_at=coalesce(retired_at,@now),previous_removed=max(previous_removed,@removed) WHERE id=@id
        """, ("@now", Now()), ("@removed", removed), ("@id", id));

    private async Task CleanRestoredArchiveAsync(Swap row, CancellationToken token)
    {
        await _writer.ExecuteAsync(c =>
        {
            var original = Read(c, "id=@id", ("@id", row.UndoOf)).Single();
            var restored = FileOf(c, row.NewFile!.Value);
            if (restored?.Path == row.Target && original.TrashPath is { } path && Valid(path, row.NewSha!))
            {
                EnsureAccess();
                _files.Delete(path);
            }
        }, token).ConfigureAwait(false);
    }

    private async Task CleanCancelledAsync(Swap root, CancellationToken token)
    {
        // The reservation remains visible to the scanner until both the part and final path are safe.
        var members = await _writer.Database.ReadAsync(c => Members(c, root), token).ConfigureAwait(false);
        foreach (var row in members.Where(row => row.Target is not null))
        {
            EnsureAccess();
            await _writer.ExecuteAsync(c =>
            {
                var target = row.Target!;
                var indexed = c.Scalar<long>("SELECT count(*) FROM file WHERE path=@path", ("@path", target)) != 0;
                if (!indexed)
                {
                    if (Valid(target, row.NewSha!)) _files.Delete(target);
                    _files.Delete(PublishJob.PartPathOf(target));
                }
                c.Execute("UPDATE file_swap SET target_path=NULL WHERE id=@id", ("@id", row.Id));
            }, token).ConfigureAwait(false);
        }
        if (root.Kind == "import")
        {
            await _writer.ExecuteAsync(c => SetGroup(c, root.Id, "review", root.Error, root.ErrorPosition), token).ConfigureAwait(false);
            ReviewsChanged?.Invoke();
        }
        else await CleanStagingAsync(root, token).ConfigureAwait(false);
    }

    private async Task CleanStagingAsync(Swap root, CancellationToken token)
    {
        var members = await _writer.Database.ReadAsync(c => Members(c, root), token).ConfigureAwait(false);
        foreach (var row in members.Where(row => row.Staging is not null))
        {
            token.ThrowIfCancellationRequested();
            if (IsStaging(row.Staging!)) _files.Delete(row.Staging!);
            await _writer.ExecuteAsync(c => c.Execute("UPDATE file_swap SET staging_path=NULL WHERE id=@id", ("@id", row.Id)), token)
                .ConfigureAwait(false);
        }
    }

    private async Task RetireOrphansAsync(CancellationToken token)
    {
        var orphans = await _writer.Database.ReadAsync(c => Read(c, """
            state='done' AND previous_removed=0 AND track_id IS NOT NULL AND EXISTS (
                SELECT 1 FROM file f WHERE f.id=expected_file_id AND f.path=previous_path
                AND NOT EXISTS (SELECT 1 FROM track_file WHERE file_id=f.id))
            """), token).ConfigureAwait(false);
        foreach (var row in orphans)
        {
            try
            {
                await RetireAsync(row, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning(ex, "Unlinked previous copy {Swap} will be retired later.", row.Id);
            }
        }
    }

    private sealed record ArchivePlan(FileStamp? Original, FileStamp? Archive);
}
