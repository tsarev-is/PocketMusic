using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Layout;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// What a fix of untidy names changed, inside the transaction that changed it: what its record needs to undo it.
/// </summary>
/// <param name="Disk">
/// The tags of the file before the fix.
/// </param>
/// <param name="Catalogue">
/// The tags the library had before the fix, or <see langword="null"/> when it could not read them.
/// </param>
/// <param name="Path">
/// The path of the file before the fix.
/// </param>
/// <param name="CatalogueOnly">
/// Whether only the library takes the fix: the container of the file cannot be written.
/// </param>
/// <param name="OwnsItem">
/// Whether the fix created the row of <c>enrichment_item</c> that carries its write.
/// </param>
/// <param name="OnlyHere">
/// The names before the fix when the file has none of them (<see cref="CatalogueTags.OnlyHere"/>).
/// </param>
internal sealed record TidyWrite(TagSnapshot Disk, TagSnapshot? Catalogue, string Path, bool CatalogueOnly, bool OwnsItem, TagEdit? OnlyHere = null);

/// <summary>
/// The fixes of untidy names go through the same safe rewrite as the tags of the enrichment and of the owner: the library at once, the file by a
/// checked copy and a journal, not while the track plays or a peer receives it, under the file name of the folder template. Peers see the names and
/// the tags of the files, so a fix goes into the file also when AcoustID alone recognized the recording.
/// </summary>
public sealed partial class FileRewriter
{
    /// <summary>
    /// Saves a fix of untidy names in the library and queues its write into the file. Nothing is done while the collection cannot be read, an earlier
    /// write of the file still waits, or a replacement of the file is on its way: the replacement expects the file as it is.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="edit">
    /// The tags of the fix.
    /// </param>
    /// <param name="source">
    /// The SHA-256 of the file the fix was decided from: no other file gets it, now or when the write is done.
    /// </param>
    /// <param name="identified">
    /// Whether the tags are those of a recording identified by its fingerprint (the file is «найдено» then), not of the rules over the tags.
    /// </param>
    /// <param name="summary">
    /// The album and year of the identified edition.
    /// </param>
    /// <param name="stillWanted">
    /// Asked inside the transaction: whether the fix may still be applied (the owner has not edited the file meanwhile).
    /// </param>
    /// <param name="record">
    /// Records the fix inside the same transaction.
    /// </param>
    /// <param name="automatic">
    /// Whether the fix belongs to the automatic work: its write waits for the conditions of that work.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// <see cref="ApplyResult.Write"/> when the file waits for its write, <see cref="ApplyResult.CatalogueOnly"/> when only the library changed,
    /// <see cref="ApplyResult.Waiting"/> when nothing could be done now, <see cref="ApplyResult.Superseded"/> when the fix is no longer wanted or the
    /// file is gone.
    /// </returns>
    internal async Task<ApplyResult> PlanTidyAsync(long fileId, TagEdit edit, string source, bool identified, string? summary, Func<SqliteConnection, bool> stillWanted,
        Action<SqliteConnection, TidyWrite> record, bool automatic, CancellationToken token)
    {
        edit = edit with { Tidy = true };
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!StorageReady || await _writer.Database.ReadAsync(c => Replacing(c, fileId) || c.Scalar<long>(
                    "SELECT count(*) FROM enrichment_item WHERE file_id = @f AND write_state IS NOT NULL", ("@f", fileId)) > 0, token).ConfigureAwait(false))
            {
                return ApplyResult.Waiting;
            }

            var known = await _writer.Database.ReadAsync(c => CatalogueTags.OnlyHere(c, fileId), token).ConfigureAwait(false);
            if (await ReadEditAsync(fileId, known is null ? edit : TagEdit.Merge(known, edit), token).ConfigureAwait(false) is not { } plan
                || _files.ComputeSha256(plan.Request.Facts.Path) != source)
            {
                return ApplyResult.Superseded;
            }

            var disk = ReadTags(plan.Request.Facts.Path, plan.Request.Facts.Container);
            var writable = TagWriter.CanWrite(plan.Request.Facts.Container.Container);
            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var json = JsonSerializer.Serialize(edit, TagEditJson.Default.TagEdit);
            var done = await _writer.ExecuteAsync(c =>
            {
                if (!stillWanted(c))
                {
                    return ((IndexOutcome Outcome, IReadOnlyList<long> Assembled, bool CatalogueOnly)?)null;
                }

                var identity = identified ? FingerprintIdentity(c, fileId) : null;
                if (identity is not null && !string.Equals(edit.RecordingMbid, identity, StringComparison.OrdinalIgnoreCase))
                {
                    // AcoustID gave the file another recording since the names were looked up.
                    return null;
                }

                var catalogue = CatalogueTags.Read(c, fileId)?.Tags;
                var catalogueOnly = !writable;
                var owns = c.Execute(
                    "INSERT OR IGNORE INTO enrichment_item (file_id, outcome, created_at, updated_at) VALUES (@f, @o, @now, @now)",
                    ("@f", fileId), ("@o", EnrichmentOutcomes.Name(identified ? EnrichmentOutcome.Found : EnrichmentOutcome.Kept)), ("@now", now)) > 0;
                if (edit.Clears("album") || edit.Album is not null && TagNoise.IsJunkAlbum(disk.Album))
                {
                    LeaveAlbum(c, fileId);
                }

                var (indexed, assembled) = EnrichmentStore.Reindex(c, plan.Request, fileId, now);
                if (!catalogueOnly)
                {
                    c.Execute(
                        """
                        UPDATE enrichment_item SET write_state = 'pending', write_tags = @t, write_target = NULL, write_part = NULL, write_old = NULL,
                            write_sha = NULL, write_old_sha = NULL, write_failures = 0, write_automatic = @auto, write_source = @source
                        WHERE file_id = @f
                        """,
                        ("@t", json), ("@auto", automatic ? 1 : 0), ("@source", source), ("@f", fileId));
                }

                if (identified)
                {
                    EnrichmentStore.SetOutcome(c, fileId, EnrichmentOutcome.Found, summary, false, now);
                }

                record(c, new TidyWrite(disk, catalogue, plan.Request.Facts.Path, catalogueOnly, owns, known));
                return (indexed, assembled, catalogueOnly);
            }, token).ConfigureAwait(false);
            if (done is not { } applied)
            {
                return ApplyResult.Superseded;
            }

            LibraryIndexer.RaiseEvents(_events, [applied.Outcome]);
            LibraryIndexer.RaiseAssembled(_events, applied.Assembled);
            return applied.CatalogueOnly ? ApplyResult.CatalogueOnly : ApplyResult.Write;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Takes back a fix of untidy names that only the library took: the library reads the tags of the file again, with what the library alone
    /// had before the fix (the recording AcoustID recognized). The file, which the fix never touched, is not written.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="restore">
    /// What the library alone had before the fix.
    /// </param>
    /// <param name="stillApplied">
    /// Asked inside the transaction: whether the library still has the names of the fix.
    /// </param>
    /// <param name="record">
    /// Records the undo inside the same transaction.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the library has the names of before again.
    /// </returns>
    internal async Task<bool> RestoreTidyCatalogueAsync(long fileId, TagEdit restore, Func<SqliteConnection, bool> stillApplied, Action<SqliteConnection> record,
        CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!StorageReady || await ReadEditAsync(fileId, restore, token).ConfigureAwait(false) is not { } plan
                || _files.ComputeSha256(plan.Request.Facts.Path) != await FixedBytesAsync(fileId, token).ConfigureAwait(false))
            {
                return false;
            }

            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var done = await _writer.ExecuteAsync(c =>
            {
                if (!stillApplied(c))
                {
                    return ((IndexOutcome Outcome, IReadOnlyList<long> Assembled)?)null;
                }

                var indexed = EnrichmentStore.Reindex(c, plan.Request, fileId, now);

                // The owner wants the names as they were: the enrichment does not change them by itself again.
                EnrichmentStore.SetOutcome(c, fileId, EnrichmentOutcome.Kept, null, false, now);
                record(c);
                return indexed;
            }, token).ConfigureAwait(false);
            if (done is not { } restored)
            {
                return false;
            }

            LibraryIndexer.RaiseEvents(_events, [restored.Outcome]);
            LibraryIndexer.RaiseAssembled(_events, restored.Assembled);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Takes back a fix of untidy names in the library and in the file, under the gate of the writes: nothing begins when the file is not the one the
    /// fix left, when somebody holds it, or when its former name belongs to another file now.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="undo">
    /// The edit that puts back what was before the fix.
    /// </param>
    /// <param name="left">
    /// The part of the fix the undo takes back: every field of it has to be in the file still.
    /// </param>
    /// <param name="stillApplied">
    /// Asked under the gate: whether the owner left the file alone since.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// <see cref="TidyUndoResult.Restored"/> only when the file has its former tags and its former path.
    /// </returns>
    internal async Task<TidyUndoResult> UndoTidyAsync(long fileId, TagEdit undo, TagEdit left, Func<SqliteConnection, bool> stillApplied, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (await PendingUndoAsync(fileId, token).ConfigureAwait(false))
            {
                // The library took it back already and the file waited for its turn.
                await RunUnderGateAsync(fileId, null, token).ConfigureAwait(false);
                return await UndoStateAsync(fileId, token).ConfigureAwait(false);
            }

            if (!await TrySettleFirstAsync(fileId, token).ConfigureAwait(false))
            {
                return TidyUndoResult.Busy;
            }

            var (path, track, sha) = await _writer.Database.ReadAsync(c => c.Query(
                """
                SELECT f.path, (SELECT tf.track_id FROM track_file tf WHERE tf.file_id = f.id ORDER BY tf.is_primary DESC, tf.track_id LIMIT 1), f.sha256
                FROM file f WHERE f.id = @f AND f.publish_state = 'published'
                """, r => (r.GetString(0), r.GetInt64OrNull(1), r.GetStringOrNull(2)), ("@f", fileId)).FirstOrDefault(), token).ConfigureAwait(false);
            if (path is null || !StorageReady || !_files.FileExists(path))
            {
                return TidyUndoResult.Failed;
            }

            var current = _files.ComputeSha256(path);
            if (current != await FixedBytesAsync(fileId, token).ConfigureAwait(false))
            {
                // Another program changed or replaced the file since the fix.
                return TidyUndoResult.Changed;
            }

            var pending = await _writer.Database.ReadAsync(c => c.Scalar<string>(
                "SELECT write_tags FROM enrichment_item WHERE file_id = @f AND write_state = 'pending'", ("@f", fileId)), token).ConfigureAwait(false);
            var disk = ReadKnownTags(path, Sniff(path));
            var now = TagEdit.Parse(pending)?.ApplyTo(disk) ?? disk;
            if (!left.IsAlreadyIn(now) || !await _writer.Database.ReadAsync(stillApplied, token).ConfigureAwait(false))
            {
                return TidyUndoResult.Changed;
            }

            // The fix never got into the file: there is nothing to write back, whoever holds the file.
            var untouched = pending is not null && undo.IsAlreadyIn(disk) && (undo.TargetPath is null || undo.TargetPath == path);
            if (!untouched && (IsHeld(new Job(fileId, path, sha, "pending", null, null, null, null, null, null, track))
                || undo.TargetPath is { } former && former != path && !string.Equals(former, path, StringComparison.OrdinalIgnoreCase)
                    && await IsTakenAsync(fileId, former, token).ConfigureAwait(false)))
            {
                return TidyUndoResult.Busy;
            }

            var plan = await PlanOwnerEditUnderGateAsync(fileId, undo, static (c, file, at) => c.Execute(
                "UPDATE tidy_name SET undo_pending = 1, updated_at = @now WHERE file_id = @f AND state = 'fixed'", ("@now", at), ("@f", file)),
                current, token).ConfigureAwait(false);
            if (plan.Result == ApplyResult.Superseded)
            {
                return TidyUndoResult.Failed;
            }

            if (untouched)
            {
                await ClearAsync(fileId, finished: true).ConfigureAwait(false);
            }
            else
            {
                await RunUnderGateAsync(fileId, null, token).ConfigureAwait(false);
            }

            return await UndoStateAsync(fileId, token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // The bytes the fix left: the ones it was decided for until it is written, and then the ones the app wrote last.
    private Task<string?> FixedBytesAsync(long fileId, CancellationToken token) => _writer.Database.ReadAsync(c =>
        c.Scalar<string>("SELECT fix_source FROM tidy_name WHERE file_id = @f", ("@f", fileId)), token);

    // The owner left the names as they are while a fix of the automatic work waited for the file.
    private async Task<bool> IsRefusedAsync(Job job) => job.Automatic && await _writer.Database.ReadAsync(c => c.Scalar<long>(
        $"SELECT EXISTS (SELECT 1 FROM file f WHERE f.id = @f AND {AlbumChangeRules.OwnerKeeps})", ("@f", job.FileId)) == 1).ConfigureAwait(false);

    /// <summary>
    /// Takes back a fix of untidy names that still waits for its file, because the owner leaves the names as they are.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="undo">
    /// The tags of before the fix.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the fix waited and the file has nothing of it: the library shows the file again. <see langword="false"/> when there is more
    /// to take back.
    /// </returns>
    internal async Task<bool> WithdrawTidyAsync(long fileId, TagEdit undo)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (await LoadJobAsync(fileId, default).ConfigureAwait(false) is not { State: "pending" })
            {
                return false;
            }

            await WithdrawFixAsync(fileId).ConfigureAwait(false);
            var path = await _writer.Database.ReadAsync(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", fileId))).ConfigureAwait(false);
            return path is null || !StorageReady || !_files.FileExists(path)
                || (undo.TargetPath is null || undo.TargetPath == path) && undo.IsAlreadyIn(ReadKnownTags(path, Sniff(path)));
        }
        finally
        {
            _gate.Release();
        }
    }

    // The write is forgotten and the library reads the file as it is; when it cannot be read now, the scanner does.
    private async Task WithdrawFixAsync(long fileId)
    {
        var plan = default(EditPlan);
        try
        {
            plan = StorageReady ? await ReadEditAsync(fileId, new TagEdit(), default).ConfigureAwait(false) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation($"The file of a refused fix could not be read ({exception.GetType().Name}); the scanner reads it.");
        }

        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var restored = await _writer.ExecuteAsync(c =>
        {
            DropWrite(c, fileId);
            EnrichmentStore.SetOutcome(c, fileId, EnrichmentOutcome.Kept, null, false, now);
            if (plan is null)
            {
                c.Execute("UPDATE file SET mtime = 0, tag_digest = NULL WHERE id = @f", ("@f", fileId));
                return ((IndexOutcome Outcome, IReadOnlyList<long> Assembled)?)null;
            }

            return EnrichmentStore.Reindex(c, plan.Request, fileId, now);
        }).ConfigureAwait(false);
        if (restored is { } done)
        {
            LibraryIndexer.RaiseEvents(_events, [done.Outcome]);
            LibraryIndexer.RaiseAssembled(_events, done.Assembled);
        }
    }

    private Task<TidyUndoResult> UndoStateAsync(long fileId, CancellationToken token) => _writer.Database.ReadAsync(c => c.Query(
        "SELECT state, undo_pending FROM tidy_name WHERE file_id = @f",
        r => r.GetString(0) == "undone" ? TidyUndoResult.Restored : r.GetBoolean(1) ? TidyUndoResult.Busy : TidyUndoResult.Failed, ("@f", fileId))
        .FirstOrDefault(TidyUndoResult.Failed), token);

    private Task<bool> PendingUndoAsync(long fileId, CancellationToken token) => _writer.Database.ReadAsync(c =>
        c.Scalar<long>("SELECT count(*) FROM tidy_name WHERE file_id = @f AND undo_pending = 1", ("@f", fileId)) == 1, token);

    // The file a fix waited for is gone and another one has its name: the fix and its undo go, and the scanner reads the new file.
    private Task ForgetFixAsync(long fileId) => _writer.ExecuteAsync(c =>
    {
        var owned = c.Scalar<long?>("SELECT owns_item FROM tidy_name WHERE file_id = @f", ("@f", fileId)) == 1 && c.Scalar<long>("SELECT count(*) FROM owner_edit WHERE file_id = @f", ("@f", fileId)) == 0;
        c.Execute("DELETE FROM tidy_name WHERE file_id = @f AND state = 'fixed'", ("@f", fileId));
        if (owned)
        {
            c.Execute("DELETE FROM enrichment_item WHERE file_id = @f", ("@f", fileId));
        }
        else
        {
            DropWrite(c, fileId);
        }

        c.Execute("UPDATE file SET mtime = 0 WHERE id = @f", ("@f", fileId));
    });

    /// <summary>
    /// The edit that puts back what the file had before a fix of untidy names: its tags, the identifiers the fix brought, and its name.
    /// </summary>
    /// <param name="edit">
    /// The fix.
    /// </param>
    /// <param name="before">
    /// The tags of the file before it.
    /// </param>
    /// <param name="path">
    /// The path of the file before it.
    /// </param>
    /// <returns>
    /// The edit of «Вернуть как было».
    /// </returns>
    internal static TagEdit TidyUndo(TagEdit edit, TagSnapshot before, string path)
    {
        var undo = OwnerTagEditor.Previous(edit, before, path);
        var clear = new List<string>(undo.Clear ?? []);
        if (edit.RecordingMbid is not null)
        {
            clear.Add(TagEdit.RecordingIdentity);
            undo = undo with { RecordingMbid = before.RecordingMbid };
        }

        if (edit.ReleaseMbid is not null || edit.ReleaseGroupMbid is not null || edit.ReleaseType is not null)
        {
            clear.Add(TagEdit.ReleaseIdentity);
            undo = undo with { ReleaseMbid = before.ReleaseMbid, ReleaseGroupMbid = before.ReleaseGroupMbid, ReleaseType = before.ReleaseType };
        }

        if (edit.ArtistMbid is not null || edit.CreditedArtists is not null)
        {
            clear.Add(TagEdit.ArtistIdentity);
            undo = undo with { ArtistMbid = before.ArtistMbid };
        }

        if (edit.AlbumArtistMbid is not null || edit.CreditedAlbumArtists is not null)
        {
            clear.Add(TagEdit.AlbumArtistIdentity);
            undo = undo with { AlbumArtistMbid = before.AlbumArtistMbid };
        }

        if (edit.DiscTotal is not null)
        {
            undo = undo with { DiscTotal = before.DiscTotal };
            if (before.DiscTotal is null)
            {
                clear.Add("discTotal");
            }
        }

        if (edit.TrackTotal is not null)
        {
            undo = undo with { TrackTotal = before.TrackTotal };
            if (before.TrackTotal is null)
            {
                clear.Add("trackTotal");
            }
        }

        if (edit.Compilation is not null)
        {
            undo = undo with { Compilation = before.IsCompilation };
        }

        return undo with { Tidy = true, Clear = clear.Count == 0 ? null : clear };
    }

    // A download keeps its album through every other edit of its tags; an album tag that named nothing is no album to keep.
    private static void LeaveAlbum(SqliteConnection c, long fileId)
    {
        var links = c.Query("SELECT t.id, t.release_id FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = @f",
            r => (Track: r.GetInt64(0), Release: r.GetInt64OrNull(1)), ("@f", fileId));
        if (links is [(var track, { } release)])
        {
            c.Execute("UPDATE track SET release_id = NULL WHERE id = @t", ("@t", track));
            LibraryIndexer.RecomputeReleaseArtwork(c, release);
            LibraryIndexer.Cleanup(c, release);
        }
    }

    // A replacement of the file waits for its download, for the owner or for its switch: it is bound to the bytes and the path the file has now.
    private static bool Replacing(SqliteConnection c, long fileId) => c.Scalar<long>(
        """
        SELECT EXISTS (SELECT 1 FROM file_swap WHERE (expected_file_id = @f OR new_file_id = @f) AND state IN ('review', 'pending', 'switched'))
            OR EXISTS (SELECT 1 FROM download_job WHERE target_kind = 'replacement' AND expected_file_id = @f AND superseded = 0
                AND state NOT IN ('imported', 'failed', 'cancelled'))
            OR EXISTS (SELECT 1 FROM import_hold WHERE expected_file_id = @f AND swap_id IS NULL AND released = 0)
        """, ("@f", fileId)) == 1;

    // Whether the write of a fix has to wait or is of no use any more.
    private async Task<RewriteResult?> HoldTidyAsync(Job job, TagEdit edit, CancellationToken token)
    {
        var (replacing, current) = await _writer.Database.ReadAsync(c => (Replacing(c, job.FileId), c.Scalar<long>(
            """
            SELECT EXISTS (SELECT 1 FROM file f JOIN track_file tf ON tf.file_id = f.id AND tf.is_primary = 1 WHERE f.id = @f AND f.publish_state = 'published')
            """, ("@f", job.FileId)) == 1), token).ConfigureAwait(false);
        if (replacing)
        {
            return RewriteResult.Deferred;
        }

        if (!current)
        {
            // A better copy took the place of the file: the previous one stays as «Вернуть прежнюю» expects it.
            await ClearAsync(job.FileId, keepWords: true).ConfigureAwait(false);
            return RewriteResult.NothingToDo;
        }

        if (_files.GetStamp(job.Path) is { } original && !await HasRoomAsync(original.Size, token).ConfigureAwait(false))
        {
            // The original goes to the previous copies, and they are full: the file is left as it is until some of them are purged.
            return RewriteResult.Deferred;
        }

        // Only the name is left to change, and it is still taken: the file is not even read.
        return edit with { TargetPath = null } == NameOnly && edit.TargetPath is { } wanted && wanted != job.Path
            && await IsTakenAsync(job.FileId, wanted, token).ConfigureAwait(false) ? RewriteResult.Deferred : null;
    }

    private Task<bool> HasRoomAsync(long bytes, CancellationToken token) => _writer.Database.ReadAsync(c => _originals.HasRoom(c, bytes), token);

    private static readonly TagEdit NameOnly = new() { Tidy = true };

    /// <summary>
    /// The place of a tidied file. Its name is the one of the folder template; its folder changes only when the template puts the new artist or album
    /// elsewhere and the folder has no picture of its own, so that an album peers see as one folder stays together. While the name is taken the
    /// file keeps its own, and the edit says which name it waits for.
    /// </summary>
    private async Task<(TagEdit Edit, string Target)> TidyTargetAsync(Job job, TagEdit edit, TagSnapshot current, CancellationToken token)
    {
        var root = _storage.LibraryRoot;
        if (!CollectionPaths.IsInLibrary(job.Path, root, checkLinks: false))
        {
            return (edit, job.Path);
        }

        var wanted = edit.TargetPath;
        if (wanted is null)
        {
            if (edit is { Title: null, Artist: null, Artists: null, Album: null, TrackNumber: null } && edit.Clear?.Any(field => field != "comment") != true)
            {
                // Only the comment changes, and the name of the file says nothing of it.
                return (edit, job.Path);
            }

            var before = LibraryLayout.GetRelativePath(LayoutFor(job.Path, current));
            var after = LibraryLayout.GetRelativePath(LayoutFor(job.Path, edit.ApplyTo(current)));
            var folder = Path.GetDirectoryName(after)!;
            var stays = folder == Path.GetDirectoryName(before) || await _writer.Database.ReadAsync(c => c.Scalar<long>(
                "SELECT folder_artwork_id IS NOT NULL FROM file WHERE id = @f", ("@f", job.FileId)), token).ConfigureAwait(false) == 1;
            wanted = Path.Combine(stays ? Path.GetDirectoryName(job.Path)! : Path.Combine(root, folder), Path.GetFileName(after));
        }

        if (!CollectionPaths.IsInLibrary(wanted, root, checkLinks: false))
        {
            return (edit, job.Path);
        }

        wanted = WithStorageCase(wanted, root);
        if (string.Equals(wanted, job.Path, StringComparison.OrdinalIgnoreCase))
        {
            return (edit with { TargetPath = null }, job.Path);
        }

        if (!await IsTakenAsync(job.FileId, wanted, token).ConfigureAwait(false))
        {
            return (edit, wanted);
        }

        edit = edit with { TargetPath = wanted };
        await SaveTidyEditAsync(job.FileId, JsonSerializer.Serialize(edit, TagEditJson.Default.TagEdit)).ConfigureAwait(false);
        return (edit, job.Path);
    }

    private async Task<bool> IsTakenAsync(long fileId, string path, CancellationToken token) =>
        _files.FileExists(path) || await IsReservedAsync(path, [fileId], token).ConfigureAwait(false);

    private Task<bool> IsReservedAsync(string path, IReadOnlyCollection<long> except, CancellationToken token) =>
        _writer.Database.ReadAsync(c => IsReserved(c, path, except), token);

    // The name belongs to another file of the library or to a publication on its way, whatever is on the disk now.
    // The storage takes names that differ in the case of their letters, or in the way a letter with its mark is written, for one: they are compared as keys.
    // The folder is spelled as the storage has it, so the index of the paths gives the few files that are in it.
    private static bool IsReserved(SqliteConnection c, string path, IReadOnlyCollection<long> except)
    {
        var key = PathKey(path);
        var folder = Path.GetDirectoryName(path)!;
        return c.Query(
            """
            SELECT id, path FROM file WHERE path > @folder || '/' AND path < @folder || '0' AND publish_state <> 'missing'
            UNION ALL SELECT NULL, target_path FROM publish_job WHERE state IN ('copying', 'copied', 'renamed')
            UNION ALL SELECT NULL, target_path FROM file_swap WHERE state IN ('pending', 'cancelled') AND target_path IS NOT NULL
            UNION ALL SELECT NULL, previous_path FROM file_swap WHERE previous_removed = 0 AND displaced = 0 AND state IN ('switched', 'retired', 'done')
                AND previous_path IS NOT NULL
            """, r => (File: r.GetInt64OrNull(0), Path: r.GetString(1)), ("@folder", folder))
            .Exists(taken => PathKey(taken.Path) == key && !(taken.File is { } file && except.Contains(file)));
    }

    private static bool WaitsForName(TagEdit edit, string target) => edit is { Tidy: true, TargetPath: { } wanted } && wanted != target;

    // The tags are in the file; the write stays queued for the name alone, and every later run of the waiting writes tries it again.
    private Task WaitForNameAsync(long fileId, TagEdit edit, string? source) => _writer.ExecuteAsync(c =>
    {
        OwnerEdits.Settle(c, fileId);
        c.Execute(
            """
            UPDATE enrichment_item SET write_state = 'pending', write_tags = @t, write_target = NULL, write_part = NULL, write_old = NULL, write_sha = NULL,
                write_old_sha = NULL, write_aside = NULL, write_failures = 0, write_source = @source
            WHERE file_id = @f
            """,
            ("@source", source), ("@t", JsonSerializer.Serialize(NameOnly with { TargetPath = edit.TargetPath }, TagEditJson.Default.TagEdit)), ("@f", fileId));
    });

    private Task SaveTidyEditAsync(long fileId, string json) => _writer.ExecuteAsync(c =>
        c.Execute("UPDATE enrichment_item SET write_tags = @t WHERE file_id = @f", ("@t", json), ("@f", fileId)));

    /// <summary>
    /// Keeps the journals of publications and replacements true to a file that moved. After a fix of untidy names a finished replacement follows the
    /// new bytes too: an automatic fix does not take «Вернуть прежнюю» away from the owner.
    /// </summary>
    private static void FollowFile(SqliteConnection c, Job job, string target, bool tidy)
    {
        if (job.Old is { } old && old != target)
        {
            c.Execute("UPDATE publish_job SET target_path = @path WHERE file_id = @f AND target_path = @old AND state = 'published'",
                ("@path", target), ("@f", job.FileId), ("@old", old));
            c.Execute(
                """
                UPDATE file_swap SET target_path = @path WHERE new_file_id = @f AND target_path = @old AND state IN ('switched', 'retired', 'done');
                """, ("@path", target), ("@f", job.FileId), ("@old", old));
        }

        if (job is { OldSha: { } was, JournalSha: { } now })
        {
            // The original can still be given back, and the album taken back: both know the file by the bytes the app gave it last.
            c.Execute("UPDATE file_swap SET new_sha256 = @now WHERE new_file_id = @f AND new_sha256 = @was AND displaced = 1", ("@now", now), ("@f", job.FileId), ("@was", was));
            c.Execute("UPDATE displaced_file SET new_sha256 = @now WHERE new_file_id = @f AND new_sha256 = @was", ("@now", now), ("@f", job.FileId), ("@was", was));
            c.Execute("UPDATE owner_edit SET edit_source = @now WHERE file_id = @f AND edit_source = @was", ("@now", now), ("@f", job.FileId), ("@was", was));
            // The other device knows the recording, whatever tags or cover the app gives it here.
            c.Execute("UPDATE sync_pair SET file = @now WHERE file = @was AND uid IN (SELECT t.uid FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = @f)",
                ("@now", now), ("@f", job.FileId), ("@was", was));
            c.Execute(
                """
                UPDATE album_change_member SET new_sha = @now WHERE file_id = @f AND new_sha = @was
                    AND change_id IN (SELECT id FROM album_change WHERE state = 'done')
                """, ("@now", now), ("@f", job.FileId), ("@was", was));

            // What waits for this file was decided for the bytes before this write of the app itself: it goes on with the new ones.
            c.Execute("UPDATE enrichment_item SET write_source = @now WHERE file_id = @f AND write_source = @was", ("@now", now), ("@f", job.FileId), ("@was", was));
            c.Execute("UPDATE tidy_name SET fix_source = @now WHERE file_id = @f AND fix_source = @was", ("@now", now), ("@f", job.FileId), ("@was", was));
            c.Execute(
                """
                UPDATE album_change_member SET source_sha = @now WHERE file_id = @f AND source_sha = @was
                    AND change_id IN (SELECT id FROM album_change WHERE state = 'planned')
                """, ("@now", now), ("@f", job.FileId), ("@was", was));
        }

        if (tidy && job is { OldSha: { } before, JournalSha: { } after })
        {
            c.Execute("UPDATE file_swap SET new_sha256 = @after WHERE new_file_id = @f AND new_sha256 = @before AND state IN ('retired', 'done')",
                ("@after", after), ("@f", job.FileId), ("@before", before));
        }
    }

    private async Task RefreshPlaylistsAsync(long trackId)
    {
        if (_playlists is null)
        {
            return;
        }

        try
        {
            await _playlists.RefreshManagedAsync(_storage.CollectionRoot, [trackId]).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The next export of the playlists writes them all again.
            _logger.LogInformation($"The playlist files were not refreshed after a move ({exception.GetType().Name}).");
        }
    }
}
